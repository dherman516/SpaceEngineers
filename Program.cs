#nullable disable
using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Keen.VRage.DCS.ObjectBuilders;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Library.Serialization;
using Keen.VRage.Library.Serialization.Binary;
using SE2SaveEditor.Core;
using static SE2SaveEditor.Core.SaveEngine;

// ============================================================================
// SE2SaveEditor â€” offline reader/writer for Space Engineers 2 save containers.
//
// Reads AND writes savegame.vrb WITHOUT launching the game. It uses the game's
// own serializer stack (loaded from the Game2 folder) plus the game's own
// EntityBundle.Remove/RemoveAt logic so removals stay structurally consistent.
//
// Safety model:
//   * Only savegame.vrb is ever modified.
//   * Before any write, the original savegame.vrb is copied to a timestamped
//     backup under <saveDir>\.backups\ and the backup path is printed.
//   * The edited bundle is first written to a temp file, re-read and verified,
//     and only then replaces the original.
//   * --dry-run prints exactly what would change and writes nothing.
//
// Exit codes: 0 = success, 1 = usage/selection error, 2 = load/write/verify
// failure, 3 = no grids matched the selection.
// ============================================================================

internal static class Program
{
    private static int Main(string[] args)
    {
        CoreEnv.Initialize();

        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            PrintHelp();
            return args.Length == 0 ? 1 : 0;
        }

        if (args.Length == 1 && (args[0] is "--version" or "-V" or "version"))
        {
            Console.WriteLine($"SE2SaveEditor {BuildInfo.Version}");
            return 0;
        }

        // ---- legacy diagnostic shape: <mode> <target> ----
        if (args[0] is "inspect" or "types" or "identify" or "read" or "write" or "investigate" or "ownership" or "audit" or "dumpchunk" or "chunkdiff")
        {
            if (args.Length < 2) { Console.Error.WriteLine("Missing target path."); return 1; }
            if (args[0] is not "dumpchunk" and not "chunkdiff") WarnDebugFlagOnce(args[1]);
            try
            {
                switch (args[0])
                {
                    case "inspect":
                        foreach (var file in Directory.GetFiles(args[1], "*.vrb")) Inspect(file);
                        break;
                    case "types":
                        foreach (var file in Directory.GetFiles(args[1], "*.vrb")) DumpTypeNames(file);
                        break;
                    case "identify":
                        Identify(args[1]);
                        break;
                    case "read":
                        ReadSave(args[1]);
                        break;
                    case "write":
                        WriteRoundTrip(args[1]);
                        break;
                    case "investigate":
                        Investigate(args[1]);
                        break;
                    case "ownership":
                        OwnershipDump(args[1]);
                        break;
                    case "dumpchunk":
                        if (args.Length < 3) { Console.Error.WriteLine("dumpchunk needs <file.vrb> <output.bin>."); return 1; }
                        DumpChunk(args[1], args[2]);
                        break;
                    case "chunkdiff":
                        if (args.Length < 3) { Console.Error.WriteLine("chunkdiff needs <fileA.vrb> <fileB.vrb>."); return 1; }
                        ChunkDiff(args[1], args[2]);
                        break;
                }
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine("FAILED: " + ex); return 2; }
        }

        // legacy "grids <dir>" shape
        if (args[0] == "grids")
        {
            if (args.Length < 2) { Console.Error.WriteLine("Missing save path."); return 1; }
            WarnDebugFlagOnce(args[1]);
            try { return CmdGrids(args[1], new Options()); }
            catch (Exception ex) { Console.Error.WriteLine("FAILED: " + ex); return 2; }
        }

        // ---- editing shape: <save> <command> [options] ----
        var opts = new Options();
        var positional = new List<string>();
        string err;
        if (!ParseArgs(args, opts, positional, out err)) { Console.Error.WriteLine(err); return 1; }

        if (positional.Count == 0) { PrintHelp(); return 1; }
        if (opts.GameDir != null) CoreEnv.GameDir = opts.GameDir;

        if (!TryResolveSave(positional[0], out string saveDir, out err))
        { Console.Error.WriteLine(err); return 1; }

        // --subsave: resolve the explicit edit target (slot number, 'master', file name or path).
        string target = null;
        if (!string.IsNullOrWhiteSpace(opts.SubsaveArg)
            && !TryResolveSubsaveTarget(saveDir, opts.SubsaveArg.Trim(), out target, out err))
        { Console.Error.WriteLine(err); return 1; }
        opts.MasterFile = target;

        if (positional.Count < 2)
        {
            Console.Error.WriteLine($"Resolved save '{saveDir}', but no command given. Commands: subsaves | grids | blocks | bbox | delete | move | power-off | detectors-off | clear-debug-flag | session | session-attrib | session-inspect | session-roundtrip");
            return 1;
        }

        // A folder without a current savegame.vrb needs an explicit --subsave target.
        if (positional[1] != "subsaves" && positional[1] != "session" && positional[1] != "session-roundtrip" && opts.MasterFile == null && !File.Exists(Path.Combine(saveDir, "savegame.vrb")))
        {
            Console.Error.WriteLine($"'{saveDir}' has no current savegame.vrb. Pick an autosave slot or backup: add --subsave <slot#|fileName|path>  (list targets: SE2SaveEditor.exe \"{positional[0]}\" subsaves).");
            return 1;
        }

        if (target != null) Console.WriteLine($"Edit target: {target}");

        // Debug-menu flag hint on every save load (skip for the command that clears it).
        if (positional[1] != "clear-debug-flag" && positional[1] != "clear-debug") WarnDebugFlagOnce(saveDir);

        try
        {
            switch (positional[1])
            {
                case "subsaves": return CmdSubsaves(saveDir);
                case "session": return SaveEngine.SessionProbe(saveDir);
                case "session-roundtrip": case "sessionroundtrip": return SaveEngine.CmdSessionRoundtrip(saveDir);
                case "session-attrib": case "sessionattrib": return SaveEngine.SessionAttribution(saveDir);
                case "session-inspect": case "sessioninspect":
                {
                    int ci = -1;
                    if (positional.Count > 2 && !int.TryParse(positional[2], out ci))
                    { Console.Error.WriteLine($"component index '{positional[2]}' is not a number"); return 1; }
                    return SaveEngine.SessionInspect(saveDir, ci);
                }
                case "grids": return CmdGrids(saveDir, opts);
                case "blocks": return CmdBlocks(saveDir, opts);
                case "bbox": return CmdBbox(saveDir, opts);
                case "delete": return CmdDelete(saveDir, opts);
                case "move": return CmdMove(saveDir, opts);
                case "power-off": case "poweroff": return CmdPowerOff(saveDir, opts);
                case "detectors-off": case "detectors_off": case "detectors": return CmdDetectorsOff(saveDir, opts);
                case "clear-debug-flag": case "clear-debug": return ClearDebugFlag(saveDir, opts.DryRun);
                case "findstring": return CmdFindString(saveDir, positional.Count > 2 ? positional[2] : null);
                case "clone": return CmdClone(saveDir, positional.Count > 2 ? positional[2] : null);
                default:
                    Console.Error.WriteLine($"Unknown command '{positional[1]}'. Commands: subsaves | grids | blocks | bbox | delete | move | power-off | detectors-off | clear-debug-flag | findstring | clone | session | session-attrib | session-inspect | session-roundtrip");
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAILED: " + ex);
            return 2;
        }
    }

    // ========================================================================
    // Argument parsing
    // ========================================================================

    private static bool ParseArgs(string[] args, Options o, List<string> positional, out string err)
    {
        err = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--")) { positional.Add(a); continue; }

            bool needsValue = a is "--name" or "--id" or "--beyond" or "--below-blocks"
                or "--below-pcu" or "--near-player" or "--to" or "--gamedir" or "--grid" or "--subsave" or "--debris-pcu";
            string val = null;
            if (needsValue)
            {
                if (i + 1 >= args.Length) { err = $"option {a} requires a value"; return false; }
                val = args[++i];
            }

            switch (a)
            {
                case "--name": o.Names.Add(val); break;
                case "--id": o.Ids.Add(val); break;
                case "--beyond":
                    if (!double.TryParse(val, out double km)) { err = $"--beyond expects a number (km), got '{val}'"; return false; }
                    o.BeyondKm = km; break;
                case "--below-blocks":
                    if (!int.TryParse(val, out int b)) { err = $"--below-blocks expects an integer, got '{val}'"; return false; }
                    o.BelowBlocks = b; break;
                case "--below-pcu":
                    if (!int.TryParse(val, out int bp)) { err = $"--below-pcu expects an integer, got '{val}'"; return false; }
                    o.BelowBlocks = bp; o.BelowPcuAlias = true; break;
                case "--near-player":
                    if (!double.TryParse(val, out double m)) { err = $"--near-player expects a number (meters), got '{val}'"; return false; }
                    o.NearPlayerM = m; break;
                case "--to":
                    if (!TryParseTriple(val, out WorldPos tp)) { err = $"--to expects 'x,y,z', got '{val}'"; return false; }
                    o.To = tp; break;
                case "--player": o.Player = true; break;
                case "--all": o.All = true; break;
                case "--dry-run": o.DryRun = true; break;
                case "--debris": o.Debris = true; break;
                case "--debris-pcu":
                    if (!int.TryParse(val, out int dp)) { err = $"--debris-pcu expects an integer, got '{val}'"; return false; }
                    if (!PcuTable.IsValidDebrisPcu(dp)) { err = $"--debris-pcu must be between 1 and {PcuTable.DebrisPcuCap - 1} (got {dp}); it must be strictly under {PcuTable.DebrisPcuCap}."; return false; }
                    o.DebrisPcu = dp; break;
                case "--gamedir": o.GameDir = val; break;
                case "--subsave": o.SubsaveArg = val; break;
                case "--grid": o.Grid = val; break;
                case "--fields": o.Fields = true; break;
                default:
                    err = $"unknown option '{a}'"; return false;
            }
        }
        return true;
    }

    private static bool TryParseTriple(string s, out WorldPos p)
    {
        p = default;
        var parts = s.Split(',');
        if (parts.Length != 3) return false;
        if (!double.TryParse(parts[0].Trim(), out double x)) return false;
        if (!double.TryParse(parts[1].Trim(), out double y)) return false;
        if (!double.TryParse(parts[2].Trim(), out double z)) return false;
        p = new WorldPos(x, y, z);
        return true;
    }



    private static void OwnershipDump(string dir)
    {
        var bundle = DeserializeBundle(dir);
        var grids = EnumerateGrids(bundle);

        Console.WriteLine("=== CompositeCharacterServer entity ===");
        bool foundChar = false;
        foreach (var eob in bundle.Builders)
        {
            if (eob == null || eob.DebugName == null || !eob.DebugName.Contains("CompositeCharacterServer")) continue;
            foundChar = true;
            Console.WriteLine($"DebugName: {eob.DebugName}");
            var p = PositionOf(ComponentsOf(eob));
            if (p.HasValue) Console.WriteLine($"Position: {p.Value.X:F1}, {p.Value.Y:F1}, {p.Value.Z:F1}");
            foreach (var c in ComponentsOf(eob))
            {
                if (c == null) continue;
                string t = c.GetType().Name;
                string extra = "";
                if (t == "OwnershipObjectBuilder")
                {
                    var f = c.GetType().GetField("Owner");
                    if (f != null)
                    {
                        var ov = f.GetValue(c);
                        extra = $"   -> Owner = {ov}  (runtime type {ov?.GetType().FullName})";
                    }
                    else extra = "   -> (no 'Owner' field found)";
                }
                Console.WriteLine($"  [{t}]{extra}");
            }
        }
        if (!foundChar) Console.WriteLine("  (none found)");

        Console.WriteLine();
        Console.WriteLine("=== Grid owner distribution ===");
        var groups = new Dictionary<string, List<GridInfo>>();
        foreach (var g in grids)
        {
            if (!groups.TryGetValue(g.Owner, out var list)) { list = new List<GridInfo>(); groups[g.Owner] = list; }
            list.Add(g);
        }
        foreach (var kv in groups.OrderByDescending(k => k.Value.Count))
        {
            var examples = kv.Value.Take(6).Select(g => g.Name);
            Console.WriteLine($"  owner {kv.Key,-14} count={kv.Value.Count,4}   e.g. {string.Join(" | ", examples)}");
        }
    }


    // ========================================================================
    // Commands
    // ========================================================================

    private static int CmdSubsaves(string saveDir)
    {
        List<SubsaveRow> rows;
        try { rows = ListSubsaves(saveDir); }
        catch (Exception ex) { Console.Error.WriteLine("FAILED listing sub-saves: " + ex); return 2; }

        if (rows.Count == 0)
        {
            Console.Error.WriteLine($"No save targets found under '{saveDir}'.");
            return 1;
        }

        Console.WriteLine($"Sub-save targets for '{Path.GetFileName(saveDir)}' (autosave slots and backups, newest first):");
        foreach (var r in rows)
            Console.WriteLine($"  {(r.IsCurrent ? "*" : " ")} {r.Label}");
        Console.WriteLine();
        Console.WriteLine("  (* = current master savegame.vrb)");
        Console.WriteLine("  Target one with:  SE2SaveEditor.exe <save> <command> --subsave <slot#|master|fileName|path>");
        Console.WriteLine("  A slot number = .autosaves\\<n>\\savegame.vrb; a bare file name resolves under .backups\\.");
        return 0;
    }

    /// <summary>Resolve --subsave to an edit target: 'master'/'current' => null (the save's
    /// savegame.vrb); a slot number => .autosaves&lt;n&gt;\savegame.vrb; otherwise a path (absolute,
    /// or relative to the save folder) or a file name under .backups\.</summary>
    private static bool TryResolveSubsaveTarget(string saveDir, string value, out string path, out string err)
    {
        path = null; err = null;

        if (value.Equals("master", StringComparison.OrdinalIgnoreCase) || value.Equals("current", StringComparison.OrdinalIgnoreCase))
            return true;

        if (int.TryParse(value, out int slot) && slot >= 0)
        {
            string p = Path.Combine(saveDir, ".autosaves", slot.ToString(), "savegame.vrb");
            if (File.Exists(p)) { path = Path.GetFullPath(p); return true; }
            err = $"No autosave slot '{slot}' with a savegame.vrb under '{Path.Combine(saveDir, ".autosaves")}'.";
            return false;
        }

        foreach (string c in new[]
        {
            Path.IsPathRooted(value) ? value : Path.Combine(saveDir, value),
            Path.Combine(saveDir, ".backups", value),
        })
        {
            if (File.Exists(c) && c.EndsWith(".vrb", StringComparison.OrdinalIgnoreCase))
            { path = Path.GetFullPath(c); return true; }
        }

        string available;
        try { available = string.Join("\n", ListSubsaves(saveDir).Select(r => "    " + r.Label)); }
        catch { available = "    (could not list targets)"; }
        err = $"Could not resolve --subsave '{value}'. Use 'master', an autosave slot number, or a file name/path.\nAvailable targets:\n{available}";
        return false;
    }

    private static int CmdGrids(string saveDir, Options o)
    {
        var bundle = DeserializeBundle(saveDir, o.MasterFile);
        var grids = EnumerateGrids(bundle);
        var player = FindPlayerPosition(bundle);
        var playerOwner = ResolvePlayerIdentity(bundle, out string how);
        PrintGridTable(grids, player, playerOwner, how);
        return 0;
    }

    private static void PrintGridTable(List<GridInfo> grids, WorldPos? player, string playerOwner, string how)
    {
        Console.WriteLine(player.HasValue
            ? $"player position: {player.Value.X:F1}, {player.Value.Y:F1}, {player.Value.Z:F1}  (CompositeCharacterServer)"
            : "player position: NOT FOUND (no CompositeCharacterServer entity)");
        Console.WriteLine(playerOwner != null
            ? $"player identity: {playerOwner}  (from {how})"
            : "player identity: NOT FOUND (mutating operations will be refused)");
        Console.WriteLine($"grids: {grids.Count}");
        Console.WriteLine();
        Console.WriteLine($"{"ID",-6} {"NAME",-42} {"OWNER",-12} {"PLAYER",-7} {"POSITION (m)",-30} {"BLOCKS",-8} {"PCU",-8} {"POWER",-7} {"ORE-DET",-7} {"DRILLS",-7} {"DAMGD",-7} {"DIST(m)",-8}");
        Console.WriteLine($"* ID = entity index (what 'blocks --grid' and '--id' accept). BLOCKS = block count. PCU = real per-grid PCU ({PcuTable.Route}). DRILLS = drill composites among child blocks. DAMGD = blocks not at a perfect state (damaged/destroyed fractures; subgrid content included). DIST = meters from player.");
        foreach (var g in grids)
        {
            string isPlayer = IsPlayerOwner(g.Owner, playerOwner) ? "yes" : "no";
            string dist = g.Position.HasValue && player.HasValue ? g.Position.Value.DistanceTo(player.Value).ToString("F0") : "-";
            Console.WriteLine($"{g.Index,-6} {Trunc(g.Name, 40),-42} {Trunc(g.Owner, 10),-12} {isPlayer,-7} {FmtPos(g.Position),-30} " +
                $"{g.Blocks,-8} {g.Pcu,-8} {(g.Powered.HasValue ? (g.Powered.Value ? "on" : "off") : "?"),-7} {(g.HasOreDetector ? "yes" : "no"),-7} {g.Drills,-7} {g.DamagedBlocks,-7} {dist,-8}");
        }
    }


    private static int CmdBlocks(string saveDir, Options o)
    {
        if (string.IsNullOrWhiteSpace(o.Grid))
        {
            Console.Error.WriteLine("'blocks' needs --grid <index|name> (indices/names come from 'grids').");
            return 1;
        }
        var view = ListGridBlocks(saveDir, o.Grid, o.MasterFile);
        if (!view.Ok) { Console.Error.WriteLine("FAILED: " + view.Error); return 1; }
        Console.WriteLine($"grid: {view.GridName}   owner: {view.Owner}{(view.IsPlayer ? " (player)" : "")}");
        Console.WriteLine($"blocks: {view.Blocks}   subgrids: {view.Subgrids}   PCU: {view.Pcu}   power: {(view.Powered.HasValue ? (view.Powered.Value ? "on" : "off") : "?")}   damaged: {view.DamagedBlocks}");
        Console.WriteLine();
        Console.WriteLine($"{"BLOCK TYPE",-40} {"QTY",6} {"PCU-U",7} {"PCU",8} {"ON",6} {"OFF",6} {"UNK",6}");
        foreach (var r in view.Rows)
            Console.WriteLine($"{Trunc(r.BlockType, 38),-40} {r.Qty,6} {r.PcuPerUnit,7} {r.TotalPcu,8} {r.PoweredOn,6} {r.PoweredOff,6} {r.PoweredUnknown,6}");
        if (o.Fields)
        {
            Console.WriteLine();
            Console.WriteLine("--- component field inventory (first block entities) ---");
            foreach (var line in GridBlockFieldInventory(saveDir, o.Grid, masterFile: o.MasterFile)) Console.WriteLine(line);
        }
        return 0;
    }

    // ========================================================================
    // Research probe (issue #17): bounding box / transform anchor semantics.
    //
    // Prints the grid's absolute Position (WorldTransformComponentObjectBuilder)
    // and every block/subgrid entity's grid-relative transform
    // (ChildTransformComponentObjectBuilder -> TransformWithEulerHint chain),
    // then computes the local bounding box of the relative positions.
    // Field reads ONLY - never invokes property getters (reflection invoke on
    // unknown getters can hard-crash the CLR).
    // ========================================================================

    private const BindingFlags ProbeFieldFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private static int CmdBbox(string saveDir, Options o)
    {
        if (string.IsNullOrWhiteSpace(o.Grid))
        {
            Console.Error.WriteLine("'bbox' needs --grid <index|name> (indices/names come from 'grids').");
            return 1;
        }

        var bundle = DeserializeBundle(saveDir, o.MasterFile);
        var grids = EnumerateGrids(bundle);
        var g = ResolveGridLocal(grids, o.Grid);
        if (g == null)
        {
            Console.Error.WriteLine($"no grid matched '{o.Grid}' (use a grid index or exact name; see 'grids')");
            return 3;
        }

        Console.WriteLine($"grid: {g.Name}   index: {g.Index}   blocks: {g.Blocks}   PCU: {g.Pcu}");
        Console.WriteLine($"absolute Position (WorldTransform): {FmtPos(g.Position)}");

        // --- one-time layout diagnostics: what fields actually carry the transforms ---
        foreach (var c in ComponentsOf(g.Eob))
        {
            if (c == null) continue;
            string tn = c.GetType().Name;
            if (tn.Contains("WorldTransformComponentObjectBuilder"))
            {
                Console.WriteLine();
                Console.WriteLine($"--- {tn} field layout (vector-like fields show values) ---");
                DumpLayout(c, 0, values: true, cap: 4);
            }
            else if (tn.EndsWith("CubeGridObjectBuilder"))
            {
                Console.WriteLine();
                Console.WriteLine($"--- {tn} field layout (names/types only) ---");
                DumpLayout(c, 0, values: false, cap: 1);
            }
        }

        // --- walk the hierarchy with depth tracking (blocks inside a subgrid are
        //     relative to the SUBGRID, so depth matters) ---
        var seen = new HashSet<EntityObjectBuilder>();
        var stack = new Stack<(EntityObjectBuilder Eob, int Depth)>();
        stack.Push((g.Eob, 0));

        var rows = new List<BboxRow>();
        int blocksSeen = 0, subgridsSeen = 0, otherWithTransform = 0, relMissing = 0;

        while (stack.Count > 0)
        {
            var (cur, depth) = stack.Pop();
            if (cur == null || !seen.Add(cur) || depth > 64) continue;

            if (depth > 0)
            {
                bool isGrid = false, isBlock = false;
                object childTransform = null;
                foreach (var c in ComponentsOf(cur))
                {
                    if (c == null) continue;
                    string tn = c.GetType().Name;
                    if (tn.EndsWith("CubeGridObjectBuilder")) isGrid = true;
                    if (tn == "BreakableBlockObjectBuilder" || tn == "PowerableBlockObjectBuilder" || tn == "CubeBlockObjectBuilder") isBlock = true;
                    if (tn.Contains("ChildTransformComponentObjectBuilder")) childTransform = c;
                }

                if (isGrid) subgridsSeen++;
                else if (isBlock) blocksSeen++;

                if (childTransform != null && (isGrid || isBlock))
                {
                    if (TryReadRelativeTransform(childTransform, out double x, out double y, out double z, out string rot))
                        rows.Add(new BboxRow { Depth = depth, Kind = isGrid ? "subgrid" : "block", Name = ProbeBlockName(cur), X = x, Y = y, Z = z, Rot = rot });
                    else relMissing++;
                }
                else if (childTransform != null) otherWithTransform++;
            }

            foreach (var c in ComponentsOf(cur))
            {
                if (c == null || c.GetType().Name != "HierarchyComponentObjectBuilder") continue;
                var children = c.GetType().GetField("Children")?.GetValue(c);
                foreach (var child in EnumerateChildren(children))
                    stack.Push((child, depth + 1));
            }
        }

        Console.WriteLine();
        Console.WriteLine($"entities with ChildTransform: blocks={blocksSeen} subgrids={subgridsSeen}  (non-block attachments/inventory skipped: {otherWithTransform}, rel transform unreadable: {relMissing})");
        Console.WriteLine();
        Console.WriteLine($"{"DEPTH",-6} {"KIND",-8} {"NAME",-40} {"REL X",-14} {"REL Y",-14} {"REL Z",-14} {"ROT"}");
        foreach (var r in rows.OrderBy(r => r.Depth).ThenBy(r => r.Kind).ThenBy(r => r.X).ThenBy(r => r.Y).ThenBy(r => r.Z))
            Console.WriteLine($"{r.Depth,-6} {r.Kind,-8} {Trunc(r.Name, 38),-40} {r.X,-14:F3} {r.Y,-14:F3} {r.Z,-14:F3} {r.Rot}");

        if (rows.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("no block/subgrid entities carried a readable ChildTransform.");
            return 0;
        }

        double minX = rows.Min(r => r.X), maxX = rows.Max(r => r.X);
        double minY = rows.Min(r => r.Y), maxY = rows.Max(r => r.Y);
        double minZ = rows.Min(r => r.Z), maxZ = rows.Max(r => r.Z);
        int atZero = rows.Count(r => r.X == 0 && r.Y == 0 && r.Z == 0);

        Console.WriteLine();
        Console.WriteLine("--- local bounding box of RELATIVE positions (grid space) ---");
        Console.WriteLine($"min: ({minX:F3}, {minY:F3}, {minZ:F3})");
        Console.WriteLine($"max: ({maxX:F3}, {maxY:F3}, {maxZ:F3})");
        Console.WriteLine($"extent: ({maxX - minX:F3}, {maxY - minY:F3}, {maxZ - minZ:F3})");
        Console.WriteLine($"center: ({(minX + maxX) / 2:F3}, {(minY + maxY) / 2:F3}, {(minZ + maxZ) / 2:F3})");
        Console.WriteLine($"entities at exactly (0,0,0): {atZero} of {rows.Count}");
        Console.WriteLine();
        Console.WriteLine("note: block entities are pieces, not necessarily single cubes; extent is measured between piece anchors. Blocks inside a subgrid are relative to the SUBGRID (see DEPTH column), so the bbox above mixes spaces when subgrids exist.");
        return 0;
    }

    private sealed class BboxRow
    {
        public int Depth;
        public string Kind;
        public string Name;
        public double X, Y, Z;
        public string Rot;
    }

    // Inline copy of the private ResolveGrid lookup (index match, then exact
    // case-insensitive name, then case-insensitive substring).
    private static GridInfo ResolveGridLocal(List<GridInfo> grids, string nameOrIndex)
    {
        if (int.TryParse(nameOrIndex, out int idx))
            return grids.FirstOrDefault(x => x.Index == idx);
        return grids.FirstOrDefault(x => string.Equals(x.Name, nameOrIndex, StringComparison.OrdinalIgnoreCase))
            ?? grids.FirstOrDefault(x => x.Name != null && x.Name.Contains(nameOrIndex, StringComparison.OrdinalIgnoreCase));
    }

    private static string ProbeBlockName(EntityObjectBuilder child)
    {
        string guid = DefinitionGuidOf(child);
        if (guid != null && PcUResearch.PcUCosts.TryGetName(guid, out string n) && !string.IsNullOrWhiteSpace(n)) return n;
        if (guid != null) return "(unknown) " + guid.Substring(0, Math.Min(8, guid.Length));
        return "(no definition)";
    }

    /// <summary>Reads ChildTransformComponentObjectBuilder.TransformWithEulerHint (field only),
    /// walks the transform chain for a Position-like vector, and reads any Orientation/Rotation
    /// quaternion. Returns false when nothing readable is found.</summary>
    private static bool TryReadRelativeTransform(object childTransformComp, out double x, out double y, out double z, out string rot)
    {
        x = y = z = 0; rot = "";
        if (childTransformComp == null) return false;

        object hint = null;
        var f = childTransformComp.GetType().GetField("TransformWithEulerHint", ProbeFieldFlags);
        if (f != null) { try { hint = f.GetValue(childTransformComp); } catch { hint = null; } }
        if (hint == null) return false;

        if (!TryFindPosition(hint, 0, out x, out y, out z)) return false;
        rot = FindRotationInfo(hint, 0);
        return true;
    }

    /// <summary>Depth-capped field walk: the first field named "Position" whose value has numeric
    /// X/Y/Z fields wins; otherwise recurse into Transform/Euler/Rotation/Orientation fields.</summary>
    private static bool TryFindPosition(object instance, int depth, out double x, out double y, out double z)
    {
        x = y = z = 0;
        if (instance == null || depth > 4) return false;
        FieldInfo[] fields;
        try { fields = instance.GetType().GetFields(ProbeFieldFlags); }
        catch { return false; }

        foreach (var f in fields)
        {
            if (f.Name != "Position") continue;
            object v;
            try { v = f.GetValue(instance); } catch { continue; }
            if (TryReadXYZ(v, out x, out y, out z)) return true;
        }
        foreach (var f in fields)
        {
            string ft = f.FieldType.Name;
            if (!ft.Contains("Transform") && !ft.Contains("Euler") && !ft.Contains("Rotation") && !ft.Contains("Orientation")) continue;
            object v;
            try { v = f.GetValue(instance); } catch { continue; }
            if (TryFindPosition(v, depth + 1, out x, out y, out z)) return true;
        }
        return false;
    }

    private static bool TryReadXYZ(object v, out double x, out double y, out double z)
    {
        x = y = z = 0;
        if (v == null) return false;
        var t = v.GetType();
        var xf = t.GetField("X", ProbeFieldFlags);
        var yf = t.GetField("Y", ProbeFieldFlags);
        var zf = t.GetField("Z", ProbeFieldFlags);
        if (xf == null || yf == null || zf == null) return false;
        try
        {
            x = Convert.ToDouble(xf.GetValue(v));
            y = Convert.ToDouble(yf.GetValue(v));
            z = Convert.ToDouble(zf.GetValue(v));
            return true;
        }
        catch { return false; }
    }

    /// <summary>Best-effort rotation readout: first Orientation/Rotation field with X/Y/Z/W.</summary>
    private static string FindRotationInfo(object instance, int depth)
    {
        if (instance == null || depth > 4) return "";
        FieldInfo[] fields;
        try { fields = instance.GetType().GetFields(ProbeFieldFlags); }
        catch { return ""; }

        foreach (var f in fields)
        {
            if (!f.Name.Contains("Orientation") && !f.Name.Contains("Rotation")) continue;
            object v;
            try { v = f.GetValue(instance); } catch { continue; }
            if (v == null) continue;
            var t = v.GetType();
            var xf = t.GetField("X", ProbeFieldFlags); var yf = t.GetField("Y", ProbeFieldFlags);
            var zf = t.GetField("Z", ProbeFieldFlags); var wf = t.GetField("W", ProbeFieldFlags);
            if (xf != null && yf != null && zf != null && wf != null)
            {
                try
                {
                    return $"{f.Name}({Convert.ToDouble(xf.GetValue(v)):F3}, {Convert.ToDouble(yf.GetValue(v)):F3}, {Convert.ToDouble(zf.GetValue(v)):F3}, {Convert.ToDouble(wf.GetValue(v)):F3})";
                }
                catch { }
            }
            string inner = FindRotationInfo(v, depth + 1);
            if (inner.Length > 0) return inner;
        }
        return "";
    }

    /// <summary>Print a type's fields as "name: TypeName" (plus values for vector-like fields
    /// when values=true). Field reads only; recurses up to `cap` levels.</summary>
    private static void DumpLayout(object instance, int depth, bool values, int cap)
    {
        if (instance == null || depth > cap) return;
        var t = instance.GetType();
        Console.WriteLine($"  [{t.Name}]");
        FieldInfo[] fields;
        try { fields = t.GetFields(ProbeFieldFlags); }
        catch { return; }
        foreach (var f in fields)
        {
            if (f.Name.StartsWith("<")) continue;
            object v = null;
            string extra = "";
            if (values)
            {
                try { v = f.GetValue(instance); } catch { v = null; }
                if (v != null)
                {
                    var vt = v.GetType();
                    if (vt.IsPrimitive || v is string || v is decimal) extra = " = " + v;
                    else if (TryReadXYZ(v, out double x, out double y, out double z)) extra = $" = ({x:F3}, {y:F3}, {z:F3})";
                }
            }
            Console.WriteLine($"    {f.Name}: {f.FieldType.Name}{extra}");
            if (values && v != null && !v.GetType().IsPrimitive && !(v is string) && depth < cap)
                DumpLayout(v, depth + 1, values, cap);
        }
    }

    private static void ReadSave(string dir)
    {
        PushGameMetadataContext();
        using var fs = File.OpenRead(Path.Combine(dir, "savegame.vrb"));
        using var ctx = MakeReadContext(fs);
        using var reader = new BinaryArchiveReader(ctx);
        Console.WriteLine("chunks: " + string.Join(", ", reader.GetChunks()));
        object value = reader.ReadMainChunk<object>();
        Console.WriteLine("deserialized: " + (value?.GetType().FullName ?? "<null>"));
        DumpGraph(value, 0);
    }

    private static void Identify(string vrb)
    {
        PushGameMetadataContext();
        using var fs = File.OpenRead(vrb);
        using var ctx = new SerializationContext(fs, "identify");
        Type root = BinaryHelper.TryIdentifyMainChunkType(ctx);
        Console.WriteLine("main chunk root type: " + (root?.FullName ?? "<null>") + "  in " + root?.Assembly.GetName().Name);
        foreach (var b in ctx.Bundles ?? new SortedSet<Keen.VRage.Library.Reflection.BundleInfo>())
            Console.WriteLine("bundle: " + b);
    }

    private static void Investigate(string dir)
    {
        PushGameMetadataContext();
        using var fs = File.OpenRead(Path.Combine(dir, "savegame.vrb"));
        using var ctx = MakeReadContext(fs);
        using var reader = new BinaryArchiveReader(ctx);
        var bundle = reader.ReadMainChunk<EntityBundle>();
        Console.WriteLine($"Builders={bundle.Builders.Count} Entities={(bundle.Entities == null ? -1 : bundle.Entities.Count)} Roots={bundle.Roots}");

        var flat = new HashSet<EntityObjectBuilder>(ReferenceEqualityComparer.Instance);
        foreach (var e in bundle.Builders) if (e != null) flat.Add(e);

        var childRefs = new HashSet<EntityObjectBuilder>(ReferenceEqualityComparer.Instance);
        int childTotal = 0, attachedCount = 0, attachedNonNullParent = 0;
        int gridIdx = -1;
        EntityObjectBuilder firstGrid = null;
        for (int i = 0; i < bundle.Builders.Count; i++)
        {
            var e = bundle.Builders[i];
            if (e == null) continue;
            foreach (var c in ComponentsOf(e))
            {
                if (c == null) continue;
                string tn = c.GetType().Name;
                if (tn == "HierarchyComponentObjectBuilder")
                {
                    var ch = c.GetType().GetField("Children")?.GetValue(c);
                    childTotal += CollectChildRefs(ch, childRefs);
                }
                else if (tn == "AttachedToGridObjectBuilder")
                {
                    attachedCount++;
                    if (c.GetType().GetField("ParentGrid")?.GetValue(c) != null) attachedNonNullParent++;
                }
            }
            if (gridIdx < 0 && ComponentsOf(e).Any(c => c != null && c.GetType().Name.EndsWith("CubeGridObjectBuilder")))
            { gridIdx = i; firstGrid = e; }
        }

        int alsoFlat = 0;
        foreach (var c in childRefs) if (flat.Contains(c)) alsoFlat++;
        Console.WriteLine($"hierarchy child entries={childTotal} distinct={childRefs.Count} alsoInFlatList={alsoFlat} notInFlatList={childRefs.Count - alsoFlat}");
        Console.WriteLine($"first grid at Builders[{gridIdx}]  isRoot={(gridIdx >= 0 && gridIdx < bundle.Roots)}  inSomeChildren={firstGrid != null && childRefs.Contains(firstGrid)}");
        Console.WriteLine($"AttachedToGrid components={attachedCount} withNonNullParentGrid={attachedNonNullParent}");

        if (firstGrid != null)
        {
            foreach (var c in ComponentsOf(firstGrid))
            {
                if (c?.GetType().Name != "HierarchyComponentObjectBuilder") continue;
                var ch = c.GetType().GetField("Children")?.GetValue(c);
                var sample = new HashSet<EntityObjectBuilder>(ReferenceEqualityComparer.Instance);
                CollectChildRefs(ch, sample);
                int inFlat = sample.Count(x => flat.Contains(x));
                Console.WriteLine($"first grid direct children={sample.Count} ofWhichInFlatList={inFlat}");
            }
        }
    }

    private static int CollectChildRefs(object children, HashSet<EntityObjectBuilder> set)
    {
        if (children == null) return 0;
        int n = 0;
        foreach (var child in EnumerateChildren(children)) { n++; set.Add(child); }
        return n;
    }

    // ========================================================================
    // Write round-trip demo (diagnostic)
    // ========================================================================

    private static void WriteRoundTrip(string dir)
    {
        var bundle = DeserializeBundle(dir);
        EntityObjectBuilder target = null;
        object gridOb = null;
        foreach (var eob in bundle.Builders)
        {
            var g = ComponentsOf(eob).FirstOrDefault(c => c != null && c.GetType().Name.EndsWith("CubeGridObjectBuilder"));
            if (g != null) { target = eob; gridOb = g; break; }
        }
        if (target == null || gridOb == null) { Console.WriteLine("no grid found"); return; }
        var f = gridOb.GetType().GetField("IsTurnedOn");
        bool before = (bool)f.GetValue(gridOb);
        f.SetValue(gridOb, !before);
        Console.WriteLine($"EDIT: flipped IsTurnedOn on grid '{target.DebugName}': {before} -> {!before}");

        string outPath = Path.Combine(dir, "savegame_edited.vrb");
        WriteBundleFile(bundle, outPath);
        Console.WriteLine($"WROTE {outPath} ({new FileInfo(outPath).Length} bytes)");

        string origIds = DescribeEntityIds(Path.Combine(dir, "savegame.vrb"));
        string editedIds = DescribeEntityIds(outPath);
        Console.WriteLine($"IDS original: {origIds}");
        Console.WriteLine($"IDS edited:   {editedIds}");
        Console.WriteLine($"IDS preserved: {(origIds == editedIds ? "YES (exact id set match)" : "NO")}" );

        var bundle2 = DeserializeBundleFile(outPath);
        foreach (var eob in bundle2.Builders)
        {
            var g = ComponentsOf(eob).FirstOrDefault(c => c != null && c.GetType().Name.EndsWith("CubeGridObjectBuilder"));
            if (g != null)
            {
                bool after = (bool)g.GetType().GetField("IsTurnedOn").GetValue(g);
                Console.WriteLine($"VERIFY: re-read grid '{eob.DebugName}' IsTurnedOn={after} (expected {!before}) => {(after == !before ? "ROUND-TRIP OK" : "MISMATCH")}");
                break;
            }
        }
    }

    // ========================================================================
    // Pure format inspection (no game DLLs)
    // ========================================================================

    private static void DumpTypeNames(string path)
    {
        var bytes = File.ReadAllBytes(path);
        ReadEntry(bytes, 16, "BundleTable");
        Entry tt = ReadEntry(bytes, 52, "TypeTable");
        if (tt.Compression != 2 || tt.RawSize <= 0) { Console.WriteLine($"{path}: type table not brotli"); return; }
        byte[] raw = Brotli(bytes, (int)tt.Offset, (int)tt.RawSize);
        Console.WriteLine($"===== {Path.GetFileName(path)} type table {raw.Length} bytes");
        ParseTypeModel(raw);
    }

    private static void ParseTypeModel(byte[] data)
    {
        int pos = 0;
        int ReadInt32() { int v = BitConverter.ToInt32(data, pos); pos += 4; return v; }
        byte ReadByte() => data[pos++];
        string ReadString()
        {
            int len = ReadInt32();
            string s = Encoding.Unicode.GetString(data, pos, len);
            pos += len;
            return s;
        }

        int nameCount = ReadInt32();
        int typeCount = ReadInt32();
        Console.WriteLine($"nameCount={nameCount} typeCount={typeCount}");
        var names = new string[nameCount];
        for (int i = 0; i < nameCount; i++)
        {
            byte kind = ReadByte();
            switch (kind)
            {
                case 78:
                    pos += 2;
                    names[i] = ReadString();
                    break;
                case 65:
                    pos += 5;
                    names[i] = "<array>";
                    break;
                case 71:
                    pos += 4;
                    int argc = ReadByte();
                    pos += 4 * argc;
                    names[i] = "<generic>";
                    break;
                default:
                    Console.WriteLine($"bad name entry kind {kind} at {pos}");
                    return;
            }
        }
        for (int i = 0; i < nameCount; i++)
            if (names[i] != null && names[i] != "<array>" && names[i] != "<generic>")
                Console.WriteLine($"  [{i}] {names[i]}");
        Console.WriteLine("(array/generic entries omitted)");
    }

    private static void Inspect(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Console.WriteLine($"===== {Path.GetFileName(path)}  size={bytes.Length}");
        string magic = Encoding.ASCII.GetString(bytes, 0, 4);
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        ulong csum = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(8, 8));
        Console.WriteLine($"magic={magic} version={version} headerChecksum=0x{csum:x16}");

        ReadEntry(bytes, 16, "BundleTable");
        ReadEntry(bytes, 52, "TypeTable");
        ReadEntry(bytes, 88, "ChunkTable");
        int bundleCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(124, 4));
        int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(128, 4));
        Console.WriteLine($"BundleCount={bundleCount} ChunkCount={chunkCount}");
        ReadEntry(bytes, 132, "MainChunk");
        int rootType = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(168, 4));
        bool delta = bytes[132 + 33] != 0;
        Console.WriteLine($"MainChunk RootType(NameIndex)={rootType} DeltaEncoded={delta}");

        Entry bt = ReadEntry(bytes, 16, "BundleTable");
        if (bt.RawSize > 0 && bt.Compression == 2)
        {
            byte[] raw = Brotli(bytes, (int)bt.Offset, (int)bt.RawSize);
            Console.WriteLine("-- BundleTable: " + Utf16Strings(raw));
        }
        Console.WriteLine();
    }

    private static Entry ReadEntry(byte[] b, int off, string label)
    {
        long ofs = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(off, 8));
        ulong csum = BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(off + 8, 8));
        long raw = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(off + 16, 8));
        long uncomp = BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(off + 24, 8));
        byte cmp = b[off + 32];
        Console.WriteLine($"{label,-12} offset={ofs,-10} onDisk={raw,-10} raw={uncomp,-10} comp={cmp}");
        return new Entry(ofs, csum, raw, uncomp, cmp);
    }

    private static byte[] Brotli(byte[] src, int offset, int size)
    {
        using var input = new MemoryStream(src, offset, size);
        using var output = new MemoryStream();
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        brotli.CopyTo(output);
        return output.ToArray();
    }

    private static string Utf16Strings(byte[] data)
    {
        var sb = new StringBuilder();
        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            char c = (char)(data[i] | (data[i + 1] << 8));
            sb.Append(c >= 0x20 && c < 0x7f ? c : '.');
        }
        return sb.ToString();
    }

    private static int DumpGraph(object o, int depth, int maxDepth = 3)
    {
        if (o == null || depth > maxDepth) return 0;
        var t = o.GetType();
        Console.WriteLine(new string(' ', depth * 2) + t.FullName);
        int count = 0;
        foreach (var prop in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.GetIndexParameters().Length > 0) continue;
            try
            {
                object v = prop.GetValue(o);
                if (v == null) continue;
                if (v is System.Collections.IEnumerable enumerable && !(v is string))
                {
                    int n = 0;
                    foreach (var item in enumerable) n++;
                    Console.WriteLine(new string(' ', depth * 2 + 2) + prop.Name + $" [{n} items]");
                    count += n;
                }
                else if (depth < maxDepth) DumpGraph(v, depth + 1, maxDepth);
            }
            catch { }
        }
        return count;
    }


    // ========================================================================
    // Main-chunk hex comparison helpers (read-only)
    // ========================================================================

    /// <summary>Dump a save's main chunk (Brotli-decompressed) to a file.</summary>
    private static void DumpChunk(string path, string outPath)
    {
        byte[] raw = MainChunkBytes(path);
        File.WriteAllBytes(outPath, raw);
        Console.WriteLine($"wrote {raw.Length} decompressed bytes -> {outPath}");
    }

    private static byte[] MainChunkBytes(string path)
    {
        var bytes = File.ReadAllBytes(path);
        string magic = Encoding.ASCII.GetString(bytes, 0, 4);
        Console.WriteLine($"{Path.GetFileName(path)}: magic='{magic}' size={bytes.Length}");
        var main = ReadEntry(bytes, 132, "MainChunk");
        if (main.Compression == 2) return Brotli(bytes, (int)main.Offset, (int)main.RawSize);
        if (main.Compression == 0)
        {
            var raw = new byte[main.RawSize];
            Array.Copy(bytes, main.Offset, raw, 0, (int)main.RawSize);
            return raw;
        }
        throw new InvalidDataException($"main chunk compression={main.Compression} (expected 2=Brotli or 0=none)");
    }

    /// <summary>
    /// Hex-level comparison of two saves' decompressed main chunks: common prefix/suffix,
    /// then a bounded walk reporting difference runs with hex+ASCII context. Read-only.
    /// </summary>
    private static void ChunkDiff(string pathA, string pathB)
    {
        byte[] a = MainChunkBytes(pathA);
        byte[] b = MainChunkBytes(pathB);
        Console.WriteLine($"A: {pathA}");
        Console.WriteLine($"B: {pathB}");
        Console.WriteLine($"A raw size: {a.Length}   B raw size: {b.Length}   delta: {a.Length - b.Length}");

        int n = Math.Min(a.Length, b.Length);
        long p = 0;
        while (p < n && a[p] == b[p]) p++;
        long s = 0;
        while (s < n - p && a[a.Length - 1 - s] == b[b.Length - 1 - s]) s++;
        Console.WriteLine($"common prefix: {p} bytes | common suffix: {s} bytes");
        long aMidStart = p, aMidEnd = a.Length - s;
        long bMidStart = p, bMidEnd = b.Length - s;
        Console.WriteLine($"A middle: [{aMidStart}..{aMidEnd}) = {aMidEnd - aMidStart} bytes");
        Console.WriteLine($"B middle: [{bMidStart}..{bMidEnd}) = {bMidEnd - bMidStart} bytes");

        long overlap = Math.Min(aMidEnd - aMidStart, bMidEnd - bMidStart);
        if (overlap <= 0)
        {
            Console.WriteLine("no overlapping middle region; showing heads of both:");
            ShowHex(a, 0, 128, "A head");
            ShowHex(b, 0, 128, "B head");
            return;
        }

        long diffs = 0, runs = 0;
        long runStart = -1, runEnd = -1, gap = 0;
        const long maxRuns = 12;
        for (long i = 0; i < overlap; i++)
        {
            bool eq = a[aMidStart + i] == b[bMidStart + i];
            if (!eq)
            {
                diffs++;
                if (runStart < 0) runStart = i;
                runEnd = i;
                gap = 0;
            }
            else if (runStart >= 0)
            {
                gap++;
                if (gap > 32)
                {
                    if (runs < maxRuns) PrintRun(a, b, aMidStart, bMidStart, runStart, runEnd);
                    runs++;
                    runStart = -1;
                }
            }
        }
        if (runStart >= 0)
        {
            if (runs < maxRuns) PrintRun(a, b, aMidStart, bMidStart, runStart, runEnd);
            runs++;
        }
        Console.WriteLine($"aligned-diff bytes within {overlap}-byte overlap: {diffs}; difference runs: {runs}{(runs > maxRuns ? $" (showing first {maxRuns})" : "")}");
        if (aMidEnd - aMidStart > overlap) Console.WriteLine($"A middle has {aMidEnd - aMidStart - overlap} extra trailing bytes");
        if (bMidEnd - bMidStart > overlap) Console.WriteLine($"B middle has {bMidEnd - bMidStart - overlap} extra trailing bytes");
    }

    private static void PrintRun(byte[] a, byte[] b, long aBase, long bBase, long runStart, long runEnd)
    {
        long aOff = aBase + runStart, bOff = bBase + runStart;
        Console.WriteLine($"run @ A[0x{aOff:X}] ({runEnd - runStart + 1} bytes) / B[0x{bOff:X}]:");
        ShowHex(a, Math.Max(0, aOff - 16), 64, "  A");
        ShowHex(b, Math.Max(0, bOff - 16), 64, "  B");
    }

    private static void ShowHex(byte[] data, long offset, int count, string label)
    {
        long end = Math.Min(data.Length, offset + count);
        for (long i = offset; i < end; i += 16)
        {
            long lineEnd = Math.Min(end, i + 16);
            var hex = new StringBuilder();
            var ascii = new StringBuilder();
            for (long j = i; j < lineEnd; j++)
            {
                hex.Append(data[j].ToString("X2")).Append(' ');
                ascii.Append(data[j] >= 0x20 && data[j] < 0x7F ? (char)data[j] : '.');
            }
            Console.WriteLine($"{label} {i,10:X8}  {hex,-49}{ascii}");
        }
    }

    // ========================================================================
    // findstring - search decompressed vrb main chunks for a string (read-only)
    // ========================================================================

    /// <summary>
    /// Decompresses each .vrb's main chunk in the save folder and searches for a
    /// pattern in both ASCII and UTF-16 forms. Default pattern = the save's
    /// DisplayName from .container-info. Read-only; answers "where does this
    /// string live?" without deserializing the bundle.
    /// </summary>
    private static int CmdFindString(string saveDir, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            pattern = SaveEngine.ReadDisplayName(saveDir);
            if (string.IsNullOrWhiteSpace(pattern))
            {
                Console.Error.WriteLine("findstring needs a pattern, and the save has no DisplayName to default to.");
                return 1;
            }
            Console.WriteLine($"No pattern given; using the save's DisplayName '{pattern}'.");
        }

        Console.WriteLine($"Searching decompressed main chunks of every .vrb in '{saveDir}' for '{pattern}' (ASCII + UTF-16).");
        int total = 0;
        foreach (var f in Directory.GetFiles(saveDir, "*.vrb").OrderBy(x => x, StringComparer.Ordinal))
        {
            byte[] chunk;
            try { chunk = MainChunkBytes(f); }
            catch (Exception ex) { Console.WriteLine($"  {Path.GetFileName(f)}: skipped ({ex.Message})"); continue; }

            var hits = new List<string>();
            string latin = Encoding.Latin1.GetString(chunk);
            int idx = 0;
            while ((idx = latin.IndexOf(pattern, idx, StringComparison.Ordinal)) >= 0)
            {
                hits.Add($"ascii@0x{idx:X}");
                idx += Math.Max(1, pattern.Length);
                if (hits.Count >= 100) break;
            }
            int even = chunk.Length & ~1;
            string uni = Encoding.Unicode.GetString(chunk, 0, even);
            idx = 0;
            while ((idx = uni.IndexOf(pattern, idx, StringComparison.Ordinal)) >= 0)
            {
                hits.Add($"utf16@byte0x{idx * 2:X}");
                idx += Math.Max(1, pattern.Length);
                if (hits.Count >= 100) break;
            }

            if (hits.Count == 0)
                Console.WriteLine($"  {Path.GetFileName(f)}: raw={chunk.Length,9}  no match");
            else
            {
                total += hits.Count;
                Console.WriteLine($"  {Path.GetFileName(f)}: raw={chunk.Length,9}  {hits.Count} hit(s): {string.Join(", ", hits.Take(20))}{(hits.Count > 20 ? " ..." : "")}");
            }
        }
        Console.WriteLine(total == 0
            ? "RESULT: the string is NOT present in any vrb main chunk."
            : $"RESULT: {total} hit(s) across the vrb main chunks.");
        return 0;
    }

    // ========================================================================
    // clone - copy a save to a new folder with a new display name
    // ========================================================================

    /// <summary>
    /// Copies the save's root files and Blobs/ into a new folder under SaveGames
    /// (skipping .autosaves/, .backups/ history and irrelevant generated files),
    /// then sets the copy's DisplayName to the new name and clears the debug-menu
    /// flag so the clone loads without the debug popup. The source is untouched.
    /// </summary>
    private static int CmdClone(string saveDir, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            Console.Error.WriteLine("clone needs a new name: SE2SaveEditor.exe <save> clone <newName>");
            return 1;
        }
        foreach (char c in newName)
            if (Path.GetInvalidFileNameChars().Contains(c))
            {
                Console.Error.WriteLine($"new name contains invalid filename characters: '{newName}'");
                return 1;
            }
        if (newName.Length * 2 > 40)
        {
            Console.Error.WriteLine($"new name too long: {newName.Length * 2} UTF-16 bytes exceeds the 40-byte limit the game stores internally (max 20 characters).");
            return 1;
        }

        string destDir = Path.Combine(SaveEngine.SaveGamesRoot, newName);
        if (Directory.Exists(destDir))
        {
            Console.Error.WriteLine($"destination folder already exists: {destDir}");
            return 1;
        }

        Console.WriteLine($"Cloning '{saveDir}' -> '{destDir}'");
        Directory.CreateDirectory(destDir);
        int copied = 0;
        foreach (string file in Directory.GetFiles(saveDir))
        {
            string name = Path.GetFileName(file);
            if (string.Equals(name, "savegame.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "editor-log.txt", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".new", StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(file, Path.Combine(destDir, name));
            copied++;
            Console.WriteLine($"  copied {name} ({new FileInfo(file).Length:N0} bytes)");
        }
        foreach (string sub in Directory.GetDirectories(saveDir))
        {
            string subName = Path.GetFileName(sub);
            if (subName.StartsWith(".", StringComparison.Ordinal)) continue; // .autosaves, .backups, .container-info dirs etc.
            CopyTree(sub, Path.Combine(destDir, subName));
            Console.WriteLine($"  copied {subName}/");
        }
        if (copied == 0)
        {
            Console.Error.WriteLine("no root files copied; aborting before rename.");
            return 2;
        }

        string ci = SaveEngine.ContainerInfoPath(destDir);
        if (!File.Exists(ci))
        {
            Console.Error.WriteLine("clone copied the folder but .container-info is missing; cannot set DisplayName.");
            return 2;
        }

        Console.WriteLine($"Renaming display name -> '{newName}'");
        int rc = SaveEngine.SetDisplayName(ci, newName, "clone");
        if (rc != 0) return rc;

        if (SaveEngine.ReadFlag(ci) == true)
        {
            Console.WriteLine("Clearing debug-menu flag on the clone (clean load).");
            rc = SaveEngine.ClearDebugFlag(destDir, dryRun: false);
            if (rc != 0) return rc;
        }

        Console.WriteLine($"DONE: clone ready at '{destDir}'. Source '{saveDir}' untouched.");
        return 0;
    }

    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.GetDirectories(src))
            CopyTree(Path.Combine(src, Path.GetFileName(d)), Path.Combine(dst, Path.GetFileName(d)));
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"SE2SaveEditor v{BuildInfo.Version} - offline editor for Space Engineers 2 saves. Never launches the game.");
        Console.WriteLine();
        Console.WriteLine("""
USAGE
  SE2SaveEditor.exe <saveName|path> <command> [options]
  SE2SaveEditor.exe <diagnosticMode> <path>

SAVE
  <saveName|path>  A save-folder name under %APPDATA%\SpaceEngineers2\AppData\SaveGames,
                   or a full path to a save folder (needs savegame.vrb or autosave slots).
                   Example: "Quick Start Survival"

EDIT COMMANDS (modify only the target file; a backup is taken first)
  subsaves                   List every sub-save target: current master, autosave slots, backups.
  grids                      List grids (diagnostic): name | owner | player | position | blocks | PCU | power | ore-det | drills | damaged | distance.
  blocks                     Per-block breakdown of one grid: --grid <index|name> [--fields]. Read-only.
                             Summary line includes the count of blocks not at a perfect state.
  bbox                       Research probe (issue #17): dump a grid's absolute Position and every
                             block/subgrid entity's grid-relative transform (ChildTransform), then
                             compute the local bounding box. --grid <index|name>. Read-only.
  delete                     Delete selected grids and their child entities.
  move                       Move selected grids (rotation preserved), or the player with --player.
  power-off                  Turn off selected grids (IsTurnedOn=false).
  detectors-off              Disable ore detectors on selected grids (sets the detector's
                             Broadcast/Enabled flag to false; block power is not changed).
  clear-debug-flag           Remove the debug-menu flag from .container-info.
  findstring [pattern]       Search decompressed vrb main chunks for a string (ASCII + UTF-16).
                             Default pattern = the save's DisplayName. Read-only diagnostic.
  clone <newName>            Copy this save to a new SaveGames folder under <newName>, set the
                             copy's display name to <newName>, clear its debug flag. Source untouched.
  session                    Diagnostic: catalog the entity ids sessioncomponents.vrb references
                             and which of them land on grids (session-protection preview). Read-only.
  session-roundtrip          Test: read sessioncomponents.vrb, write it back with an identity id
                             map, re-read and verify structure. PASS removes the temp file. Does
                             not touch the original (temp is <file>.new only).

GRID SELECTION (a grid matches if it meets ANY of the given criteria)
  --name <text>              Grid name substring, case-insensitive. Repeatable.
  --id <id>                  Builder index (ID column of 'grids'), debug name, or substring. Repeatable.
  --beyond <km>              Grids farther than <km> km from the player.
  --below-blocks <n>         Grids with fewer than <n> blocks.
  --below-pcu <n>            Alias of --below-blocks (still block count; see PCU note).
  --all                      All grids.

DEBRIS REPORT (delete-only)
  --debris                   Report small NON-player grids (real PCU below the threshold) that
                             the ownership rule refuses. They are NEVER deleted â€” hard coded
                             rule: only player-owned grids are ever modified.
  --debris-pcu <n>           Debris cut-off in PCU. Valid 1..99 (default 10); must be < 100.

MOVE OPTIONS
  --near-player <m>          Place grids in a spiral around the player within <m> meters.
  --to <x,y,z>               Move grids to this exact world position (meters).
  --player                   With 'move': move the player character entity itself
                            (CompositeCharacterServer) instead of grids. Requires --to.
                            Every grid is verified unchanged before the file is replaced.

OTHER OPTIONS
  --dry-run                  Print what would change; write nothing.
  --grid <index|name>        Grid for the 'blocks' and 'bbox' commands (index from 'grids', or exact name).
  --fields                   With 'blocks': also dump component fields/properties and per-block
                             health detail (fractures/damaged count, HealthIntegrity) of sample blocks.
  --gamedir <dir>            Override the Game2 directory.
  --subsave <target>         Which file the edit commands operate on: 'master' (default), an
                             autosave slot number, a .backups file name, or a full path.

DIAGNOSTIC MODES (legacy shape)
  inspect <dir>              Pure container-format dump (no game DLLs).
  types <dir>                Dump serialized type tables.
  identify <file.vrb>        Identify the [Main] chunk root type.
  read <dir>                 Deserialize savegame.vrb and dump the object graph.
  grids <dir>                Grid table (name | owner | position | blocks | power | ore-det | drills | dist).
  investigate <dir>          Structural facts used by delete (roots/children/parallelism).
  write <dir>                Round-trip demo: flips one grid's power, writes savegame_edited.vrb.
  dumpchunk <f.vrb> <out>    Write the main chunk's decompressed bytes to <out> (for hex editors).
  chunkdiff <a.vrb> <b.vrb>  Hex-level compare of two saves' decompressed main chunks (read-only).

NOTES
  * PCU: per-grid PCU is derived at runtime from block definitions. This tool uses a REAL
    per-block PCU table (832 composites / 416 block defs, extracted from the SDK's vanilla
    content; unknown blocks default to 1 PCU). The debris cut-off (--debris / --debris-pcu)
    uses REAL per-grid PCU. --below-pcu remains an alias of --below-blocks (block count).
  * Ownership guard (HARD CODED RULE): only grids owned by the player identity resolved FROM
    the save are mutated. No flag or option can expand the selection to non-player grids;
    explicit --name/--id targeting of a non-player grid is always refused, and there is no
    --force override.
  * Session files: sessioncomponents.vrb references world entities by the same int ids as
    savegame.vrb. There is no session guard — move/power-off/detectors-off never change an
    entity id, so session references stay valid for those operations. 'delete' on the master
    save may remove session-referenced grids by resequencing: entity ids are renumbered
    across savegame.vrb + sessioncomponents.vrb in lockstep (refused if the session file
    cannot be read or the flat entity list is not parallel to the builder list).
  * Every command modifies only the target file (savegame.vrb, or the file chosen with
    --subsave), except 'delete' on the master save, which also rewrites
    sessioncomponents.vrb to keep the shared id space consistent. assetjournal.vrb /
    modlist.vrb are never touched (power state lives on the grid component inside
    savegame.vrb).
  * Safety: the edited bundle is written to a temp file, re-read and verified, then the
    original target is backed up to a .backups\ folder next to it and replaced. --dry-run
    writes nothing. Use 'subsaves' to list every target.
  * Exit codes: 0 = success, 1 = usage/selection error, 2 = load/write/verify failure,
    3 = no grids matched.
""");
    }
}

// ============================================================================
// Supporting types
// ============================================================================


readonly record struct Entry(long Offset, ulong Checksum, long RawSize, long UncompressedSize, byte Compression);

