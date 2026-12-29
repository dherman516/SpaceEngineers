namespace SE2SaveEditor.Core;

// ============================================================================
// Collision detection (issue #34): oriented bounding boxes (OBB) for grids.
// A grid's OBB = its local extent box (TryComputeGridLocalBox) rotated by the
// grid's orientation quaternion (TryReadGridOrientation) and anchored at the
// grid's world position. Overlap is separating-axis theorem (SAT): a cheap AABB
// prefilter, then the 6 box axes + 9 cross-product axes. Pure types - no game
// DLLs - so the GUI can use it without referencing the game assemblies.
// ============================================================================

/// <summary>
/// An oriented bounding box: center, half-extents and the three unit local axes
/// in world space. Built from a grid's local extent box + orientation quaternion
/// via <see cref="FromLocalBox"/>. Overlap semantics: two boxes collide when
/// they interpenetrate by more than the tolerance on EVERY separating-axis
/// projection, so exact face-touching (zero gap) is NOT a collision - grids may
/// be placed flush against each other.
/// </summary>
public readonly record struct OBB(
    WorldPos Center,
    double HalfX, double HalfY, double HalfZ,
    double Ax, double Ay, double Az,   // local X axis, world space (unit)
    double Bx, double By, double Bz,   // local Y axis, world space (unit)
    double Cx, double Cy, double Cz)   // local Z axis, world space (unit)
{
    /// <summary>Build the OBB of a grid (or a move-preview ghost): the local box
    /// [lo..hi] rotated by (qx..qw) and anchored at <paramref name="anchor"/> -
    /// the grid's world position for obstacles, the ghost's preview position for
    /// the moving grid. Same rotation math the placement code uses.</summary>
    public static OBB FromLocalBox(WorldPos anchor,
        double loX, double loY, double loZ, double hiX, double hiY, double hiZ,
        double qx, double qy, double qz, double qw)
    {
        SaveEngine.RotateByQuat((loX + hiX) / 2, (loY + hiY) / 2, (loZ + hiZ) / 2,
            qx, qy, qz, qw, out double cx, out double cy, out double cz);
        SaveEngine.RotateByQuat(1, 0, 0, qx, qy, qz, qw, out double ax, out double ay, out double az);
        SaveEngine.RotateByQuat(0, 1, 0, qx, qy, qz, qw, out double bx, out double by, out double bz);
        SaveEngine.RotateByQuat(0, 0, 1, qx, qy, qz, qw, out double cxx, out double cyy, out double czz);
        return new OBB(
            new WorldPos(anchor.X + cx, anchor.Y + cy, anchor.Z + cz),
            (hiX - loX) / 2, (hiY - loY) / 2, (hiZ - loZ) / 2,
            ax, ay, az, bx, by, bz, cxx, cyy, czz);
    }

    /// <summary>Half-extent of this box's projection onto direction (ax, ay, az).
    /// Correct for non-unit axes too, which keeps the SAT cross-product axes
    /// cheap (no normalization needed - both sides scale identically).</summary>
    public double ProjectRadius(double ax, double ay, double az) =>
        HalfX * Math.Abs(Ax * ax + Ay * ay + Az * az) +
        HalfY * Math.Abs(Bx * ax + By * ay + Bz * az) +
        HalfZ * Math.Abs(Cx * ax + Cy * ay + Cz * az);

    /// <summary>True when the two boxes interpenetrate by more than
    /// <paramref name="tol"/> meters on every separating-axis projection.
    /// tol defaults to 1 micrometer: far above float noise at world-scale
    /// coordinates, far below anything physically meaningful.</summary>
    public bool Overlaps(OBB o, double tol = 1e-6)
    {
        double dx = o.Center.X - Center.X;
        double dy = o.Center.Y - Center.Y;
        double dz = o.Center.Z - Center.Z;

        // AABB prefilter: cheap reject before the 15-axis test. World-axis half
        // extents are just the projection radii onto the unit axes.
        if (Math.Abs(dx) > ProjectRadius(1, 0, 0) + o.ProjectRadius(1, 0, 0) + tol) return false;
        if (Math.Abs(dy) > ProjectRadius(0, 1, 0) + o.ProjectRadius(0, 1, 0) + tol) return false;
        if (Math.Abs(dz) > ProjectRadius(0, 0, 1) + o.ProjectRadius(0, 0, 1) + tol) return false;

        // SAT: 6 box axes, then the 9 cross-product axes (parallel pairs give a
        // zero-length axis and carry no separating information - skipped).
        var axes = new[]
        {
            new[] { Ax, Ay, Az }, new[] { Bx, By, Bz }, new[] { Cx, Cy, Cz },
            new[] { o.Ax, o.Ay, o.Az }, new[] { o.Bx, o.By, o.Bz }, new[] { o.Cx, o.Cy, o.Cz },
        };
        for (int i = 0; i < 6; i++)
            if (!AxisOk(dx, dy, dz, axes[i][0], axes[i][1], axes[i][2], o, tol)) return false;

        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                double ax1 = axes[i][0], ay1 = axes[i][1], az1 = axes[i][2];
                double ax2 = axes[3 + j][0], ay2 = axes[3 + j][1], az2 = axes[3 + j][2];
                double cx = ay1 * az2 - az1 * ay2;
                double cy = az1 * ax2 - ax1 * az2;
                double cz = ax1 * ay2 - ay1 * ax2;
                if (cx * cx + cy * cy + cz * cz < 1e-12) continue;   // parallel axes
                if (!AxisOk(dx, dy, dz, cx, cy, cz, o, tol)) return false;
            }
        return true;
    }

    /// <summary>One SAT axis: the boxes overlap along it when the center-distance
    /// projection is smaller than the combined projection radii minus tol (so a
    /// zero-gap touch does not count). Instance method so `this` contributes its
    /// own projection radius and `o` its own.</summary>
    private bool AxisOk(double dx, double dy, double dz,
        double ax, double ay, double az, OBB o, double tol)
    {
        double dot = Math.Abs(dx * ax + dy * ay + dz * az);
        return dot < ProjectRadius(ax, ay, az) + o.ProjectRadius(ax, ay, az) - tol;
    }
}