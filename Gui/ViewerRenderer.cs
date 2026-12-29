// SE2SaveEditor.Gui - native C# 3D move preview (issue #32).
//
// Replaces grid-viewer.html: a software 3D renderer over GDI+ using the same
// scene conventions as the old page:
//   * scene space = world - playerPos (the player is always at the origin),
//   * orbit camera (focus/dist/yaw/pitch), 60-degree vertical FOV, near plane 0.5,
//   * world box = rotate the 8 local-box corners by the grid quaternion,
//     then add the grid position,
//   * palette, labels and FmtDist wording kept identical to the page.
// Improvements over the page: per-face near-plane clipping (Sutherland-Hodgman),
// backface culling, painter's-algorithm depth sort, flat Lambert shading - so
// large grids (2400+ blocks) render with correct occlusion.
//
// All types are public and Render is pure (returns a Bitmap, opens no window),
// so an offscreen harness can render PNGs for validation.
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using SE2SaveEditor.Core;

namespace SE2SaveEditor.Gui;

/// <summary>Orbit camera: focus point (scene space), distance, yaw/pitch in radians.</summary>
public sealed class ViewerCamera
{
    public WorldPos Focus;
    public double Dist = 100;
    public double Yaw = 0.7;
    public double Pitch = 0.5;
}

/// <summary>What to draw in one frame.</summary>
public sealed class ViewerToggles
{
    public bool ShowGrid = true;
    public bool ShowGhost = true;
    public bool ShowPlayer = true;
    public bool ShowLink = true;
    public bool ShowOriginMarker = true;
    public bool ShowNearbyGrids = true;   // nearby grids' collision boxes (issue #34)
    public bool ShowBlockModels = true;   // baked block models instead of plain boxes (issue #33)
}

/// <summary>
/// One grid's renderable geometry, precomputed once. Scene space = world - playerPos.
/// Mirrors grid-viewer.html: block corners = rotate [anchor, anchor+size] by the grid
/// quaternion, add the grid position; world box = rotate the 8 local-box corners the
/// same way (not a per-block union).
/// </summary>
public sealed class ViewerScene
{
    // Per block: 8 scene-space corners as [x0,y0,z0, x1,y1,z1, ...]; corner bit k:
    // k&1 -> x hi/lo, k&2 -> y hi/lo, k&4 -> z hi/lo.
    public readonly List<double[]> BlockCorners = new();
    public readonly List<WorldPos> BlockCenters = new();

    // Outward face normals (grid axes rotated by the grid quaternion),
    // index order: 0=-X 1=+X 2=-Y 3=+Y 4=-Z 5=+Z.
    public readonly double[][] FaceNormals = new double[6][];

    public WorldPos PlayerWorld;   // player position (world); origin when unknown
    public bool HasPlayer;

    public bool HasBox;
    public double LoX, LoY, LoZ, HiX, HiY, HiZ;               // local box (unrotated)
    public double WorldMinX, WorldMinY, WorldMinZ;            // world box
    public double WorldMaxX, WorldMaxY, WorldMaxZ;

    public WorldPos GridCenterScene;   // world-box midpoint, scene space
    public double GridSpan;            // max world extent, used for framing
    public double PlayerGridDist;      // |gridPos - playerPos|

    // Grid-origin attachment marker (scene space): where the grid's local (0,0,0)
    // sits - the point a pasted blueprint lands on (issue #37 stage 3). Null for
    // the save viewer; set by the blueprint viewer.
    public WorldPos? OriginMarkerWorld;

    // Ghost (move preview): null fields when no preview is active.
    public WorldPos? GhostWorld;
    public List<double[]> GhostBlockCorners;   // ghost block corners, scene space
    public List<double[]> GhostBoxEdges;       // 12 edges: [x1,y1,z1,x2,y2,z2], scene space
    public WorldPos GhostCenterScene;          // ghost world-box midpoint, scene space

    // Nearby grids as collision boxes (issue #34): every OTHER grid's OBB in scene
    // space, plus whether the ghost's box overlaps it. Filled by the viewer form
    // after Build; empty for the save viewer and the blueprint viewer.
    public readonly List<ViewerOtherBox> OtherBoxes = new();
    public bool GhostColliding;                // true when the ghost overlaps >= 1 OtherBox

    // Baked block models (issue #33): per-block placement for blocks whose definition
    // resolves to a triangle mesh. Filled by Build when a BlockModelLibrary is supplied;
    // the renderer draws these instead of the plain box for the same block index.
    public readonly List<MeshBlockPlacement> MeshBlocks = new();

    /// <summary>Build the renderable scene for one grid; ghostWorld = preview target
    /// (world coordinates), or null for no preview. <paramref name="models"/> is an optional
    /// baked-model library (issue #33): when supplied, each block whose definition resolves
    /// to a triangle mesh gets a MeshBlocks placement and is drawn as its real shape.</summary>
    public static ViewerScene Build(GridGeometryBundle geo, WorldPos? ghostWorld, BlockModelLibrary models = null)
    {
        var s = new ViewerScene
        {
            PlayerWorld = geo.PlayerPos ?? new WorldPos(0, 0, 0),
            HasPlayer = geo.PlayerPos.HasValue,
        };

        // Local box: union of [anchor, anchor+size] over all blocks (same as the CLI 'bbox').
        double loX = double.MaxValue, loY = double.MaxValue, loZ = double.MaxValue;
        double hiX = double.MinValue, hiY = double.MinValue, hiZ = double.MinValue;
        foreach (var b in geo.Blocks)
        {
            if (b.X < loX) loX = b.X;
            if (b.Y < loY) loY = b.Y;
            if (b.Z < loZ) loZ = b.Z;
            if (b.X + b.Size > hiX) hiX = b.X + b.Size;
            if (b.Y + b.Size > hiY) hiY = b.Y + b.Size;
            if (b.Z + b.Size > hiZ) hiZ = b.Z + b.Size;
        }
        if (loX > hiX && geo.HasBox)   // no readable blocks: fall back to the bundle's box
        {
            loX = geo.LoX; loY = geo.LoY; loZ = geo.LoZ;
            hiX = geo.HiX; hiY = geo.HiY; hiZ = geo.HiZ;
        }
        s.HasBox = loX <= hiX;
        if (s.HasBox)
        {
            s.LoX = loX; s.LoY = loY; s.LoZ = loZ;
            s.HiX = hiX; s.HiY = hiY; s.HiZ = hiZ;

            // World box: rotate the 8 local-box corners by the grid quaternion,
            // add the grid position (mirrors grid-viewer.html).
            s.WorldMinX = double.MaxValue; s.WorldMinY = double.MaxValue; s.WorldMinZ = double.MaxValue;
            s.WorldMaxX = double.MinValue; s.WorldMaxY = double.MinValue; s.WorldMaxZ = double.MinValue;
            for (int k = 0; k < 8; k++)
            {
                double cx = (k & 1) == 0 ? loX : hiX;
                double cy = (k & 2) == 0 ? loY : hiY;
                double cz = (k & 4) == 0 ? loZ : hiZ;
                SaveEngine.RotateByQuat(cx, cy, cz, geo.Qx, geo.Qy, geo.Qz, geo.Qw, out double rx, out double ry, out double rz);
                double wx = rx + geo.Position.X, wy = ry + geo.Position.Y, wz = rz + geo.Position.Z;
                if (wx < s.WorldMinX) s.WorldMinX = wx;
                if (wy < s.WorldMinY) s.WorldMinY = wy;
                if (wz < s.WorldMinZ) s.WorldMinZ = wz;
                if (wx > s.WorldMaxX) s.WorldMaxX = wx;
                if (wy > s.WorldMaxY) s.WorldMaxY = wy;
                if (wz > s.WorldMaxZ) s.WorldMaxZ = wz;
            }
            s.GridCenterScene = new WorldPos(
                (s.WorldMinX + s.WorldMaxX) / 2 - s.PlayerWorld.X,
                (s.WorldMinY + s.WorldMaxY) / 2 - s.PlayerWorld.Y,
                (s.WorldMinZ + s.WorldMaxZ) / 2 - s.PlayerWorld.Z);
            s.GridSpan = Math.Max(s.WorldMaxX - s.WorldMinX,
                Math.Max(s.WorldMaxY - s.WorldMinY, s.WorldMaxZ - s.WorldMinZ));
        }

        s.PlayerGridDist = geo.Position.DistanceTo(s.PlayerWorld);

        // Face normals: rotate the 6 unit axes once.
        double[][] axes =
        {
            new[] { 1.0, 0, 0 }, new[] { -1.0, 0, 0 },
            new[] { 0, 1.0, 0 }, new[] { 0, -1.0, 0 },
            new[] { 0, 0, 1.0 }, new[] { 0, 0, -1.0 },
        };
        for (int i = 0; i < 6; i++)
        {
            SaveEngine.RotateByQuat(axes[i][0], axes[i][1], axes[i][2], geo.Qx, geo.Qy, geo.Qz, geo.Qw,
                out double nx, out double ny, out double nz);
            s.FaceNormals[i] = new[] { nx, ny, nz };
        }

        // Block corners + centers in scene space.
        foreach (var b in geo.Blocks)
        {
            var corners = BlockCornersOf(b, geo, geo.Position, s.PlayerWorld);
            s.BlockCorners.Add(corners);
            double cx = (corners[0] + corners[3] + corners[6] + corners[9] + corners[12] + corners[15] + corners[18] + corners[21]) / 8;
            double cy = (corners[1] + corners[4] + corners[7] + corners[10] + corners[13] + corners[16] + corners[19] + corners[22]) / 8;
            double cz = (corners[2] + corners[5] + corners[8] + corners[11] + corners[14] + corners[17] + corners[20] + corners[23]) / 8;
            s.BlockCenters.Add(new WorldPos(cx, cy, cz));
        }

        // Ghost: same rotation, anchored at the preview target instead of the grid position.
        if (ghostWorld.HasValue)
        {
            s.GhostWorld = ghostWorld.Value;
            s.GhostBlockCorners = new List<double[]>();
            foreach (var b in geo.Blocks)
                s.GhostBlockCorners.Add(BlockCornersOf(b, geo, ghostWorld.Value, s.PlayerWorld));

            if (s.HasBox)
            {
                var gc = new double[24];   // 8 ghost-box corners, scene space
                for (int k = 0; k < 8; k++)
                {
                    double cx = (k & 1) == 0 ? loX : hiX;
                    double cy = (k & 2) == 0 ? loY : hiY;
                    double cz = (k & 4) == 0 ? loZ : hiZ;
                    SaveEngine.RotateByQuat(cx, cy, cz, geo.Qx, geo.Qy, geo.Qz, geo.Qw, out double rx, out double ry, out double rz);
                    gc[k * 3] = rx + ghostWorld.Value.X - s.PlayerWorld.X;
                    gc[k * 3 + 1] = ry + ghostWorld.Value.Y - s.PlayerWorld.Y;
                    gc[k * 3 + 2] = rz + ghostWorld.Value.Z - s.PlayerWorld.Z;
                }
                s.GhostBoxEdges = new List<double[]>();
                foreach (var pair in BoxEdgePairs)
                    s.GhostBoxEdges.Add(new[]
                    {
                        gc[pair[0] * 3], gc[pair[0] * 3 + 1], gc[pair[0] * 3 + 2],
                        gc[pair[1] * 3], gc[pair[1] * 3 + 1], gc[pair[1] * 3 + 2],
                    });
                double gx = 0, gy = 0, gz = 0;
                for (int k = 0; k < 8; k++) { gx += gc[k * 3]; gy += gc[k * 3 + 1]; gz += gc[k * 3 + 2]; }
                s.GhostCenterScene = new WorldPos(gx / 8, gy / 8, gz / 8);
            }
        }

        // Baked block models (issue #33): resolve each block's definition to a mesh.
        if (models != null)
            PopulateMeshBlocks(s, geo, models);
        return s;
    }

    // The 12 box edges as corner-index pairs differing in exactly one bit
    // (shared with ViewerForm's collision boxes).
    internal static readonly int[][] BoxEdgePairs =
    {
        new[] { 0, 1 }, new[] { 2, 3 }, new[] { 4, 5 }, new[] { 6, 7 },   // along x
        new[] { 0, 2 }, new[] { 1, 3 }, new[] { 4, 6 }, new[] { 5, 7 },   // along y
        new[] { 0, 4 }, new[] { 1, 5 }, new[] { 2, 6 }, new[] { 3, 7 },   // along z
    };

    /// <summary>8 scene-space corners of one block: rotate [anchor, anchor+size] by the
    /// grid quaternion, add the anchor position (grid or ghost), subtract the player.</summary>
    private static double[] BlockCornersOf(BlockGeometry b, GridGeometryBundle geo, WorldPos anchor, WorldPos playerWorld)
    {
        var c = new double[24];
        for (int k = 0; k < 8; k++)
        {
            double lx = b.X + ((k & 1) == 0 ? 0 : b.Size);
            double ly = b.Y + ((k & 2) == 0 ? 0 : b.Size);
            double lz = b.Z + ((k & 4) == 0 ? 0 : b.Size);
            SaveEngine.RotateByQuat(lx, ly, lz, geo.Qx, geo.Qy, geo.Qz, geo.Qw, out double rx, out double ry, out double rz);
            c[k * 3] = rx + anchor.X - playerWorld.X;
            c[k * 3 + 1] = ry + anchor.Y - playerWorld.Y;
            c[k * 3 + 2] = rz + anchor.Z - playerWorld.Z;
        }
        return c;
    }

    // ---------------------------------------------------------------- baked models (#33)

    /// <summary>Resolve each block's definition to a baked mesh and record its scene-space
    /// placement: combined rotation (grid quaternion * block quaternion) about the block's
    /// box center. Blocks without a mesh (armor, unknown) are skipped -> box fallback.</summary>
    private static void PopulateMeshBlocks(ViewerScene s, GridGeometryBundle geo, BlockModelLibrary models)
    {
        double[] rg = BasisMatrix(geo.Qx, geo.Qy, geo.Qz, geo.Qw);
        for (int i = 0; i < geo.Blocks.Count; i++)
        {
            var b = geo.Blocks[i];
            if (string.IsNullOrEmpty(b.Guid) || b.Guid == "?") continue;
            BlockModel model;
            try { model = models.GetModel(b.Guid); }
            catch { continue; }   // unresolvable definition -> box fallback
            if (model == null || !model.HasMesh || model.Lods.Count == 0) continue;

            double radius = 0;
            foreach (var m in model.Lods) if (m.Radius > radius) radius = m.Radius;

            double[] rb = b.HasOrientation ? BasisMatrix(b.Qx, b.Qy, b.Qz, b.Qw) : Identity3();
            s.MeshBlocks.Add(new MeshBlockPlacement
            {
                BlockIndex = i,
                Matrix = Mat3Mul(rg, rb),
                CenterScene = s.BlockCenters[i],
                Model = model,
                Radius = radius,
            });
        }
    }

    /// <summary>Rotation matrix whose columns are the images of the basis axes under the
    /// quaternion (built from SaveEngine.RotateByQuat so it matches the box transform).</summary>
    private static double[] BasisMatrix(double qx, double qy, double qz, double qw)
    {
        var m = new double[9];
        SaveEngine.RotateByQuat(1, 0, 0, qx, qy, qz, qw, out double a, out double b, out double c);
        m[0] = a; m[3] = b; m[6] = c;
        SaveEngine.RotateByQuat(0, 1, 0, qx, qy, qz, qw, out a, out b, out c);
        m[1] = a; m[4] = b; m[7] = c;
        SaveEngine.RotateByQuat(0, 0, 1, qx, qy, qz, qw, out a, out b, out c);
        m[2] = a; m[5] = b; m[8] = c;
        return m;
    }

    private static double[] Identity3() => new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };

    /// <summary>Row-major 3x3 product a*b (apply b first, then a).</summary>
    private static double[] Mat3Mul(double[] a, double[] b)
    {
        var r = new double[9];
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++)
                r[row * 3 + col] = a[row * 3] * b[col] + a[row * 3 + 1] * b[3 + col] + a[row * 3 + 2] * b[6 + col];
        return r;
    }
}

/// <summary>One block's baked-model placement (issue #33): the combined rotation about the
/// block's box center, in scene space. The renderer transforms each model vertex by Matrix
/// and offsets by CenterScene.</summary>
public sealed class MeshBlockPlacement
{
    public int BlockIndex;                    // index into BlockCorners / BlockCenters
    public double[] Matrix = new double[9];   // grid*block rotation, row-major
    public WorldPos CenterScene;              // block box center, scene space
    public BlockModel Model;
    public double Radius;                     // max bounding radius across LODs
}

/// <summary>One nearby grid drawn as a wireframe collision box (issue #34).
/// Corners use the same corner-bit layout as blocks: k&amp;1 -> x hi/lo, k&amp;2 -> y,
/// k&amp;4 -> z. Edges: 12 pairs [x1,y1,z1,x2,y2,z2], scene space.</summary>
public sealed class ViewerOtherBox
{
    public string Name = "?";
    public int Index;
    public readonly double[] Corners = new double[24];   // scene space
    public readonly List<double[]> Edges = new();
    public bool OverlapsGhost;
}

/// <summary>Pure software 3D renderer (GDI+). Render returns a Bitmap and opens no
/// window, so it can be exercised offscreen by a validation harness.</summary>
public static class ViewerRenderer
{
    // Face corner index sets per face normal (corner bit k: k&1 x, k&2 y, k&4 z).
    private static readonly int[][] FaceCorners =
    {
        new[] { 0, 2, 4, 6 },  // -X
        new[] { 1, 3, 5, 7 },  // +X
        new[] { 0, 1, 4, 5 },  // -Y
        new[] { 2, 3, 6, 7 },  // +Y
        new[] { 0, 1, 2, 3 },  // -Z
        new[] { 4, 5, 6, 7 },  // +Z
    };

    private const double NearZ = 0.5;
    private static readonly double[] Light = Normalize3(-0.35, 0.8, -0.49);

    // Palette - same colors as grid-viewer.html.
    private static readonly Color BgColor          = Color.FromArgb(13, 17, 23);        // --bg
    private static readonly Color GridBase         = Color.FromArgb(74, 144, 217);      // --accent
    private static readonly Color GridStroke       = Color.FromArgb(230, 120, 180, 240);
    private static readonly Color GhostFill        = Color.FromArgb(90, 240, 160, 48);  // --ghost
    private static readonly Color GhostStroke      = Color.FromArgb(242, 255, 200, 110);
    private static readonly Color PlayerColor      = Color.FromArgb(63, 208, 94);       // --player
    private static readonly Color AxisXColor       = Color.FromArgb(248, 81, 73);       // --err
    private static readonly Color AxisYColor       = Color.FromArgb(63, 208, 94);       // --player
    private static readonly Color AxisZColor       = Color.FromArgb(74, 144, 217);      // --accent
    private static readonly Color LinkColor        = Color.FromArgb(102, 139, 148, 158);
    private static readonly Color TextColor        = Color.FromArgb(230, 237, 243);     // --text
    private static readonly Color GhostOriginColor = Color.FromArgb(240, 160, 48);      // --ghost
    private static readonly Color OriginMarkerColor = Color.FromArgb(240, 96, 220);     // --origin (magenta)
    // Issue #34 collision boxes: dim steel for nearby grids, warning red for overlaps.
    private static readonly Color OtherBoxColor      = Color.FromArgb(150, 162, 176);
    private static readonly Color OtherBoxLabelColor = Color.FromArgb(172, 182, 194);
    private static readonly Color CollisionColor     = Color.FromArgb(248, 90, 90);

    // Issue #33 baked block models: neutral steel base, flat-shaded per triangle normal.
    private static readonly Color MeshBase           = Color.FromArgb(150, 168, 190);
    private const int MeshShadeLevels = 24;
    private const double MeshShadeMin = 0.42, MeshShadeSpan = 0.58;
    private const int MeshTriangleBudget = 70_000;                  // per-frame triangle cap
    private static readonly double[] LodDistances = { 5, 10, 20 };  // camera distance -> LOD index

    /// <summary>Diagnostics from the last AddMeshTriangles pass (harness/telemetry).</summary>
    public static string LastMeshStats = "";

    /// <summary>Distance wording identical to grid-viewer.html's fmtDist.</summary>
    public static string FmtDist(double d)
    {
        if (d < 1000) return d.ToString("F1", CultureInfo.InvariantCulture) + " m";
        if (d < 1e6) return (d / 1000).ToString("F2", CultureInfo.InvariantCulture) + " km";
        return (d / 1e6).ToString("F2", CultureInfo.InvariantCulture) + " Mm";
    }

    /// <summary>Camera basis: dir = (cp*sy, sp, cp*cy) points from focus toward the eye;
    /// fwd = -dir; right = normalize(cross(fwd, worldUp)); up = cross(right, fwd).</summary>
    public static (WorldPos right, WorldPos up, WorldPos fwd, WorldPos eye) CameraBasis(ViewerCamera cam)
    {
        double cp = Math.Cos(cam.Pitch), sp = Math.Sin(cam.Pitch);
        double sy = Math.Sin(cam.Yaw), cy = Math.Cos(cam.Yaw);
        WorldPos eye = new WorldPos(
            cam.Focus.X + cp * sy * cam.Dist,
            cam.Focus.Y + sp * cam.Dist,
            cam.Focus.Z + cp * cy * cam.Dist);
        WorldPos fwd = new WorldPos(-cp * sy, -sp, -cp * cy);
        double rx = -fwd.Z, rz = fwd.X;
        double len = Math.Sqrt(rx * rx + rz * rz);
        if (len < 1e-9) { rx = 1; rz = 0; len = 1; }
        WorldPos right = new WorldPos(rx / len, 0, rz / len);
        WorldPos up = Cross(right, fwd);
        return (right, up, fwd, eye);
    }

    private static WorldPos Cross(WorldPos a, WorldPos b) =>
        new WorldPos(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    private static double[] Normalize3(double x, double y, double z)
    {
        double n = Math.Sqrt(x * x + y * y + z * z);
        return n < 1e-12 ? new[] { 0.0, 0, 0 } : new[] { x / n, y / n, z / n };
    }

    private static (double X, double Y, double Z) ToView(double x, double y, double z,
        WorldPos eye, WorldPos right, WorldPos up, WorldPos fwd)
    {
        double px = x - eye.X, py = y - eye.Y, pz = z - eye.Z;
        return (px * right.X + py * right.Y + pz * right.Z,
                px * up.X + py * up.Y + pz * up.Z,
                px * fwd.X + py * fwd.Y + pz * fwd.Z);
    }

    private static Point Project((double X, double Y, double Z) v, double focal, int width, int height) =>
        new Point((int)Math.Round(width / 2.0 + focal * v.X / v.Z),
                  (int)Math.Round(height / 2.0 - focal * v.Y / v.Z));   // screen y flipped

    /// <summary>Sutherland-Hodgman clip of a polygon against the near plane (keep vz &gt;= NearZ).</summary>
    private static List<(double X, double Y, double Z)> ClipNear(List<(double X, double Y, double Z)> poly)
    {
        var result = new List<(double, double, double)>(8);
        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % n];
            bool aIn = a.Z >= NearZ, bIn = b.Z >= NearZ;
            if (aIn) result.Add(a);
            if (aIn != bIn)
            {
                double t = (NearZ - a.Z) / (b.Z - a.Z);
                result.Add((a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, NearZ));
            }
        }
        return result;
    }

    /// <summary>Clip one segment against the near plane; false when fully behind.</summary>
    private static bool ClipSegment((double X, double Y, double Z) a, (double X, double Y, double Z) b,
        out (double X, double Y, double Z) qa, out (double X, double Y, double Z) qb)
    {
        bool aIn = a.Z >= NearZ, bIn = b.Z >= NearZ;
        if (!aIn && !bIn) { qa = default; qb = default; return false; }
        if (aIn && bIn) { qa = a; qb = b; return true; }
        double t = (NearZ - a.Z) / (b.Z - a.Z);
        var m = (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, NearZ);
        qa = aIn ? a : m;
        qb = aIn ? m : b;
        return true;
    }

    private struct Face
    {
        public Point[] Poly;
        public double Depth;      // mean view-space z, for the painter's sort
        public int BrushIndex;    // face-normal index for grid faces (shading); -1 ghost; -2 mesh
        public int MeshLevel;     // quantized flat-shade index when BrushIndex == -2
    }

    /// <summary>Collect the visible faces of a corner list: backface cull against the eye,
    /// near-plane clip, project. Block centers come from the corners themselves.</summary>
    private static void AddFaces(List<Face> faces, List<double[]> cornersList, ViewerScene scene,
        WorldPos eye, WorldPos right, WorldPos up, WorldPos fwd, double focal,
        int width, int height, bool ghost = false, HashSet<int> skipIndices = null)
    {
        var poly = new List<(double X, double Y, double Z)>(8);
        for (int bi = 0; bi < cornersList.Count; bi++)
        {
            // Blocks drawn as baked models skip their plain box (issue #33).
            if (skipIndices != null && skipIndices.Contains(bi)) continue;
            var corners = cornersList[bi];
            double cx = (corners[0] + corners[3] + corners[6] + corners[9] + corners[12] + corners[15] + corners[18] + corners[21]) / 8;
            double cy = (corners[1] + corners[4] + corners[7] + corners[10] + corners[13] + corners[16] + corners[19] + corners[22]) / 8;
            double cz = (corners[2] + corners[5] + corners[8] + corners[11] + corners[14] + corners[17] + corners[20] + corners[23]) / 8;

            for (int fi = 0; fi < 6; fi++)
            {
                var n = scene.FaceNormals[fi];
                // Backface cull: keep faces whose outward normal points toward the eye.
                if (n[0] * (eye.X - cx) + n[1] * (eye.Y - cy) + n[2] * (eye.Z - cz) <= 0) continue;

                poly.Clear();
                for (int ci = 0; ci < 4; ci++)
                {
                    int k = FaceCorners[fi][ci];
                    poly.Add(ToView(corners[k * 3], corners[k * 3 + 1], corners[k * 3 + 2], eye, right, up, fwd));
                }

                var clipped = ClipNear(poly);
                if (clipped.Count < 3) continue;

                double depth = 0;
                var screen = new Point[clipped.Count];
                for (int i = 0; i < clipped.Count; i++)
                {
                    depth += clipped[i].Z;
                    screen[i] = Project(clipped[i], focal, width, height);
                }
                faces.Add(new Face { Poly = screen, Depth = depth / clipped.Count, BrushIndex = ghost ? -1 : fi });
            }
        }
    }

    // ------------------------------------------------- baked models (#33)

    /// <summary>Draw baked-model triangles for every mesh-placed block: per-block LOD by
    /// camera distance, bounding-sphere screen cull, backface cull, near clip, flat shade.
    /// Adds each drawn block's index to <paramref name="meshDrawn"/> so its box is skipped.
    /// Degrades far blocks toward box rendering when the triangle budget is exceeded.</summary>
    private static void AddMeshTriangles(List<Face> faces, ViewerScene scene,
        WorldPos eye, WorldPos right, WorldPos up, WorldPos fwd, double focal,
        int width, int height, HashSet<int> meshDrawn)
    {
        var placement = scene.MeshBlocks;
        int n = placement.Count;
        var lod = new int[n];
        var dist = new double[n];
        long total = 0;
        for (int i = 0; i < n; i++)
        {
            var mb = placement[i];
            double dx = eye.X - mb.CenterScene.X, dy = eye.Y - mb.CenterScene.Y, dz = eye.Z - mb.CenterScene.Z;
            dist[i] = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            lod[i] = SelectLod(dist[i], mb.Model);
            total += mb.Model.Lods[lod[i]].Indices.Length / 3;
        }

        var drawn = new bool[n];
        for (int i = 0; i < n; i++) drawn[i] = true;
        if (total > MeshTriangleBudget)
        {
            // Degrade farthest blocks: first to coarsest LOD, then fall back to box.
            var order = Enumerable.Range(0, n).OrderByDescending(i => dist[i]).ToArray();
            foreach (int i in order)
            {
                if (total <= MeshTriangleBudget) break;
                int coarsest = placement[i].Model.Lods.Count - 1;
                if (lod[i] < coarsest)
                {
                    total -= placement[i].Model.Lods[lod[i]].Indices.Length / 3;
                    lod[i] = coarsest;
                    total += placement[i].Model.Lods[coarsest].Indices.Length / 3;
                }
            }
            foreach (int i in order)
            {
                if (total <= MeshTriangleBudget) break;
                total -= placement[i].Model.Lods[lod[i]].Indices.Length / 3;
                drawn[i] = false;
            }
        }

        int drawnCount = 0;
        long drawnTris = 0;
        for (int i = 0; i < n; i++)
            if (drawn[i]) { drawnCount++; drawnTris += placement[i].Model.Lods[lod[i]].Indices.Length / 3; }
        LastMeshStats = $"{n} placed, {drawnCount} drawn, ~{drawnTris} tris (budget {MeshTriangleBudget})";

        int maxV = 0;
        for (int i = 0; i < n; i++)
            if (drawn[i]) maxV = Math.Max(maxV, placement[i].Model.Lods[lod[i]].Positions.Length);
        var scratch = new double[maxV];

        for (int i = 0; i < n; i++)
        {
            if (!drawn[i]) continue;
            DrawMeshBlock(faces, placement[i], lod[i], eye, right, up, fwd, focal, width, height, scratch);
            meshDrawn.Add(placement[i].BlockIndex);
        }
    }

    private static int SelectLod(double dist, BlockModel model)
    {
        int lod = dist >= LodDistances[2] ? 3 : dist >= LodDistances[1] ? 2 : dist >= LodDistances[0] ? 1 : 0;
        return Math.Min(lod, model.Lods.Count - 1);
    }

    private static void DrawMeshBlock(List<Face> faces, MeshBlockPlacement mb, int lodIndex,
        WorldPos eye, WorldPos right, WorldPos up, WorldPos fwd, double focal,
        int width, int height, double[] scratch)
    {
        var mesh = mb.Model.Lods[lodIndex];
        var c = mb.CenterScene;

        var vc = ToView(c.X, c.Y, c.Z, eye, right, up, fwd);
        if (vc.Z + mesh.Radius < NearZ) return;                      // behind near plane
        double projR = focal * mesh.Radius / Math.Max(vc.Z, NearZ);
        var pc = Project(vc, focal, width, height);
        if (pc.X + projR < 0 || pc.X - projR > width || pc.Y + projR < 0 || pc.Y - projR > height) return;

        var M = mb.Matrix;
        int vcount = mesh.Positions.Length / 3;
        for (int v = 0; v < vcount; v++)
        {
            double vx = mesh.Positions[v * 3], vy = mesh.Positions[v * 3 + 1], vz = mesh.Positions[v * 3 + 2];
            scratch[v * 3]     = M[0] * vx + M[1] * vy + M[2] * vz + c.X;
            scratch[v * 3 + 1] = M[3] * vx + M[4] * vy + M[5] * vz + c.Y;
            scratch[v * 3 + 2] = M[6] * vx + M[7] * vy + M[8] * vz + c.Z;
        }

        var tri = new List<(double X, double Y, double Z)>(3);
        var indices = mesh.Indices;
        for (int t = 0; t + 2 < indices.Length; t += 3)
        {
            int i0 = indices[t] * 3, i1 = indices[t + 1] * 3, i2 = indices[t + 2] * 3;
            double x0 = scratch[i0], y0 = scratch[i0 + 1], z0 = scratch[i0 + 2];
            double x1 = scratch[i1], y1 = scratch[i1 + 1], z1 = scratch[i1 + 2];
            double x2 = scratch[i2], y2 = scratch[i2 + 1], z2 = scratch[i2 + 2];

            double e1x = x1 - x0, e1y = y1 - y0, e1z = z1 - z0;
            double e2x = x2 - x0, e2y = y2 - y0, e2z = z2 - z0;
            // .vrm triangles wind CW-from-outside, so cross(e1,e2) points inward.
            // Negate to get the outward normal (correct for backface cull AND lighting).
            double nx = e1z * e2y - e1y * e2z;
            double ny = e1x * e2z - e1z * e2x;
            double nz = e1y * e2x - e1x * e2y;
            double nl = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (nl < 1e-12) continue;
            nx /= nl; ny /= nl; nz /= nl;

            double cx = (x0 + x1 + x2) / 3, cy = (y0 + y1 + y2) / 3, cz = (z0 + z1 + z2) / 3;
            if (nx * (eye.X - cx) + ny * (eye.Y - cy) + nz * (eye.Z - cz) <= 0) continue;  // backface

            tri.Clear();
            tri.Add(ToView(x0, y0, z0, eye, right, up, fwd));
            tri.Add(ToView(x1, y1, z1, eye, right, up, fwd));
            tri.Add(ToView(x2, y2, z2, eye, right, up, fwd));
            var clipped = ClipNear(tri);
            if (clipped.Count < 3) continue;

            double depth = 0;
            var screen = new Point[clipped.Count];
            for (int k = 0; k < clipped.Count; k++)
            {
                depth += clipped[k].Z;
                screen[k] = Project(clipped[k], focal, width, height);
            }

            double shade = MeshShadeMin + MeshShadeSpan * Math.Max(0, nx * Light[0] + ny * Light[1] + nz * Light[2]);
            int level = (int)Math.Round((shade - MeshShadeMin) / MeshShadeSpan * (MeshShadeLevels - 1));
            if (level < 0) level = 0; else if (level >= MeshShadeLevels) level = MeshShadeLevels - 1;
            faces.Add(new Face { Poly = screen, Depth = depth / clipped.Count, BrushIndex = -2, MeshLevel = level });
        }
    }

    /// <summary>Render one frame to a Bitmap. Pure: no window, no console, no state.</summary>
    public static Bitmap Render(ViewerScene scene, ViewerCamera cam, ViewerToggles toggles, int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(BgColor);
        g.SmoothingMode = SmoothingMode.None;   // speed: up to ~15k faces on large grids
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        var (right, up, fwd, eye) = CameraBasis(cam);
        double focal = (height / 2.0) / Math.Tan(Math.PI / 6);   // 60-degree vertical FOV

        // Flat Lambert shading: shade depends only on the face normal, so one brush per normal.
        var gridBrushes = new SolidBrush[6];
        for (int fi = 0; fi < 6; fi++)
        {
            var n = scene.FaceNormals[fi];
            double shade = 0.42 + 0.58 * Math.Max(0, n[0] * Light[0] + n[1] * Light[1] + n[2] * Light[2]);
            gridBrushes[fi] = new SolidBrush(Color.FromArgb(
                (int)Math.Round(GridBase.R * shade),
                (int)Math.Round(GridBase.G * shade),
                (int)Math.Round(GridBase.B * shade)));
        }
        using var ghostBrush = new SolidBrush(GhostFill);
        using var gridPen = new Pen(GridStroke);
        using var ghostPen = new Pen(GhostStroke);

        // Issue #33: quantized flat-shade brushes for baked-model triangles.
        var meshBrushes = new SolidBrush[MeshShadeLevels];
        for (int i = 0; i < MeshShadeLevels; i++)
        {
            double shade = MeshShadeMin + MeshShadeSpan * (i / (MeshShadeLevels - 1.0));
            meshBrushes[i] = new SolidBrush(Color.FromArgb(
                (int)Math.Round(MeshBase.R * shade),
                (int)Math.Round(MeshBase.G * shade),
                (int)Math.Round(MeshBase.B * shade)));
        }

        try
        {
            var faces = new List<Face>();
            var meshDrawn = new HashSet<int>();
            if (toggles.ShowGrid && toggles.ShowBlockModels && scene.MeshBlocks.Count > 0)
                AddMeshTriangles(faces, scene, eye, right, up, fwd, focal, width, height, meshDrawn);
            if (toggles.ShowGrid)
                AddFaces(faces, scene.BlockCorners, scene, eye, right, up, fwd, focal, width, height, skipIndices: meshDrawn);
            if (toggles.ShowGhost && scene.GhostBlockCorners != null)
                AddFaces(faces, scene.GhostBlockCorners, scene, eye, right, up, fwd, focal, width, height, ghost: true);

            faces.Sort((a, b) => b.Depth.CompareTo(a.Depth));   // farthest first (painter's algorithm)
            foreach (var f in faces)
            {
                if (f.BrushIndex >= 0)
                {
                    g.FillPolygon(gridBrushes[f.BrushIndex], f.Poly);
                    g.DrawPolygon(gridPen, f.Poly);
                }
                else if (f.BrushIndex == -1)
                {
                    g.FillPolygon(ghostBrush, f.Poly);
                    g.DrawPolygon(ghostPen, f.Poly);
                }
                else
                {
                    g.FillPolygon(meshBrushes[f.MeshLevel], f.Poly);   // flat shade, no stroke
                }
            }

            using var font = new Font("Segoe UI", 8.5f);
            using var textBrush = new SolidBrush(TextColor);

            // Ghost box edges drawn on top - red when the ghost collides (issue #34).
            if (toggles.ShowGhost && scene.GhostBoxEdges != null)
            {
                using var edgePen = new Pen(scene.GhostColliding ? CollisionColor : GhostStroke, 1.5f);
                foreach (var e in scene.GhostBoxEdges)
                {
                    var a = ToView(e[0], e[1], e[2], eye, right, up, fwd);
                    var b = ToView(e[3], e[4], e[5], eye, right, up, fwd);
                    if (ClipSegment(a, b, out var qa, out var qb))
                        g.DrawLine(edgePen, Project(qa, focal, width, height), Project(qb, focal, width, height));
                }
            }

            // Nearby grids as collision wireframes (issue #34): dim steel when the
            // ghost is clear, warning red when it overlaps; name label at the center.
            if (toggles.ShowNearbyGrids && scene.OtherBoxes.Count > 0)
            {
                foreach (var box in scene.OtherBoxes)
                {
                    var nbColor = box.OverlapsGhost ? CollisionColor : OtherBoxColor;
                    using var nbPen = new Pen(nbColor, 1.2f);
                    foreach (var e in box.Edges)
                    {
                        var a = ToView(e[0], e[1], e[2], eye, right, up, fwd);
                        var b = ToView(e[3], e[4], e[5], eye, right, up, fwd);
                        if (ClipSegment(a, b, out var qa, out var qb))
                            g.DrawLine(nbPen, Project(qa, focal, width, height), Project(qb, focal, width, height));
                    }
                    double nbCx = 0, nbCy = 0, nbCz = 0;
                    for (int k = 0; k < 8; k++) { nbCx += box.Corners[k * 3]; nbCy += box.Corners[k * 3 + 1]; nbCz += box.Corners[k * 3 + 2]; }
                    var nbV = ToView(nbCx / 8, nbCy / 8, nbCz / 8, eye, right, up, fwd);
                    if (nbV.Z >= NearZ)
                    {
                        var nbP = Project(nbV, focal, width, height);
                        using var nbBrush = new SolidBrush(box.OverlapsGhost ? CollisionColor : OtherBoxLabelColor);
                        g.DrawString($"{box.Name} #{box.Index}", font, nbBrush, nbP.X + 4, nbP.Y - 12);
                    }
                }
            }

            // Dashed player <-> grid link.
            if (toggles.ShowLink && scene.HasBox)
            {
                var a = ToView(0, 0, 0, eye, right, up, fwd);
                var b = ToView(scene.GridCenterScene.X, scene.GridCenterScene.Y, scene.GridCenterScene.Z, eye, right, up, fwd);
                if (ClipSegment(a, b, out var qa, out var qb))
                {
                    using var linkPen = new Pen(LinkColor) { DashStyle = DashStyle.Dash };
                    g.DrawLine(linkPen, Project(qa, focal, width, height), Project(qb, focal, width, height));
                }
            }

            // Grid label: distance from player, at the grid center (as in the page).
            // Skipped when no player was found (e.g. blueprint view) - the distance
            // to the origin would be meaningless there.
            if (toggles.ShowGrid && scene.HasBox && scene.HasPlayer)
            {
                var v = ToView(scene.GridCenterScene.X, scene.GridCenterScene.Y, scene.GridCenterScene.Z, eye, right, up, fwd);
                if (v.Z >= NearZ)
                {
                    var p = Project(v, focal, width, height);
                    g.DrawString(FmtDist(scene.PlayerGridDist) + " from player", font, textBrush, p.X + 6, p.Y - 14);
                }
            }

            // Ghost origin marker.
            if (toggles.ShowGhost && scene.GhostWorld.HasValue)
            {
                var v = ToView(scene.GhostWorld.Value.X - scene.PlayerWorld.X,
                               scene.GhostWorld.Value.Y - scene.PlayerWorld.Y,
                               scene.GhostWorld.Value.Z - scene.PlayerWorld.Z, eye, right, up, fwd);
                if (v.Z >= NearZ)
                {
                    var p = Project(v, focal, width, height);
                    using var dot = new SolidBrush(GhostOriginColor);
                    g.FillEllipse(dot, p.X - 4, p.Y - 4, 8, 8);
                    g.DrawString("preview origin", font, textBrush, p.X + 8, p.Y - 14);
                }
            }

            // Player marker: axis tripod + dot + label, at the scene origin.
            if (toggles.ShowPlayer)
            {
                var o = ToView(0, 0, 0, eye, right, up, fwd);
                if (o.Z >= NearZ)
                {
                    var op = Project(o, focal, width, height);
                    DrawAxisArm(g, o, 12, 0, 0, "X", AxisXColor, font, textBrush, focal, width, height, eye, right, up, fwd);
                    DrawAxisArm(g, o, 0, 12, 0, "Y", AxisYColor, font, textBrush, focal, width, height, eye, right, up, fwd);
                    DrawAxisArm(g, o, 0, 0, 12, "Z", AxisZColor, font, textBrush, focal, width, height, eye, right, up, fwd);
                    using var dot = new SolidBrush(PlayerColor);
                    g.FillEllipse(dot, op.X - 5, op.Y - 5, 10, 10);
                    g.DrawString("Player (origin)", font, textBrush, op.X + 8, op.Y - 14);
                }
            }

            // Grid-origin attachment marker (blueprint view, issue #37 stage 3):
            // tripod along the grid's own axes + dot + label, at the grid's world
            // origin - the point a pasted blueprint lands on.
            if (toggles.ShowOriginMarker && scene.OriginMarkerWorld.HasValue)
            {
                var om = scene.OriginMarkerWorld.Value;
                var v = ToView(om.X, om.Y, om.Z, eye, right, up, fwd);
                if (v.Z >= NearZ)
                {
                    double arm = Math.Max(2, scene.GridSpan * 0.12);
                    DrawAxisArmFrom(g, om, AxisTip(om, scene.FaceNormals[0], arm), "X", AxisXColor,
                        font, textBrush, focal, width, height, eye, right, up, fwd);
                    DrawAxisArmFrom(g, om, AxisTip(om, scene.FaceNormals[2], arm), "Y", AxisYColor,
                        font, textBrush, focal, width, height, eye, right, up, fwd);
                    DrawAxisArmFrom(g, om, AxisTip(om, scene.FaceNormals[4], arm), "Z", AxisZColor,
                        font, textBrush, focal, width, height, eye, right, up, fwd);
                    var p = Project(v, focal, width, height);
                    using var dot = new SolidBrush(OriginMarkerColor);
                    g.FillEllipse(dot, p.X - 5, p.Y - 5, 10, 10);
                    g.DrawString("grid origin (paste anchor)", font, textBrush, p.X + 8, p.Y - 14);
                }
            }
        }
        finally
        {
            foreach (var b in gridBrushes) b?.Dispose();
            foreach (var b in meshBrushes) b?.Dispose();
        }
        return bmp;
    }

    private static void DrawAxisArm(Graphics g, (double X, double Y, double Z) originView,
        double ax, double ay, double az, string label, Color color,
        Font font, SolidBrush textBrush, double focal, int width, int height,
        WorldPos eye, WorldPos right, WorldPos up, WorldPos fwd)
    {
        var tip = ToView(ax, ay, az, eye, right, up, fwd);
        if (!ClipSegment(originView, tip, out var qa, out var qb)) return;
        using var pen = new Pen(color);
        g.DrawLine(pen, Project(qa, focal, width, height), Project(qb, focal, width, height));
        if (tip.Z >= NearZ)
        {
            var p = Project(tip, focal, width, height);
            g.DrawString(label, font, textBrush, p.X + 4, p.Y - 12);
        }
    }

    /// <summary>Point at distance <paramref name="len"/> from <paramref name="from"/> along a unit axis.</summary>
    private static WorldPos AxisTip(WorldPos from, double[] axis, double len) =>
        new WorldPos(from.X + axis[0] * len, from.Y + axis[1] * len, from.Z + axis[2] * len);

    /// <summary>
    /// Axis arm between two arbitrary world points (the grid-origin marker sits away
    /// from the scene origin, unlike the player tripod which is at the origin).
    /// </summary>
    private static void DrawAxisArmFrom(Graphics g, WorldPos from, WorldPos to, string label, Color color,
        Font font, SolidBrush textBrush, double focal, int width, int height,
        WorldPos eye, WorldPos right, WorldPos up, WorldPos fwd)
    {
        var a = ToView(from.X, from.Y, from.Z, eye, right, up, fwd);
        var b = ToView(to.X, to.Y, to.Z, eye, right, up, fwd);
        if (!ClipSegment(a, b, out var qa, out var qb)) return;
        using var pen = new Pen(color) { Width = 1.5f };
        g.DrawLine(pen, Project(qa, focal, width, height), Project(qb, focal, width, height));
        if (b.Z >= NearZ)
        {
            var p = Project(b, focal, width, height);
            g.DrawString(label, font, textBrush, p.X + 4, p.Y - 12);
        }
    }
}