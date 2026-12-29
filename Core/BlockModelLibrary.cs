using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SE2SaveEditor.Core;

// ============================================================================
// BlockModelLibrary - resolves block-definition GUIDs to the game's baked model
// files and extracts their triangle geometry for the 3D viewer (issue #33).
//
// Resolution chain (verified end-to-end by the asset probe):
//   block entity -> DefinitionGuidOf -> contentcache-mapping.tsv (GUID -> relative
//   path) -> scan the resolved folder (and its parent) for a *.def whose
//   $Value.Model is a GUID string -> tsv lookup -> model file.
//
// Two model container families exist:
//   *.vrm       root chunk Keen.VRage.Core.Model.Data.ModelData  -> baked triangle
//               mesh in LOD chunks Vertex_0..3 (positions + triangle indices).
//   *.armblock  root chunk Keen.VRage.Game.Armor.Data.ArmorBlockModel -> procedural,
//               no baked mesh; the silhouette is reconstructed offline from the model's
//               BoundingBox clipped by its CoveringSurfaces half-spaces (issue #43), so
//               these resolve to a synthesized mesh. Silhouettes that equal a uniform bbox
//               (pure cuboids) keep HasMesh=false and the cheap box fallback.
//
// Extraction reads only Vertex_<i> chunks: Vertices is a typed Vector3[] (public
// Single X/Y/Z fields) and TriangleIndices an int[], so the fast path is a direct
// array copy - no per-element reflection. Everything is cached per definition GUID.
// The GUI consumes the neutral BlockModel DTOs and never touches game assemblies.
// ============================================================================

public sealed class BlockModelLibrary
{
    private readonly string _contentRoot;

    private Dictionary<string, string> _tsv;            // definition/model GUID -> relative path
    private readonly Dictionary<string, string> _resolved = new();   // defGuid -> model path ("" = none)
    private readonly Dictionary<string, string> _reasons = new();    // defGuid -> miss reason ("" = ok)
    private readonly Dictionary<string, BlockModel> _models = new(); // defGuid -> parsed model
    private readonly Dictionary<string, BlockMaterialTextures> _textures = new(StringComparer.OrdinalIgnoreCase); // materialGuid -> resolved textures
    private bool _contextPushed;

    public BlockModelLibrary(string contentRoot = null)
    {
        _contentRoot = contentRoot ?? ResolveContentRoot();
    }

    /// <summary>True when a content root (with the mapping TSV) was found.</summary>
    public bool Available => _contentRoot != null && File.Exists(Path.Combine(_contentRoot, "contentcache-mapping.tsv"));

    /// <summary>Derive the content root from CoreEnv.GameDir: &lt;parent&gt;\GameData\Vanilla\Content,
    /// falling back to any GameData\*\Content that carries the mapping TSV. Null if absent.</summary>
    public static string ResolveContentRoot()
    {
        var parent = Path.GetDirectoryName(CoreEnv.GameDir);
        if (parent == null) return null;
        var vanilla = Path.Combine(parent, "GameData", "Vanilla", "Content");
        if (File.Exists(Path.Combine(vanilla, "contentcache-mapping.tsv"))) return vanilla;
        var gd = Path.Combine(parent, "GameData");
        if (Directory.Exists(gd))
        {
            foreach (var sub in Directory.GetDirectories(gd))
            {
                var c = Path.Combine(sub, "Content");
                if (File.Exists(Path.Combine(c, "contentcache-mapping.tsv"))) return c;
            }
        }
        return null;
    }

    /// <summary>Resolve + parse the model for one block-definition GUID (cached). HasMesh is
    /// false when the definition is unknown, is a pure-cuboid armor block (box fallback is
    /// already exact), or fails to parse - the caller falls back to box rendering.</summary>
    public BlockModel GetModel(string defGuid)
    {
        string key = defGuid ?? "?";
        if (_models.TryGetValue(key, out var cached)) return cached;

        var model = new BlockModel { Guid = key };
        string path = ResolveModelPath(key);
        if (path != null)
        {
            model.SourceFile = Path.GetFileName(path);
            string ext = Path.GetExtension(path);
            if (ext.Equals(".vrm", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".armblock", StringComparison.OrdinalIgnoreCase))
            {
                var parsed = ParseVrm(path, key);
                if (parsed != null) model = parsed;
            }
            // other extensions: leave HasMesh=false (box fallback).
        }
        model.Guid = key;
        _models[key] = model;
        return model;
    }

    /// <summary>Why a definition has no extractable mesh ("": resolved ok, or not attempted).
    /// Useful for the CLI 'models' diagnostics.</summary>
    public string GetMissReason(string defGuid)
    {
        string key = defGuid ?? "?";
        GetModel(key); // ensure resolution ran
        return _reasons.TryGetValue(key, out var r) ? r : "";
    }

    // ---------------------------------------------------------------- resolution

    private Dictionary<string, string> LoadTsv()
    {
        var tsv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_contentRoot == null) return tsv;
        var path = Path.Combine(_contentRoot, "contentcache-mapping.tsv");
        if (!File.Exists(path)) return tsv;
        foreach (var line in File.ReadLines(path))
        {
            int t1 = line.IndexOf('\t'); if (t1 < 0) continue;
            int t2 = line.IndexOf('\t', t1 + 1); if (t2 < 0) continue;
            tsv[line.Substring(0, t1)] = line.Substring(t2 + 1);
        }
        return tsv;
    }

    private string ResolveModelPath(string defGuid)
    {
        if (_resolved.TryGetValue(defGuid, out var hit)) return hit.Length == 0 ? null : hit;
        _tsv ??= LoadTsv();

        string reason;
        string path = ResolveModelPathInternal(defGuid, out reason);
        _resolved[defGuid] = path ?? "";
        _reasons[defGuid] = reason ?? "";
        return path;
    }

    private string ResolveModelPathInternal(string defGuid, out string reason)
    {
        reason = "";
        if (string.IsNullOrEmpty(defGuid) || defGuid == "?") { reason = "no definition GUID"; return null; }
        if (_contentRoot == null) { reason = "content root not found"; return null; }
        if (!_tsv.TryGetValue(defGuid, out var rel)) { reason = "def GUID not in TSV"; return null; }

        string defPath = Path.Combine(_contentRoot, rel);
        if (!File.Exists(defPath)) { reason = "TSV path missing on disk"; return null; }

        // The model reference lives in a sibling .def whose file name varies per block
        // family. Scan the resolved file's folder, then the parent folder, for any .def
        // whose $Value.Model is a GUID string.
        string folder = Path.GetDirectoryName(defPath);
        for (int level = 0; level < 2 && !string.IsNullOrEmpty(folder); level++)
        {
            string[] defs;
            try { defs = Directory.GetFiles(folder, "*.def"); }
            catch { folder = Path.GetDirectoryName(folder); continue; }
            foreach (string d in defs)
            {
                string modelGuid = TryReadModelGuid(d);
                if (modelGuid == null) continue;
                if (!_tsv.TryGetValue(modelGuid, out var rel2)) { reason = "model GUID not in TSV"; return null; }
                string modelPath = Path.Combine(_contentRoot, rel2);
                if (!File.Exists(modelPath)) { reason = "model file missing on disk"; return null; }
                return modelPath;
            }
            folder = Path.GetDirectoryName(folder);
        }
        reason = "no .def with $Value.Model in folder or parent";
        return null;
    }

    private static string TryReadModelGuid(string defPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(defPath));
            if (!doc.RootElement.TryGetProperty("$Value", out var value) || value.ValueKind != JsonValueKind.Object) return null;
            if (!value.TryGetProperty("Model", out var m)) return null;
            string s = m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (string.IsNullOrEmpty(s)) return null;
            return s.StartsWith("{G}") ? s.Substring(3) : s;
        }
        catch { return null; }
    }

    // ---------------------------------------------------------------- .vrm parsing

    private BlockModel ParseVrm(string path, string defGuid)
    {
        var model = new BlockModel { Guid = defGuid ?? "?", SourceFile = Path.GetFileName(path) };
        try
        {
            if (!_contextPushed) { _contextPushed = true; SaveEngine.PushGameMetadataContext(); }

            using var fs = File.OpenRead(path);
            using var ctx = SaveEngine.MakeReadContext(fs);
            var readerType = FindType("BinaryArchiveReader", "Keen.VRage");
            if (readerType == null) return model;
            var ctor = PickReaderCtor(readerType, ctx);
            if (ctor == null) return model;
            var reader = ctor.Invoke(BuildReaderArgs(ctor, ctx));

            // Main chunk type by extension; on a mismatch the serializer names the real
            // chunk type in its message - retry once with that type.
            string ext = Path.GetExtension(path).ToLowerInvariant();
            Type modelType = ext == ".armblock"
                ? FindType("ArmorBlockModel", "Keen.VRage")
                : FindType("ModelData", "Keen.VRage.Core");
            var readMain = readerType.GetMethods().FirstOrDefault(m =>
                m.Name == "ReadMainChunk" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
            if (modelType == null || readMain == null) return model;

            object mainChunk;
            try { mainChunk = readMain.MakeGenericMethod(modelType).Invoke(reader, null); }
            catch (Exception ex)
            {
                var inner = Unwrap(ex);
                var mm = Regex.Match(inner.Message, @"chunk type ([\w\.]+)");
                Type retry = mm.Success ? FindType(mm.Groups[1].Value.Split('.').Last(), null) : null;
                if (retry == null || retry == modelType) return model;
                mainChunk = readMain.MakeGenericMethod(retry).Invoke(reader, null);
            }
            if (mainChunk == null) return model;
            // Procedural armor blocks carry no baked mesh: reconstruct the silhouette
            // from BoundingBox + CoveringSurfaces (issue #43).
            if (mainChunk.GetType().Name == "ArmorBlockModel")
            {
                TryBuildArmorMesh(model, mainChunk);
                return model;
            }

            // Baked .vrm: record the material GUIDs the mesh references (issue #43 part 2) so the
            // texture layer can resolve albedo / normal / extension DDS files for them.
            TryReadMaterialGuids(model, mainChunk);

            var vertexType = FindType("VertexData", "Keen.VRage.Core");
            var readChunk = readerType.GetMethods().FirstOrDefault(m =>
                m.Name == "ReadChunk" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
            if (vertexType == null || readChunk == null) return model;

            for (int lod = 0; lod <= 3; lod++)
            {
                try
                {
                    var vd = readChunk.MakeGenericMethod(vertexType).Invoke(reader, new object[] { "Vertex_" + lod });
                    var mesh = ExtractMesh(vd);
                    if (mesh != null && mesh.Indices.Length >= 3)
                    {
                        ReCenter(mesh);
                        model.Lods.Add(mesh);
                    }
                }
                catch { /* LOD chunk absent for this model */ }
            }
            model.HasMesh = model.Lods.Count > 0;
        }
        catch { /* leave HasMesh=false; caller falls back to the box */ }
        return model;
    }

    private static BlockModelMesh ExtractMesh(object vertexData)
    {
        if (vertexData == null) return null;
        var vcol = GetMember(vertexData, "Vertices");
        var tcol = GetMember(vertexData, "TriangleIndices");
        if (vcol == null || tcol == null) return null;

        double[] positions;
        if (vcol is Keen.VRage.Library.Mathematics.Vector3[] v3)   // fast path: typed array
        {
            positions = new double[v3.Length * 3];
            for (int i = 0; i < v3.Length; i++)
            {
                positions[3 * i] = v3[i].X;
                positions[3 * i + 1] = v3[i].Y;
                positions[3 * i + 2] = v3[i].Z;
            }
        }
        else positions = ReadPositionsReflect(vcol);
        if (positions == null) return null;

        int[] indices = tcol is int[] ia ? ia : ReadIndicesReflect(tcol);
        if (indices == null || indices.Length < 3) return null;

        return new BlockModelMesh { Positions = positions, Indices = indices };
    }

    // ---------------------------------------------------------------- texture resolution (issue #43 part 2)

    /// <summary>Collect the de-duplicated material GUIDs from ModelData.MaterialAssignments. Only
    /// the dictionary VALUES (Guid) are read - the MeshMaterialId keys are never touched, avoiding
    /// struct-serialization pitfalls. Base assignments cover the textured population; MaterialState
    /// overrides are deliberately not applied yet.</summary>
    private static void TryReadMaterialGuids(BlockModel model, object mainChunk)
    {
        try
        {
            if (GetMember(mainChunk, "MaterialAssignments") is not System.Collections.IDictionary dict) return;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object v in dict.Values)
            {
                if (v is Guid g && g != Guid.Empty && seen.Add(g.ToString()))
                    model.MaterialGuids.Add(g.ToString());
            }
        }
        catch { /* no readable materials; the renderer falls back to flat shading */ }
    }

    /// <summary>Resolve every material texture set one block definition references: one entry per
    /// distinct material GUID that resolves to at least one DDS file on disk. Definitions with no
    /// materials (armor, unresolved models) yield an empty list.</summary>
    public List<BlockMaterialTextures> GetDefTextures(string defGuid)
    {
        var model = GetModel(defGuid);
        var list = new List<BlockMaterialTextures>();
        foreach (var mg in model.MaterialGuids)
        {
            var t = ResolveMaterialTextures(mg);
            if (!string.IsNullOrEmpty(t.ColorMetalPath) || !string.IsNullOrEmpty(t.NormalRoughnessPath) || !string.IsNullOrEmpty(t.ExtensionsPath))
                list.Add(t);
        }
        return list;
    }

    /// <summary>Resolve one material GUID to its PBR material def and the DDS files it references
    /// (cached per GUID): material GUID -&gt; TSV -&gt; PBRMaterialDefinition .def -&gt; ColorMetal /
    /// NormalRoughness / Extensions texture GUIDs -&gt; TSV -&gt; DDS paths. Unresolved channels stay
    /// empty so the renderer can fall back to flat shading.</summary>
    public BlockMaterialTextures ResolveMaterialTextures(string materialGuid)
    {
        if (string.IsNullOrEmpty(materialGuid)) return new BlockMaterialTextures();
        if (_textures.TryGetValue(materialGuid, out var cached)) return cached;
        var t = ResolveMaterialDef(materialGuid);
        _textures[materialGuid] = t;
        return t;
    }

    private BlockMaterialTextures ResolveMaterialDef(string materialGuid)
    {
        var t = new BlockMaterialTextures { MaterialGuid = materialGuid };
        if (_contentRoot == null || !_tsv.TryGetValue(materialGuid, out var rel)) return t;
        string defPath = Path.Combine(_contentRoot, rel);
        if (!File.Exists(defPath)) return t;
        t.SourceDef = Path.GetFileName(defPath);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(defPath));
            if (!doc.RootElement.TryGetProperty("$Value", out var value) || value.ValueKind != JsonValueKind.Object) return t;
            ReadTextureChannel(value, "ColorMetalTexture", out t.ColorMetalGuid, out t.ColorMetalPath);
            ReadTextureChannel(value, "NormalRoughnessTexture", out t.NormalRoughnessGuid, out t.NormalRoughnessPath);
            ReadTextureChannel(value, "ExtensionsTexture", out t.ExtensionsGuid, out t.ExtensionsPath);
        }
        catch { /* unreadable def; leave channels empty */ }
        return t;
    }

    /// <summary>Read one texture GUID property from the PBR def (a "{G}guid" string), resolve it
    /// through the TSV and report the GUID plus the DDS path when the file exists on disk.</summary>
    private void ReadTextureChannel(JsonElement value, string property, out string guid, out string path)
    {
        guid = ""; path = "";
        if (!value.TryGetProperty(property, out var m)) return;
        string s = m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        if (string.IsNullOrEmpty(s)) return;
        guid = s.StartsWith("{G}") ? s.Substring(3) : s;
        if (_tsv.TryGetValue(guid, out var rel) && !string.IsNullOrEmpty(rel))
        {
            string p = Path.Combine(_contentRoot, rel);
            if (File.Exists(p)) path = p;
        }
    }

    private static double[] ReadPositionsReflect(object col)
    {
        if (col is not System.Collections.IEnumerable en) return null;
        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        FieldInfo xf = null, yf = null, zf = null;
        PropertyInfo xp = null, yp = null, zp = null;
        var list = new List<double>();
        foreach (object e in en)
        {
            if (e == null) { list.Add(0); list.Add(0); list.Add(0); continue; }
            if (xf == null && xp == null)
            {
                var t = e.GetType();
                xf = t.GetField("X", F); xp = t.GetProperty("X", F);
                yf = t.GetField("Y", F); yp = t.GetProperty("Y", F);
                zf = t.GetField("Z", F); zp = t.GetProperty("Z", F);
            }
            list.Add(Coord(xf, xp, e)); list.Add(Coord(yf, yp, e)); list.Add(Coord(zf, zp, e));
        }
        return list.ToArray();
    }

    private static double Coord(FieldInfo f, PropertyInfo p, object e)
    {
        try
        {
            object v = f != null ? f.GetValue(e) : (p != null ? p.GetValue(e) : null);
            return v == null ? 0 : Convert.ToDouble(v);
        }
        catch { return 0; }
    }

    private static int[] ReadIndicesReflect(object col)
    {
        if (col is int[] ia) return ia;
        if (col is not System.Collections.IEnumerable en) return null;
        var list = new List<int>();
        foreach (object e in en) list.Add(e == null ? 0 : Convert.ToInt32(e));
        return list.ToArray();
    }

    /// <summary>Shift a mesh so its bounding-box center sits at the origin and record the
    /// bounding-sphere radius. The viewer aligns this center to each block's box center.</summary>
    private static void ReCenter(BlockModelMesh m)
    {
        if (m.Positions.Length == 0) return;
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        for (int i = 0; i < m.Positions.Length; i += 3)
        {
            double x = m.Positions[i], y = m.Positions[i + 1], z = m.Positions[i + 2];
            if (x < minX) minX = x; if (y < minY) minY = y; if (z < minZ) minZ = z;
            if (x > maxX) maxX = x; if (y > maxY) maxY = y; if (z > maxZ) maxZ = z;
        }
        double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2, cz = (minZ + maxZ) / 2;
        double r2 = 0;
        for (int i = 0; i < m.Positions.Length; i += 3)
        {
            m.Positions[i] -= cx; m.Positions[i + 1] -= cy; m.Positions[i + 2] -= cz;
            double x = m.Positions[i], y = m.Positions[i + 1], z = m.Positions[i + 2];
            double d = x * x + y * y + z * z;
            if (d > r2) r2 = d;
        }
        m.Radius = Math.Sqrt(r2);
    }

    // ---------------------------------------------------------------- .armblock silhouette (issue #43)

    // One armor integer unit = 0.125 m (calibrated: Cube_50 bbox [-2,2]^3 <-> the 0.5 m block).
    private const double ArmorUnitMeters = 0.125;
    private const double ClipEps = 1e-9;

    /// <summary>Reconstruct a procedural armor block's silhouette: clip the model BoundingBox by
    /// the CoveringSurfaces half-spaces (interior side normal.p + D &lt;= 0; normals outward -
    /// verified across cube/half/slope/tip samples). Armor blocks are convex, so the clip is the
    /// exact silhouette. Emits one LOD triangle soup in meters, wound CW-from-outside like the
    /// .vrm meshes (the viewer negates the triangle cross product for the outward normal). The
    /// model origin stays at the block-cell center (no re-centering), so offset silhouettes -
    /// e.g. a half-block occupying the upper half of its cell - land where the game puts them.
    /// Silhouettes equal to a uniform bbox keep the cheap box fallback.</summary>
    private void TryBuildArmorMesh(BlockModel model, object armorModel)
    {
        try
        {
            var bb = GetMember(armorModel, "BoundingBox");
            var min = bb == null ? null : GetMember(bb, "Min");
            var max = bb == null ? null : GetMember(bb, "Max");
            if (min == null || max == null) return;
            var lo = new[] { Iv(min, "X"), Iv(min, "Y"), Iv(min, "Z") };
            var hi = new[] { Iv(max, "X"), Iv(max, "Y"), Iv(max, "Z") };

            var planes = new List<(double X, double Y, double Z, double D)>();
            var cov = GetMember(armorModel, "CoveringSurfaces") as System.Collections.IEnumerable;
            if (cov != null)
                foreach (object area in cov)
                {
                    if (area == null) continue;
                    var plane = GetMember(area, "Plane");
                    var n = plane == null ? null : GetMember(plane, "Normal");
                    if (n == null) continue;
                    planes.Add((Iv(n, "X"), Iv(n, "Y"), Iv(n, "Z"), Iv(plane, "D")));
                }

            // A tangent plane does not cut; only a strictly-cutting one changes the silhouette.
            bool cuts = false;
            foreach (var p in planes)
            {
                double f = p.X * (p.X >= 0 ? hi[0] : lo[0])
                         + p.Y * (p.Y >= 0 ? hi[1] : lo[1])
                         + p.Z * (p.Z >= 0 ? hi[2] : lo[2]) + p.D;
                if (f > ClipEps) { cuts = true; break; }
            }

            if (!cuts)
            {
                // Silhouette equals the bbox. A uniform bbox is already exact as the box
                // fallback; a non-uniform one (e.g. a half-block) still needs a mesh so the
                // extent is right.
                int ex = hi[0] - lo[0], ey = hi[1] - lo[1], ez = hi[2] - lo[2];
                if (ex == ey && ex == ez) return;
                EmitMesh(model, BoxFaces(lo, hi));
                return;
            }

            // Sutherland-Hodgman clip of the bbox polyhedron, one plane at a time.
            var faces = BoxFaces(lo, hi);
            foreach (var p in planes)
            {
                var cap = new List<double[]>();
                var next = new List<List<double[]>>();
                foreach (var face in faces)
                {
                    int n = face.Count;
                    var inside = new List<double[]>();
                    for (int i = 0; i < n; i++)
                    {
                        var a = face[i];
                        var b = face[(i + 1) % n];
                        double da = p.X * a[0] + p.Y * a[1] + p.Z * a[2] + p.D;
                        double db = p.X * b[0] + p.Y * b[1] + p.Z * b[2] + p.D;
                        bool aIn = da <= ClipEps, bIn = db <= ClipEps;
                        if (aIn == bIn) { if (aIn) inside.Add(a); continue; }
                        var x = Intersect(a, b, da, db);
                        cap.Add(x);
                        if (aIn) inside.Add(a);
                        inside.Add(x);
                    }
                    if (inside.Count >= 3) next.Add(inside);
                }
                var capFace = CapFace(cap, p);
                if (capFace != null) next.Add(capFace);
                faces = next;
                if (faces.Count == 0) return; // clipped away entirely -> keep the box
            }
            EmitMesh(model, faces);
        }
        catch { /* leave HasMesh=false; caller falls back to the box */ }
    }

    /// <summary>The six quads of an integer bbox, as clipping-ready faces (cyclic vertex order;
    /// winding is fixed later by EmitMesh).</summary>
    private static List<List<double[]>> BoxFaces(int[] lo, int[] hi)
    {
        double[] P(int i, int j, int k) => new[] { (double)i, (double)j, (double)k };
        return new List<List<double[]>>
        {
            new() { P(lo[0], lo[1], lo[2]), P(lo[0], hi[1], lo[2]), P(lo[0], hi[1], hi[2]), P(lo[0], lo[1], hi[2]) },
            new() { P(hi[0], lo[1], lo[2]), P(hi[0], lo[1], hi[2]), P(hi[0], hi[1], hi[2]), P(hi[0], hi[1], lo[2]) },
            new() { P(lo[0], lo[1], lo[2]), P(lo[0], lo[1], hi[2]), P(hi[0], lo[1], hi[2]), P(hi[0], lo[1], lo[2]) },
            new() { P(lo[0], hi[1], lo[2]), P(hi[0], hi[1], lo[2]), P(hi[0], hi[1], hi[2]), P(lo[0], hi[1], hi[2]) },
            new() { P(lo[0], lo[1], lo[2]), P(hi[0], lo[1], lo[2]), P(hi[0], hi[1], lo[2]), P(lo[0], hi[1], lo[2]) },
            new() { P(lo[0], lo[1], hi[2]), P(lo[0], hi[1], hi[2]), P(hi[0], hi[1], hi[2]), P(hi[0], lo[1], hi[2]) },
        };
    }

    private static double[] Intersect(double[] a, double[] b, double da, double db)
    {
        double t = da / (da - db);
        return new[] { a[0] + t * (b[0] - a[0]), a[1] + t * (b[1] - a[1]), a[2] + t * (b[2] - a[2]) };
    }

    /// <summary>Order the cut-plane intersection points into a cap polygon (angle-sorted around
    /// their centroid within the plane). Winding is fixed later by EmitMesh.</summary>
    private static List<double[]> CapFace(List<double[]> pts, (double X, double Y, double Z, double D) p)
    {
        if (pts.Count < 3) return null;
        // Dedupe coincident intersections contributed by adjacent edges.
        var seen = new Dictionary<(long, long, long), double[]>();
        foreach (var q in pts)
        {
            var key = ((long)Math.Round(q[0] * 1e6), (long)Math.Round(q[1] * 1e6), (long)Math.Round(q[2] * 1e6));
            if (!seen.ContainsKey(key)) seen[key] = q;
        }
        if (seen.Count < 3) return null;
        double nl = Math.Sqrt(p.X * p.X + p.Y * p.Y + p.Z * p.Z);
        if (nl < 1e-12) return null;
        double nx = p.X / nl, ny = p.Y / nl, nz = p.Z / nl;
        // In-plane basis: u = normalize(n x t) with t the least-aligned axis; v = n x u.
        double tx, ty, tz;
        if (Math.Abs(nx) <= Math.Abs(ny) && Math.Abs(nx) <= Math.Abs(nz)) { tx = 1; ty = 0; tz = 0; }
        else if (Math.Abs(ny) <= Math.Abs(nz)) { tx = 0; ty = 1; tz = 0; }
        else { tx = 0; ty = 0; tz = 1; }
        double ux = ny * tz - nz * ty, uy = nz * tx - nx * tz, uz = nx * ty - ny * tx;
        double ul = Math.Sqrt(ux * ux + uy * uy + uz * uz);
        if (ul < 1e-12) return null;
        ux /= ul; uy /= ul; uz /= ul;
        double vx = ny * uz - nz * uy, vy = nz * ux - nx * uz, vz = nx * uy - ny * ux;
        double cx = 0, cy = 0, cz = 0;
        foreach (var q in seen.Values) { cx += q[0]; cy += q[1]; cz += q[2]; }
        cx /= seen.Count; cy /= seen.Count; cz /= seen.Count;
        var items = new List<(double[] q, double ang)>();
        foreach (var q in seen.Values)
        {
            double dx = q[0] - cx, dy = q[1] - cy, dz = q[2] - cz;
            items.Add((q, Math.Atan2(dx * vx + dy * vy + dz * vz, dx * ux + dy * uy + dz * uz)));
        }
        items.Sort((m, n2) => m.ang.CompareTo(n2.ang));
        var face = new List<double[]>();
        foreach (var it in items) face.Add(it.q);
        return face;
    }

    /// <summary>Triangulate the clipped polyhedron's faces into one LOD. Each face is reversed
    /// when its vertex cross product points away from the polyhedron centroid, so every triangle
    /// winds CW-from-outside (cross points inward) - the .vrm convention the viewer expects.
    /// Positions are integer armor units scaled to meters; the origin is untouched (block-cell
    /// center), matching how the game places armor. Vertices are deduplicated across faces.</summary>
    private static void EmitMesh(BlockModel model, List<List<double[]>> faces)
    {
        double cx = 0, cy = 0, cz = 0;
        int cnt = 0;
        foreach (var f in faces) foreach (var v in f) { cx += v[0]; cy += v[1]; cz += v[2]; cnt++; }
        if (cnt == 0) return;
        cx /= cnt; cy /= cnt; cz /= cnt;

        var positions = new List<double>();
        var indices = new List<int>();
        var vmap = new Dictionary<(long, long, long), int>();
        foreach (var rawFace in faces)
        {
            var face = DedupeConsecutive(rawFace);
            if (face.Count < 3) continue;
            var v0 = face[0]; var v1 = face[1]; var v2 = face[2];
            double e1x = v1[0] - v0[0], e1y = v1[1] - v0[1], e1z = v1[2] - v0[2];
            double e2x = v2[0] - v0[0], e2y = v2[1] - v0[1], e2z = v2[2] - v0[2];
            double crx = e1y * e2z - e1z * e2y, cry = e1z * e2x - e1x * e2z, crz = e1x * e2y - e1y * e2x;
            double fx = 0, fy = 0, fz = 0;
            foreach (var v in face) { fx += v[0]; fy += v[1]; fz += v[2]; }
            fx /= face.Count; fy /= face.Count; fz /= face.Count;
            if (crx * (fx - cx) + cry * (fy - cy) + crz * (fz - cz) > 0) face.Reverse();

            var idxs = new List<int>(face.Count);
            foreach (var v in face)
            {
                var key = ((long)Math.Round(v[0] * 1e6), (long)Math.Round(v[1] * 1e6), (long)Math.Round(v[2] * 1e6));
                if (!vmap.TryGetValue(key, out int idx))
                {
                    idx = positions.Count / 3;
                    vmap[key] = idx;
                    positions.Add(v[0] * ArmorUnitMeters);
                    positions.Add(v[1] * ArmorUnitMeters);
                    positions.Add(v[2] * ArmorUnitMeters);
                }
                idxs.Add(idx);
            }
            for (int k = 1; k + 1 < idxs.Count; k++)
            {
                indices.Add(idxs[0]);
                indices.Add(idxs[k]);
                indices.Add(idxs[k + 1]);
            }
        }
        if (indices.Count == 0) return;

        double r2 = 0;
        for (int i = 0; i < positions.Count; i += 3)
        {
            double d = positions[i] * positions[i] + positions[i + 1] * positions[i + 1] + positions[i + 2] * positions[i + 2];
            if (d > r2) r2 = d;
        }
        model.Lods.Add(new BlockModelMesh { Positions = positions.ToArray(), Indices = indices.ToArray(), Radius = Math.Sqrt(r2) });
        model.HasMesh = true;
    }

    /// <summary>Drop consecutive duplicate vertices (tangent-plane intersections can repeat a
    /// corner, which would emit degenerate triangles).</summary>
    private static List<double[]> DedupeConsecutive(List<double[]> face)
    {
        var clean = new List<double[]>(face.Count);
        foreach (var v in face)
            if (clean.Count == 0 || !SamePt(clean[clean.Count - 1], v)) clean.Add(v);
        if (clean.Count >= 2 && SamePt(clean[0], clean[clean.Count - 1])) clean.RemoveAt(clean.Count - 1);
        return clean;
    }

    private static bool SamePt(double[] a, double[] b) =>
        Math.Abs(a[0] - b[0]) < 1e-9 && Math.Abs(a[1] - b[1]) < 1e-9 && Math.Abs(a[2] - b[2]) < 1e-9;

    private static int Iv(object v, string name)
    {
        var o = GetMember(v, name);
        return o == null ? 0 : Convert.ToInt32(o);
    }

    // ---------------------------------------------------------------- reflection helpers

    private static Type FindType(string simpleName, string preferredNamespacePrefix)
    {
        Type fallback = null;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
            catch { continue; }
            foreach (var t in types)
            {
                if (t.Name != simpleName) continue;
                if (preferredNamespacePrefix == null || (t.Namespace ?? "").StartsWith(preferredNamespacePrefix)) return t;
                fallback ??= t;
            }
        }
        return fallback;
    }

    private static object GetMember(object obj, string name)
    {
        var t = obj.GetType();
        const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var f = t.GetField(name, F);
        if (f != null) return f.GetValue(obj);
        var p = t.GetProperty(name, F);
        return p?.GetValue(obj);
    }

    private static Exception Unwrap(Exception ex) =>
        ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;

    private static ConstructorInfo PickReaderCtor(Type readerType, object ctx)
    {
        foreach (var c in readerType.GetConstructors())
        {
            var ps = c.GetParameters();
            if (ps.Length >= 1 && ps[0].ParameterType.IsInstanceOfType(ctx)) return c;
        }
        return null;
    }

    private static object[] BuildReaderArgs(ConstructorInfo ctor, object ctx)
    {
        var ps = ctor.GetParameters();
        var args = new object[ps.Length];
        args[0] = ctx;
        for (int i = 1; i < ps.Length; i++)
            args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue
                : (ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null);
        return args;
    }
}