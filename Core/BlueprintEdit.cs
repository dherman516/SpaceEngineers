#nullable disable
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.ObjectBuilders;

namespace SE2SaveEditor.Core;

// ============================================================================
// BlueprintEdit - offline WRITE operations for SE2 blueprints (issue #37, stage 2).
//
// Two commands, both mirroring the save-engine edit discipline:
//   * re-anchor          - shift a grid's block children so a chosen anchor point
//                          (bbox center / cockpit / user point / selected block)
//                          lands on the grid origin (0,0,0), fixing the paste
//                          offset from recon #28 / issue #37. Other grids in a
//                          multi-grid blueprint shift by the same world vector so
//                          the formation stays rigid.
//   * replace-thrusters  - swap thruster definition GUIDs to the equivalent size
//                          in another family (Hydrogen / Ion / Atmospheric share
//                          sizes 1.0 / 2.5 / 5.0 / 7.5 m pairwise).
//
// Write path (WriteBlueprintBundle) mirrors SaveEngine.WriteAndReport:
//   write tmp -> re-read -> verify -> BackupFile(.backups/) -> File.Move over the
//   original. Any failure before the move leaves grid.json.vrb untouched.
// .container-info metadata is intentionally NOT rewritten: stage-1 recon showed
// the game tolerates stale counts (stock blueprints mismatch their own bundle),
// and re-serializing the JSON risks format drift for no verified gain.
// ============================================================================

public static class BlueprintEdit
{
    // ------------------------------------------------------------------------
    // Thruster catalog: definition GUID -> family + size + PCU.
    //
    // Built from the name tables (CompositeNames / BlockDefNames) crossed with
    // BlockSizes.ByCompositeGuid. Families: hydrogen, ion, atmospheric. Sizes
    // that exist in exactly two families form the equivalent pairs (1.0 Ion/Atm,
    // 2.5 Hydro/Atm, 5.0 Ion/Atm, 7.5 Hydro/Ion); sizes unique to one family
    // (0.5, 1.5, 2.0, 10.0 m) have no cross-family equivalent and are skipped.
    // Each (family, size) cell holds two variant GUIDs; the deterministic pick
    // is the ordinal-first one, shown in dry-run output.
    // ------------------------------------------------------------------------

    public sealed class ThrusterInfo
    {
        public string Guid;        // lowercase
        public string Family;      // hydrogen | ion | atmospheric
        public double Size;        // meters (0 when the size is unknown)
        public int Pcu;            // mirrors SumGridPcu: table value, default 1 when unknown
    }

    private static readonly Dictionary<string, ThrusterInfo> ByGuid = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<(string Family, double Size), List<ThrusterInfo>> ByFamilySize = new();
    private static bool _catalogBuilt;

    private static void BuildCatalog()
    {
        if (_catalogBuilt) return;
        _catalogBuilt = true;

        var guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in PcUResearch.PcUCosts.CompositeNames.Keys) guids.Add(k);
        foreach (var k in PcUResearch.PcUCosts.BlockDefNames.Keys) guids.Add(k);

        foreach (var guid in guids)
        {
            string name = PcUResearch.PcUCosts.CompositeNames.TryGetValue(guid, out var n1) ? n1
                        : PcUResearch.PcUCosts.BlockDefNames.TryGetValue(guid, out var n2) ? n2
                        : null;
            string family = FamilyOf(name);
            if (family == null) continue;

            double size = PcUResearch.BlockSizes.ByCompositeGuid.TryGetValue(guid, out double s) ? s : 0;
            int pcu = PcUResearch.PcUCosts.TryGetPcu(guid, out int p) ? p : 1; // mirror SumGridPcu default
            var info = new ThrusterInfo { Guid = guid.ToLowerInvariant(), Family = family, Size = size, Pcu = pcu };
            ByGuid[info.Guid] = info;

            if (size > 0)
            {
                var key = (family, size);
                if (!ByFamilySize.TryGetValue(key, out var list)) { list = new List<ThrusterInfo>(); ByFamilySize[key] = list; }
                list.Add(info);
            }
        }
        foreach (var list in ByFamilySize.Values) list.Sort((a, b) => string.CompareOrdinal(a.Guid, b.Guid));
    }

    private static string FamilyOf(string name)
    {
        if (name == null) return null;
        if (name.StartsWith("ThrusterHydro", StringComparison.OrdinalIgnoreCase)) return "hydrogen";
        if (name.StartsWith("ThrusterIon", StringComparison.OrdinalIgnoreCase)) return "ion";
        if (name.StartsWith("ThrusterAtmo", StringComparison.OrdinalIgnoreCase)) return "atmospheric";
        return null;
    }

    /// <summary>Equivalent-size thruster GUIDs for one family+size, ordinal-sorted (deterministic pick = first).</summary>
    public static List<ThrusterInfo> EquivalentsAt(string family, double size)
    {
        BuildCatalog();
        return ByFamilySize.TryGetValue((family, size), out var list) ? list : new List<ThrusterInfo>();
    }

    /// <summary>The OTHER family offering a thruster of the given size; null when none exists.</summary>
    public static string OtherFamilyAtSize(string family, double size)
    {
        BuildCatalog();
        foreach (var key in new[] { ("hydrogen", size), ("ion", size), ("atmospheric", size) })
            if (key.Item1 != family && ByFamilySize.ContainsKey(key)) return key.Item1;
        return null;
    }

    // ------------------------------------------------------------------------
    // re-anchor
    // ------------------------------------------------------------------------

    /// <summary>
    /// Shift the anchor grid's direct block children so the chosen anchor lands on
    /// the grid origin. Modes: center (bbox center, default), cockpit (first
    /// cockpit block's center), point (user-supplied grid-local point), block
    /// (selected direct-child block's center). Other grids shift by the same
    /// vector rotated into world space (rigid formation). Dry-run reports only.
    /// Exit: 0 ok, 1 usage/not-found, 2 write/verify failure, 3 no grids.
    /// </summary>
    public static int Reanchor(EntityBundle bundle, BlueprintInfo bp, string gridSel, string mode,
        WorldPos? at, int blockIdx, bool dryRun)
    {
        var grids = SaveEngine.EnumerateGrids(bundle);
        if (grids.Count == 0) { CoreEnv.Error("no grids found in the blueprint bundle."); return 3; }

        var g = gridSel != null ? SaveEngine.ResolveGrid(grids, gridSel) : grids[0];
        if (g == null)
        {
            CoreEnv.Error($"no grid matched '{gridSel}' in blueprint '{bp.Name}' (grids run 0..{grids.Count - 1}; see 'blueprints show').");
            return 1;
        }

        if (!SaveEngine.TryComputeGridLocalBox(g.Eob,
                out double loX, out double loY, out double loZ,
                out double hiX, out double hiY, out double hiZ,
                out int blockCount, out int unknownSizeCount, out int unreadableCount))
        {
            CoreEnv.Error($"grid '{g.Name}': no readable direct blocks to anchor on.");
            return 2;
        }

        double qx = 0, qy = 0, qz = 0, qw = 1;
        if (!SaveEngine.TryReadGridOrientation(g.Eob, out qx, out qy, out qz, out qw))
            CoreEnv.Info($"  ! grid '{g.Name}': orientation unreadable, assuming identity.");

        // ---- anchor point per mode ----
        double ax, ay, az;
        string desc;
        switch (mode)
        {
            case "center":
                ax = (loX + hiX) / 2; ay = (loY + hiY) / 2; az = (loZ + hiZ) / 2;
                desc = "bounding-box center";
                break;
            case "cockpit":
                if (!TryFindCockpitCenter(g.Eob, out ax, out ay, out az, out desc))
                {
                    CoreEnv.Error("no readable cockpit block in this grid - use --mode center, --mode point --at <x,y,z>, or --mode block --block <index>.");
                    return 1;
                }
                break;
            case "point":
                if (at == null) { CoreEnv.Error("--mode point requires --at <x,y,z> (grid-local meters)."); return 1; }
                ax = at.Value.X; ay = at.Value.Y; az = at.Value.Z;
                desc = "user point";
                break;
            case "block":
                if (blockIdx < 0) { CoreEnv.Error("--mode block requires --block <index> (0-based direct-child block order)."); return 1; }
                if (!TryBlockCenterByIndex(g.Eob, blockIdx, out ax, out ay, out az, out desc))
                {
                    CoreEnv.Error($"block index {blockIdx} is out of range or its transform is unreadable in grid '{g.Name}'.");
                    return 1;
                }
                break;
            default:
                CoreEnv.Error($"unknown mode '{mode}' (center | cockpit | point | block).");
                return 1;
        }

        double dx = -ax, dy = -ay, dz = -az;
        SaveEngine.RotateByQuat(dx, dy, dz, qx, qy, qz, qw, out double wdx, out double wdy, out double wdz);

        CoreEnv.Info($"blueprint '{bp.Name}': re-anchor grid '{g.Name}' (index {g.Index})");
        CoreEnv.Info($"  mode {mode}: anchor at ({ax:F2}, {ay:F2}, {az:F2}) m [{desc}]");
        CoreEnv.Info($"  shift ({dx:F2}, {dy:F2}, {dz:F2}) m onto {blockCount} direct blocks");
        if (unknownSizeCount > 0)
            CoreEnv.Info($"  ! {unknownSizeCount} block size(s) unknown, defaulting to {PcUResearch.BlockSizes.DefaultSizeMeters} m (box estimate only)");
        if (unreadableCount > 0)
            CoreEnv.Info($"  ! {unreadableCount} unreadable block transform(s) - they will NOT be shifted");

        var others = grids.Where(x => x.Index != g.Index).ToList();
        if (others.Count == 0)
        {
            CoreEnv.Info("  single-grid blueprint - nothing else to shift");
        }
        else
        {
            CoreEnv.Info($"  other grids shift by world vector ({wdx:F2}, {wdy:F2}, {wdz:F2}) m:");
            foreach (var o in others)
            {
                if (o.Position.HasValue)
                    CoreEnv.Info($"    grid '{o.Name}' (index {o.Index}): ({o.Position.Value.X:F1}, {o.Position.Value.Y:F1}, {o.Position.Value.Z:F1}) -> ({o.Position.Value.X + wdx:F1}, {o.Position.Value.Y + wdy:F1}, {o.Position.Value.Z + wdz:F1})");
                else
                    CoreEnv.Info($"    grid '{o.Name}' (index {o.Index}): position unreadable - world shift will be skipped");
            }
        }

        if (dryRun) { CoreEnv.Info("[dry-run] no files written."); return 0; }

        // ---- apply: anchor grid's direct block children (ChildTransform = parent-relative,
        //      so nested content follows its parent block automatically) ----
        int shifted = 0, failed = 0;
        foreach (var child in SaveEngine.DirectChildrenOf(g.Eob))
        {
            if (child == null || !IsBlockEntity(child)) continue;
            object ct = FindChildTransform(child);
            if (ct == null || !SaveEngine.TryReadBlockLocalPosition(ct, out double x, out double y, out double z)) { failed++; continue; }
            if (SaveEngine.TrySetBlockLocalPosition(ct, x + dx, y + dy, z + dz)) shifted++;
            else failed++;
        }
        CoreEnv.Info($"  shifted {shifted} blocks" + (failed > 0 ? $", {failed} unreadable/set-failed" : ""));

        int movedOthers = 0;
        foreach (var o in others)
        {
            if (!o.Position.HasValue) continue;
            if (SaveEngine.TrySetPosition(SaveEngine.ComponentsOf(o.Eob),
                    o.Position.Value.X + wdx, o.Position.Value.Y + wdy, o.Position.Value.Z + wdz))
                movedOthers++;
            else
                CoreEnv.Info($"  ! grid '{o.Name}': no WorldTransform component found - world shift skipped");
        }
        if (others.Count > 0) CoreEnv.Info($"  shifted {movedOthers}/{others.Count} other grids in world space");

        // ---- write + verify: the re-read box center must equal old center + shift ----
        double expCx = (loX + hiX) / 2 + dx, expCy = (loY + hiY) / 2 + dy, expCz = (loZ + hiZ) / 2 + dz;
        int anchorIndex = g.Index, gridCount = grids.Count;
        int rc = WriteBlueprintBundle(bundle, bp.GridFile, $"re-anchor grid '{g.Name}' of blueprint '{bp.Name}'",
            reRead => VerifyReanchor(reRead, anchorIndex, gridCount, expCx, expCy, expCz),
            "verification failed: re-read grid box does not match the expected re-anchored center; original left untouched.");
        if (rc == 0)
            CoreEnv.Info($"DONE: grid '{g.Name}' re-anchored - the {desc} now sits on the grid origin, so pasting places it at the aim point.");
        return rc;
    }

    private static bool VerifyReanchor(EntityBundle reRead, int anchorIndex, int gridCount,
        double expCx, double expCy, double expCz)
    {
        var grids = SaveEngine.EnumerateGrids(reRead);
        if (grids.Count != gridCount) return false;
        var g = grids.FirstOrDefault(x => x.Index == anchorIndex);
        if (g == null) return false;
        if (!SaveEngine.TryComputeGridLocalBox(g.Eob,
                out double loX, out double loY, out double loZ,
                out double hiX, out double hiY, out double hiZ,
                out _, out _, out _)) return false;
        double cx = (loX + hiX) / 2, cy = (loY + hiY) / 2, cz = (loZ + hiZ) / 2;
        return Math.Abs(cx - expCx) < 1e-4 && Math.Abs(cy - expCy) < 1e-4 && Math.Abs(cz - expCz) < 1e-4;
    }

    // ------------------------------------------------------------------------
    // replace-thrusters
    // ------------------------------------------------------------------------

    /// <summary>
    /// Swap thruster definition GUIDs to the equivalent size in another family.
    /// targetFamily == null: auto-swap each thruster to the OTHER family offering
    /// the same size (pairs: 1.0 Ion/Atm, 2.5 Hydro/Atm, 5.0 Ion/Atm, 7.5
    /// Hydro/Ion). targetFamily set: convert every thruster to that family where
    /// the size exists, skip otherwise. Sizes unique to one family (0.5, 1.5, 2.0,
    /// 10.0 m) are reported and skipped. Dry-run reports only.
    /// Exit: 0 ok, 1 usage, 2 write/verify failure, 3 no grids.
    /// </summary>
    public static int ReplaceThrusters(EntityBundle bundle, BlueprintInfo bp, string targetFamily, bool dryRun)
    {
        BuildCatalog();
        var grids = SaveEngine.EnumerateGrids(bundle);
        if (grids.Count == 0) { CoreEnv.Error("no grids found in the blueprint bundle."); return 3; }

        var candidates = new List<(GridInfo Grid, EntityObjectBuilder Eob, ThrusterInfo Src)>();
        foreach (var g in grids)
        {
            SaveEngine.WalkDescendants(g.Eob, e =>
            {
                string guid = SaveEngine.DefinitionGuidOf(e);
                if (guid != null && ByGuid.TryGetValue(guid, out var info))
                    candidates.Add((g, e, info));
            });
        }
        if (candidates.Count == 0) { CoreEnv.Info("no thruster blocks found in this blueprint."); return 0; }

        var plan = new List<(GridInfo Grid, EntityObjectBuilder Eob, ThrusterInfo Src, ThrusterInfo Dst, string Skip)>();
        int pcuDelta = 0;
        foreach (var (g, e, src) in candidates)
        {
            ThrusterInfo dst = null;
            string skip = null;
            if (src.Size <= 0)
                skip = "size unknown";
            else if (targetFamily != null)
            {
                if (src.Family == targetFamily) skip = $"already {targetFamily}";
                else if (EquivalentsAt(targetFamily, src.Size).Count == 0) skip = $"no {targetFamily} thruster at {src.Size:F1} m";
                else dst = EquivalentsAt(targetFamily, src.Size)[0]; // deterministic ordinal-first pick
            }
            else
            {
                string other = OtherFamilyAtSize(src.Family, src.Size);
                if (other == null) skip = $"no other family offers {src.Size:F1} m";
                else dst = EquivalentsAt(other, src.Size)[0];
            }
            if (dst != null) pcuDelta += dst.Pcu - src.Pcu;
            plan.Add((g, e, src, dst, skip));
        }

        int replaceable = plan.Count(p => p.Dst != null);
        CoreEnv.Info($"blueprint '{bp.Name}': {candidates.Count} thruster block(s) found, {replaceable} replaceable"
            + (targetFamily != null ? $" (target family: {targetFamily})" : " (auto: equivalent size, other family)"));
        foreach (var (g, _, src, dst, skip) in plan)
        {
            string srcDesc = $"{src.Family} {src.Size:F1} m [{srcGuid(src)}] pcu {src.Pcu}";
            if (dst != null)
                CoreEnv.Info($"  grid '{g.Name}': {srcDesc} -> {dst.Family} {dst.Size:F1} m [{dstGuid(dst)}] pcu {dst.Pcu}");
            else
                CoreEnv.Info($"  grid '{g.Name}': {srcDesc} -> SKIP ({skip})");
        }
        CoreEnv.Info($"  PCU change: {(pcuDelta >= 0 ? "+" : "")}{pcuDelta}");

        if (dryRun) { CoreEnv.Info("[dry-run] no files written."); return 0; }
        if (replaceable == 0) { CoreEnv.Info("nothing to replace."); return 0; }

        int applied = 0, setFailed = 0;
        foreach (var (g, e, src, dst, skip) in plan)
        {
            if (dst == null) continue;
            if (SaveEngine.TrySetDefinitionGuid(e, dst.Guid)) applied++;
            else { setFailed++; CoreEnv.Info($"  ! could not set definition GUID on a {src.Family} {src.Size:F1} m thruster in grid '{g.Name}'"); }
        }
        if (applied == 0) { CoreEnv.Error("no thruster GUID could be written; nothing done."); return 2; }
        CoreEnv.Info($"  replaced {applied} thruster GUID(s)" + (setFailed > 0 ? $", {setFailed} failed" : ""));

        // ---- write + verify: structure unchanged, total PCU moves by the planned delta ----
        int gridCount = grids.Count;
        int pcuBefore = grids.Sum(x => x.Pcu);
        var blocksBefore = grids.ToDictionary(x => x.Index, x => x.Blocks);
        int expectedPcu = pcuBefore + pcuDelta;
        int rc = WriteBlueprintBundle(bundle, bp.GridFile, $"thruster replacement in blueprint '{bp.Name}'",
            reRead => VerifyThrusters(reRead, gridCount, blocksBefore, expectedPcu),
            "verification failed: re-read grid/PCU counts do not match expectations; original left untouched.");
        if (rc == 0)
            CoreEnv.Info($"DONE: {applied} thruster(s) replaced; blueprint PCU {pcuBefore} -> {expectedPcu}. NOTE: definition-GUID swap is verified structurally offline - confirm the converted blocks behave correctly in game.");
        return rc;
    }

    private static bool VerifyThrusters(EntityBundle reRead, int gridCount,
        Dictionary<int, int> blocksBefore, int expectedPcu)
    {
        var grids = SaveEngine.EnumerateGrids(reRead);
        if (grids.Count != gridCount) return false;
        foreach (var g in grids)
            if (!blocksBefore.TryGetValue(g.Index, out int before) || g.Blocks != before) return false;
        return grids.Sum(x => x.Pcu) == expectedPcu;
    }

    private static string srcGuid(ThrusterInfo t) => t.Guid.Length >= 8 ? t.Guid.Substring(0, 8) : t.Guid;
    private static string dstGuid(ThrusterInfo t) => t.Guid.Length >= 8 ? t.Guid.Substring(0, 8) : t.Guid;
    private static string ShortGuid(string guid) => guid != null && guid.Length >= 8 ? guid.Substring(0, 8) : guid ?? "?";

    // ------------------------------------------------------------------------
    // write path (mirrors SaveEngine.WriteAndReport for blueprint folders)
    // ------------------------------------------------------------------------

    /// <summary>
    /// Write a blueprint bundle back to grid.json.vrb with backup + round-trip
    /// verification: tmp write -> re-read -> Builders/extraVerify -> .backups copy
    /// -> move over the original. Returns 0 on success, 2 on any failure (original
    /// untouched unless the move itself failed).
    /// </summary>
    public static int WriteBlueprintBundle(EntityBundle bundle, string gridPath, string what,
        Func<EntityBundle, bool> extraVerify = null, string verifyFailMsg = null)
    {
        string tmp = gridPath + ".new";
        try
        {
            SaveEngine.WriteBundleFile(bundle, tmp);
            var reRead = SaveEngine.DeserializeBundleFile(tmp);
            if (reRead.Builders.Count == 0)
            {
                CoreEnv.Error("verification failed: re-read bundle is empty; original left untouched.");
                SaveEngine.TryDelete(tmp);
                return 2;
            }
            if (extraVerify != null && !extraVerify(reRead))
            {
                CoreEnv.Error(verifyFailMsg ?? "verification failed; original left untouched.");
                SaveEngine.TryDelete(tmp);
                return 2;
            }
            string backup = SaveEngine.BackupFile(gridPath);
            CoreEnv.Info($"backup: {backup}");
            File.Move(tmp, gridPath, overwrite: true);
            long len = new FileInfo(gridPath).Length;
            CoreEnv.Info($"wrote {gridPath} ({len} bytes)");
            CoreEnv.Info($"re-read verified: Builders={reRead.Builders.Count}");
            CoreEnv.Info($"DONE: {what}. Original backed up at {backup}");
            return 0;
        }
        catch (Exception ex)
        {
            CoreEnv.Error("WRITE FAILED: " + ex);
            SaveEngine.TryDelete(tmp);
            return 2;
        }
    }

    // ------------------------------------------------------------------------
    // block helpers (mirror TryComputeGridLocalBox's detection rules)
    // ------------------------------------------------------------------------

    /// <summary>Direct-child block detection: a Breakable/Powerable/CubeBlock
    /// component and NOT a CubeGrid component (subgrid entities are separate grids).</summary>
    private static bool IsBlockEntity(EntityObjectBuilder child)
    {
        bool isGrid = false, isBlock = false;
        foreach (var c in SaveEngine.ComponentsOf(child))
        {
            if (c == null) continue;
            string tn = c.GetType().Name;
            if (tn.EndsWith("CubeGridObjectBuilder")) isGrid = true;
            if (tn == "BreakableBlockObjectBuilder" || tn == "PowerableBlockObjectBuilder" || tn == "CubeBlockObjectBuilder") isBlock = true;
        }
        return isBlock && !isGrid;
    }

    private static object FindChildTransform(EntityObjectBuilder child)
    {
        foreach (var c in SaveEngine.ComponentsOf(child))
            if (c != null && c.GetType().Name.Contains("ChildTransformComponentObjectBuilder")) return c;
        return null;
    }

    private static double SizeOf(string guid) =>
        guid != null && PcUResearch.BlockSizes.ByCompositeGuid.TryGetValue(guid, out double s)
            ? s : PcUResearch.BlockSizes.DefaultSizeMeters;

    private static string NameOf(string guid)
    {
        if (guid == null) return null;
        return PcUResearch.PcUCosts.CompositeNames.TryGetValue(guid, out var n) ? n
             : PcUResearch.PcUCosts.BlockDefNames.TryGetValue(guid, out var n2) ? n2
             : null;
    }

    /// <summary>First readable cockpit block's CENTER (anchor corner + size/2).
    /// Reports how many cockpits exist; uses the first in child order.</summary>
    private static bool TryFindCockpitCenter(EntityObjectBuilder grid, out double x, out double y, out double z, out string desc)
    {
        x = y = z = 0; desc = null;
        int found = 0;
        bool got = false;
        foreach (var child in SaveEngine.DirectChildrenOf(grid))
        {
            if (child == null || !IsBlockEntity(child)) continue;
            string guid = SaveEngine.DefinitionGuidOf(child);
            string name = NameOf(guid);
            if (name == null || !name.Contains("Cockpit", StringComparison.OrdinalIgnoreCase)) continue;
            found++;
            if (got) continue;
            object ct = FindChildTransform(child);
            if (ct == null || !SaveEngine.TryReadBlockLocalPosition(ct, out double bx, out double by, out double bz)) continue;
            double s = SizeOf(guid);
            x = bx + s / 2; y = by + s / 2; z = bz + s / 2;
            desc = $"{name} [{ShortGuid(guid)}] center ({x:F2}, {y:F2}, {z:F2}), size {s:F1} m";
            got = true;
        }
        if (!got) return false;
        if (found > 1) CoreEnv.Info($"  note: {found} cockpit blocks found; using the first in child order.");
        return true;
    }

    /// <summary>Center of the blockIdx-th direct block child (0-based, DirectChildrenOf order).</summary>
    private static bool TryBlockCenterByIndex(EntityObjectBuilder grid, int blockIdx, out double x, out double y, out double z, out string desc)
    {
        x = y = z = 0; desc = null;
        int i = 0;
        foreach (var child in SaveEngine.DirectChildrenOf(grid))
        {
            if (child == null || !IsBlockEntity(child)) continue;
            if (i == blockIdx)
            {
                object ct = FindChildTransform(child);
                if (ct == null || !SaveEngine.TryReadBlockLocalPosition(ct, out x, out y, out z)) return false;
                string guid = SaveEngine.DefinitionGuidOf(child);
                double s = SizeOf(guid);
                x += s / 2; y += s / 2; z += s / 2;
                string name = NameOf(guid) ?? "?";
                desc = $"block #{blockIdx}: {name} [{ShortGuid(guid)}] center ({x:F2}, {y:F2}, {z:F2}), size {s:F1} m";
                return true;
            }
            i++;
        }
        return false;
    }
}