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

        // ---- blueprint shape: blueprints <subcommand> [name] [options] (issue #37) ----
        if (args[0] is "blueprints" or "bp")
        {
            try { return CmdBlueprints(args); }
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
            Console.Error.WriteLine($"Resolved save '{saveDir}', but no command given. Commands: subsaves | grids | blocks | bbox | export | models | anchor | delete | move | power-off | detectors-off | fix-grid | clear-debug-flag | session | session-attrib | session-inspect | session-roundtrip");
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
                case "export": return CmdExportGeometry(saveDir, opts);
                case "models": return CmdModels(saveDir, opts);
                case "prepare-textures": case "preparetextures": case "prep-textures": return CmdPrepareTextures(saveDir, opts);
                case "anchor": return CmdAnchor(saveDir, opts);
                case "delete": return CmdDelete(saveDir, opts);
                case "move": return CmdMove(saveDir, opts);
                case "power-off": case "poweroff": return CmdPowerOff(saveDir, opts);
                case "detectors-off": case "detectors_off": case "detectors": return CmdDetectorsOff(saveDir, opts);
                case "fix-grid": case "fixgrid": case "fix": return SaveEngine.CmdFixGrid(saveDir, opts);
                case "clear-debug-flag": case "clear-debug": return ClearDebugFlag(saveDir, opts.DryRun);
                case "findstring": return CmdFindString(saveDir, positional.Count > 2 ? positional[2] : null);
                case "clone": return CmdClone(saveDir, positional.Count > 2 ? positional[2] : null);
                case "session-name-route": return CmdSessionNameRoute(saveDir, positional.Count > 2 ? positional[2] : null);
                case "projected-inspect": case "projectedinspect":
                    return SaveEngine.CmdProjectedInspect(saveDir, positional.Count > 2 ? positional[2] : null);
                default:
                    Console.Error.WriteLine($"Unknown command '{positional[1]}'. Commands: subsaves | grids | blocks | bbox | export | models | prepare-textures | anchor | delete | move | power-off | detectors-off | fix-grid | clear-debug-flag | findstring | clone | session | session-attrib | session-inspect | session-roundtrip | session-name-route | projected-inspect");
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
        Console.WriteLine($"{"ID",-6} {"NAME",-42} {"OWNER",-12} {"PLAYER",-7} {"POSITION (m)",-30} {"BLOCKS",-8} {"PROJECTED",-10} {"PCU",-8} {"POWER",-7} {"ORE-DET",-7} {"DRILLS",-7} {"DAMGD",-7} {"DIST(m)",-8}");
        Console.WriteLine($"* ID = entity index (what 'blocks --grid' and '--id' accept). BLOCKS = block count. PROJECTED = projected (unwelded) blocks attached to the grid (#21). PCU = real per-grid PCU ({PcuTable.Route}). DRILLS = drill composites among child blocks. DAMGD = blocks not at a perfect state (damaged/destroyed fractures; subgrid content included). DIST = meters from player.");
        foreach (var g in grids)
        {
            string isPlayer = IsPlayerOwner(g.Owner, playerOwner) ? "yes" : "no";
            string dist = g.Position.HasValue && player.HasValue ? g.Position.Value.DistanceTo(player.Value).ToString("F0") : "-";
            Console.WriteLine($"{g.Index,-6} {Trunc(g.Name, 40),-42} {Trunc(g.Owner, 10),-12} {isPlayer,-7} {FmtPos(g.Position),-30} " +
                $"{g.Blocks,-8} {g.ProjectedBlocks,-10} {g.Pcu,-8} {(g.Powered.HasValue ? (g.Powered.Value ? "on" : "off") : "?"),-7} {(g.HasOreDetector ? "yes" : "no"),-7} {g.Drills,-7} {g.DamagedBlocks,-7} {dist,-8}");
        }
    }


    // =========================================================================
    // blueprints (issue #37): list/inspect/edit blueprints under %APPDATA%\...\Blueprints
    // Stage 2 adds write operations (re-anchor, thruster replacer) with backup + verify.
    // =========================================================================

    private static int CmdBlueprints(string[] args)
    {
        string sub = args.Length > 1 ? args[1].ToLowerInvariant() : "list";
        if (sub is "list" or "ls") return BpList();
        if (sub == "reanchor") return BpReanchor(args);
        if (sub is "replace-thrusters" or "replace") return BpReplaceThrusters(args);

        if (sub is not ("show" or "info"))
        {
            Console.Error.WriteLine($"Unknown blueprint subcommand '{sub}'. Available: list, show <name|path> [--grid <index|name>], reanchor <name|path> [--grid <index|name>] [--mode center|cockpit|point|block] [--at x,y,z] [--block <index>] [--dry-run], replace-thrusters <name|path> [--to hydrogen|ion|atmospheric] [--dry-run].");
            return 1;
        }

        string name = null;
        string grid = null;
        for (int i = 2; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--grid")
            {
                if (i + 1 >= args.Length) { Console.Error.WriteLine("--grid needs an index or a grid name."); return 1; }
                grid = args[++i];
            }
            else if (a.StartsWith("--")) { Console.Error.WriteLine($"Unknown option '{a}'."); return 1; }
            else if (name == null) name = a;
            else { Console.Error.WriteLine($"Unexpected extra argument '{a}'."); return 1; }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            Console.Error.WriteLine("Usage: SE2SaveEditor.exe blueprints show <name|path> [--grid <index|name>].");
            return 1;
        }

        var bp = BlueprintEngine.FindBlueprint(name);
        if (bp == null)
        {
            Console.Error.WriteLine($"No blueprint matched '{name}'. Use 'blueprints list' to see what exists.");
            return 1;
        }

        return BpShow(bp, grid);
    }

    private static int BpList()
    {
        var root = BlueprintEngine.BlueprintsRoot;
        Console.WriteLine($"Blueprint root: {root}");
        if (!Directory.Exists(root)) { Console.WriteLine("(root does not exist)"); return 0; }

        var all = BlueprintEngine.ListBlueprints();
        if (all.Count == 0) { Console.WriteLine("No blueprints found."); return 0; }

        Console.WriteLine($"{"NAME",-42} {"BLOCKS",7} {"PCU",8} {"UPDATED",-19} {"UGC",-4}  GRID");
        Console.WriteLine(new string('-', 84));
        foreach (var b in all)
        {
            string updated = b.UpdatedAt?.ToString("yyyy-MM-dd HH:mm") ?? "?";
            string titleNote = !string.Equals(b.Title, b.Name, StringComparison.Ordinal)
                ? $"   (title: {Trunc(b.Title, 30)})"
                : "";
            Console.WriteLine($"{Trunc(b.Name, 40),-42} {b.BlockCount,7} {b.Pcu,8} {updated,-19} {(b.IsSubscribed ? "yes" : "-"),-4}  {(b.HasGridFile ? "ok" : "MISSING")}{titleNote}");
        }
        Console.WriteLine();
        Console.WriteLine($"{all.Count} blueprint(s). Use 'blueprints show <name>' for per-grid geometry.");
        return 0;
    }

    private static int BpShow(BlueprintInfo bp, string grid)
    {
        Console.WriteLine($"blueprint : {bp.Name}   (folder: \"{bp.FolderName}\")");
        Console.WriteLine($"title     : {bp.Title}");
        Console.WriteLine($"container : {(bp.HasContainerInfo ? "ok" : "MISSING")}   icon: {(bp.IconPath != null ? "ok" : "-")}");
        if (bp.HasContainerInfo)
            Console.WriteLine($"blocks    : {bp.BlockCount}   pcu: {bp.Pcu}   created: {(bp.CreatedAt?.ToString("yyyy-MM-dd HH:mm") ?? "?")}   updated: {(bp.UpdatedAt?.ToString("yyyy-MM-dd HH:mm") ?? "?")}");
        if (bp.IsSubscribed)
            Console.WriteLine("NOTE: UGC-subscribed blueprint - write operations will be refused.");
        Console.WriteLine();

        if (!bp.HasGridFile)
        {
            Console.WriteLine("No grid.json.vrb - nothing to inspect.");
            return 1;
        }

        EntityBundle bundle = BlueprintEngine.LoadBundle(bp);
        var rows = BlueprintEngine.DescribeGrids(bundle);
        if (rows.Count == 0) { Console.WriteLine("No grids found in grid.json.vrb."); return 1; }

        Console.WriteLine($"grids     : {rows.Count}   (grid file: {bp.GridFile})");
        Console.WriteLine();
        Console.WriteLine($"{"IDX",-4} {"NAME",-40} {"POSITION (m)",-26} {"BLOCKS",-7} {"PCU",-8} {"LOCAL BOX (m)",-40} {"CENTER (m)",-26} {"ROT"}");
        var shown = new List<BlueprintGridRow>();
        foreach (var r in rows)
        {
            if (grid != null && r.Index.ToString() != grid && !string.Equals(r.Name, grid, StringComparison.OrdinalIgnoreCase))
                continue;
            shown.Add(r);
        }

        if (grid != null && shown.Count == 0)
        {
            Console.Error.WriteLine($"No grid matched '{grid}' in blueprint '{bp.Name}' (grids run 0..{rows.Count - 1}; run without --grid to list them).");
            return 3;
        }

        foreach (var r in shown)
        {
            string pos = r.Position.HasValue ? $"{r.Position.Value.X:F1}, {r.Position.Value.Y:F1}, {r.Position.Value.Z:F1}" : "?";
            string box = r.HasBox ? $"{r.LoX:F2}..{r.HiX:F2}  {r.LoY:F2}..{r.HiY:F2}  {r.LoZ:F2}..{r.HiZ:F2}" : "?";
            string center = "?";
            if (r.HasBox)
            {
                double cx = (r.LoX + r.HiX) / 2, cy = (r.LoY + r.HiY) / 2, cz = (r.LoZ + r.HiZ) / 2;
                center = $"{cx:F2}, {cy:F2}, {cz:F2}";
            }
            string rot = r.HasOrientation ? $"{r.Qx:F2}, {r.Qy:F2}, {r.Qz:F2}, {r.Qw:F2}" : "-";
            Console.WriteLine($"{r.Index,-4} {Trunc(r.Name, 38),-40} {pos,-26} {r.Blocks,-7} {r.Pcu,-8} {box,-40} {center,-26} {rot}");
        }

        int totalBlocks = rows.Sum(r => r.Blocks);
        int totalPcu = rows.Sum(r => r.Pcu);
        if (bp.HasContainerInfo && bp.BlockCount > 0 && bp.BlockCount != totalBlocks)
        {
            Console.WriteLine();
            Console.WriteLine($"NOTE: .container-info claims {bp.BlockCount} blocks / {bp.Pcu} PCU, but the bundle holds {totalBlocks} blocks / {totalPcu} PCU.");
            Console.WriteLine("The bundle is what the game loads and what edits write back; the metadata counts look stale (game-side quirk).");
        }

        var primary = shown[0];
        if (primary.HasBox && primary.OriginOffset > 0.5)
        {
            Console.WriteLine();
            Console.WriteLine($"Paste anchor: grid {primary.Index} is normalized to (0,0,0), but its geometry center sits {primary.OriginOffset:F1} m away.");
            Console.WriteLine($"That offset is why the pasted ship lands away from the aim point (issue #28). Fix it with 'blueprints reanchor {bp.Name}'.");
        }
        return 0;
    }

    // ---- blueprints reanchor (issue #37 stage 2) ----

    private static int BpReanchor(string[] args)
    {
        string name = null, grid = null, mode = "center", atText = null;
        int blockIdx = -1;
        bool dryRun = false;
        for (int i = 2; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--grid")
            {
                if (i + 1 >= args.Length) { Console.Error.WriteLine("--grid needs an index or a grid name."); return 1; }
                grid = args[++i];
            }
            else if (a == "--mode")
            {
                if (i + 1 >= args.Length) { Console.Error.WriteLine("--mode needs center|cockpit|point|block."); return 1; }
                mode = args[++i].ToLowerInvariant();
            }
            else if (a == "--at")
            {
                if (i + 1 >= args.Length) { Console.Error.WriteLine("--at needs <x,y,z> in grid-local meters."); return 1; }
                atText = args[++i];
            }
            else if (a == "--block")
            {
                if (i + 1 >= args.Length) { Console.Error.WriteLine("--block needs a 0-based direct-child block index."); return 1; }
                if (!int.TryParse(args[++i], out blockIdx) || blockIdx < 0) { Console.Error.WriteLine("--block expects a non-negative integer."); return 1; }
            }
            else if (a == "--dry-run") dryRun = true;
            else if (a.StartsWith("--")) { Console.Error.WriteLine($"Unknown option '{a}'."); return 1; }
            else if (name == null) name = a;
            else { Console.Error.WriteLine($"Unexpected extra argument '{a}'."); return 1; }
        }

        if (mode is not ("center" or "cockpit" or "point" or "block"))
        {
            Console.Error.WriteLine($"Unknown mode '{mode}' (center | cockpit | point | block).");
            return 1;
        }
        WorldPos? at = null;
        if (atText != null)
        {
            if (!TryParseTriple(atText, out WorldPos p))
            {
                Console.Error.WriteLine($"--at expects x,y,z (grid-local meters), got '{atText}'.");
                return 1;
            }
            at = p;
        }
        if (mode == "point" && at == null) { Console.Error.WriteLine("--mode point requires --at <x,y,z>."); return 1; }

        if (string.IsNullOrWhiteSpace(name))
        {
            Console.Error.WriteLine("Usage: SE2SaveEditor.exe blueprints reanchor <name|path> [--grid <index|name>] [--mode center|cockpit|point|block] [--at x,y,z] [--block <index>] [--dry-run].");
            return 1;
        }
        var bp = BlueprintEngine.FindBlueprint(name);
        if (bp == null) { Console.Error.WriteLine($"No blueprint matched '{name}'. Use 'blueprints list' to see what exists."); return 1; }
        if (bp.IsSubscribed) { Console.Error.WriteLine($"Blueprint '{bp.Name}' is UGC-subscribed - refusing to edit it. Unsubscribe it or work on your own copy."); return 1; }
        if (!bp.HasGridFile) { Console.Error.WriteLine($"Blueprint '{bp.Name}' has no grid.json.vrb to edit."); return 1; }

        var bundle = BlueprintEngine.LoadBundle(bp);
        return BlueprintEdit.Reanchor(bundle, bp, grid, mode, at, blockIdx, dryRun);
    }

    // ---- blueprints replace-thrusters (issue #37 stage 2) ----

    private static int BpReplaceThrusters(string[] args)
    {
        string name = null, to = null;
        bool dryRun = false;
        for (int i = 2; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--to")
            {
                if (i + 1 >= args.Length) { Console.Error.WriteLine("--to needs hydrogen|ion|atmospheric."); return 1; }
                to = args[++i].ToLowerInvariant();
                if (to is not ("hydrogen" or "ion" or "atmospheric"))
                {
                    Console.Error.WriteLine($"Unknown family '{to}' (hydrogen | ion | atmospheric).");
                    return 1;
                }
            }
            else if (a == "--dry-run") dryRun = true;
            else if (a.StartsWith("--")) { Console.Error.WriteLine($"Unknown option '{a}'."); return 1; }
            else if (name == null) name = a;
            else { Console.Error.WriteLine($"Unexpected extra argument '{a}'."); return 1; }
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            Console.Error.WriteLine("Usage: SE2SaveEditor.exe blueprints replace-thrusters <name|path> [--to hydrogen|ion|atmospheric] [--dry-run].");
            return 1;
        }
        var bp = BlueprintEngine.FindBlueprint(name);
        if (bp == null) { Console.Error.WriteLine($"No blueprint matched '{name}'. Use 'blueprints list' to see what exists."); return 1; }
        if (bp.IsSubscribed) { Console.Error.WriteLine($"Blueprint '{bp.Name}' is UGC-subscribed - refusing to edit it. Unsubscribe it or work on your own copy."); return 1; }
        if (!bp.HasGridFile) { Console.Error.WriteLine($"Blueprint '{bp.Name}' has no grid.json.vrb to edit."); return 1; }

        var bundle = BlueprintEngine.LoadBundle(bp);
        return BlueprintEdit.ReplaceThrusters(bundle, bp, to, dryRun);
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

    // issue #17: the anchor convention (AnchorIsMinCorner), extent-box and
    // orientation helpers live in SaveEngine (single source of truth shared
    // with 'move'); they resolve here via `using static`.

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
                    {
                        string guid = isBlock ? DefinitionGuidOf(cur) : null;
                        double? size = (guid != null && PcUResearch.BlockSizes.ByCompositeGuid.ContainsKey(guid))
                            ? PcUResearch.BlockSizes.ByCompositeGuid[guid] : (double?)null;
                        rows.Add(new BboxRow { Depth = depth, Kind = isGrid ? "subgrid" : "block", Name = ProbeBlockName(cur), X = x, Y = y, Z = z, Rot = rot, Guid = guid, Size = size });
                    }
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

        // --- WORLD-SPACE oriented bounding box (issue #17 deliverable) ---
        // Built from the grid's OWN direct block entities (depth 1). Subgrids are
        // separate grid entities with their own bbox and are not composed in here.
        var ownBlocks = rows.Where(r => r.Depth == 1 && r.Kind == "block").ToList();
        if (ownBlocks.Count == 0)
        {
            Console.WriteLine();
            Console.WriteLine("no direct (depth-1) block entities to build a world bbox from.");
            return 0;
        }

        // Grid-local box under the anchor convention (see AnchorIsMinCorner).
        double loX = double.MaxValue, loY = double.MaxValue, loZ = double.MaxValue;
        double hiX = double.MinValue, hiY = double.MinValue, hiZ = double.MinValue;
        foreach (var r in ownBlocks)
        {
            double s = r.Size ?? PcUResearch.BlockSizes.DefaultSizeMeters;
            double x0 = AnchorIsMinCorner ? r.X : r.X - s;
            double x1 = AnchorIsMinCorner ? r.X + s : r.X;
            double y0 = AnchorIsMinCorner ? r.Y : r.Y - s;
            double y1 = AnchorIsMinCorner ? r.Y + s : r.Y;
            double z0 = AnchorIsMinCorner ? r.Z : r.Z - s;
            double z1 = AnchorIsMinCorner ? r.Z + s : r.Z;
            if (x0 < loX) loX = x0; if (x1 > hiX) hiX = x1;
            if (y0 < loY) loY = y0; if (y1 > hiY) hiY = y1;
            if (z0 < loZ) loZ = z0; if (z1 > hiZ) hiZ = z1;
        }

        double qx = 0, qy = 0, qz = 0, qw = 1;
        bool haveRot = TryReadGridOrientation(g.Eob, out qx, out qy, out qz, out qw);

        var pos = g.Position ?? new WorldPos(0, 0, 0);
        double wMinX = double.MaxValue, wMinY = double.MaxValue, wMinZ = double.MaxValue;
        double wMaxX = double.MinValue, wMaxY = double.MinValue, wMaxZ = double.MinValue;
        for (int i = 0; i < 8; i++)
        {
            double cx = (i & 1) == 0 ? loX : hiX;
            double cy = (i & 2) == 0 ? loY : hiY;
            double cz = (i & 4) == 0 ? loZ : hiZ;
            RotateByQuat(cx, cy, cz, qx, qy, qz, qw, out double rx, out double ry, out double rz);
            double wx = pos.X + rx, wy = pos.Y + ry, wz = pos.Z + rz;
            if (wx < wMinX) wMinX = wx; if (wx > wMaxX) wMaxX = wx;
            if (wy < wMinY) wMinY = wy; if (wy > wMaxY) wMaxY = wy;
            if (wz < wMinZ) wMinZ = wz; if (wz > wMaxZ) wMaxZ = wz;
        }

        Console.WriteLine();
        Console.WriteLine($"--- WORLD-SPACE bounding box (oriented; block anchor = {(AnchorIsMinCorner ? "min corner" : "max corner")}) ---");
        Console.WriteLine($"grid-local box:  ({loX:F3}, {loY:F3}, {loZ:F3}) .. ({hiX:F3}, {hiY:F3}, {hiZ:F3})");
        Console.WriteLine($"orientation (x,y,z,w): ({qx:F4}, {qy:F4}, {qz:F4}, {qw:F4}){(haveRot ? "" : "   [UNREADABLE - assumed identity]")}");
        Console.WriteLine($"world min:    ({wMinX:F3}, {wMinY:F3}, {wMinZ:F3})");
        Console.WriteLine($"world max:    ({wMaxX:F3}, {wMaxY:F3}, {wMaxZ:F3})");
        Console.WriteLine($"world extent: ({wMaxX - wMinX:F3}, {wMaxY - wMinY:F3}, {wMaxZ - wMinZ:F3})");
        Console.WriteLine($"world center: ({(wMinX + wMaxX) / 2:F3}, {(wMinY + wMaxY) / 2:F3}, {(wMinZ + wMaxZ) / 2:F3})");
        Console.WriteLine($"built from {ownBlocks.Count} direct blocks; unknown block sizes default to {PcUResearch.BlockSizes.DefaultSizeMeters} m.");
        return 0;
    }

    // ========================================================================
    // export geometry (issue #17 follow-up): dump grid geometry as JSON for
    // offline tooling. The GUI 3D viewer (issue #32) shares this loader via
    // SaveEngine.LoadGridGeometry. Outputs block anchors + sizes in grid-local
    // space, plus the grid's world transform and orientation.
    // ========================================================================

    private static int CmdExportGeometry(string saveDir, Options o)
    {
        if (string.IsNullOrWhiteSpace(o.Grid))
        {
            Console.Error.WriteLine("'export' needs --grid <index|name> (indices/names come from 'grids').");
            return 1;
        }

        var geo = LoadGridGeometry(saveDir, o.MasterFile, o.Grid);
        if (!geo.Ok)
        {
            Console.Error.WriteLine(geo.Error);
            return 3;
        }

        // Emit JSON
        var sb = new StringBuilder();
        sb.Append("{\n");
        sb.Append($"  \"gridName\": \"{geo.GridName}\",\n");
        sb.Append($"  \"gridIndex\": {geo.GridIndex},\n");
        sb.Append($"  \"owner\": \"{geo.Owner}\",\n");
        sb.Append($"  \"isPlayer\": {geo.IsPlayer.ToString().ToLowerInvariant()},\n");
        sb.Append($"  \"position\": {{ \"x\": {geo.Position.X}, \"y\": {geo.Position.Y}, \"z\": {geo.Position.Z} }},\n");
        sb.Append($"  \"orientation\": {{ \"qx\": {geo.Qx}, \"qy\": {geo.Qy}, \"qz\": {geo.Qz}, \"qw\": {geo.Qw} }},\n");
        sb.Append($"  \"hasOrientation\": {geo.HasOrientation.ToString().ToLowerInvariant()},\n");
        if (geo.PlayerPos.HasValue)
        {
            var p = geo.PlayerPos.Value;
            sb.Append($"  \"playerPos\": {{ \"x\": {p.X}, \"y\": {p.Y}, \"z\": {p.Z} }},\n");
        }
        sb.Append($"  \"unknownSizeCount\": {geo.UnknownSizeCount},\n");
        sb.Append($"  \"unreadableCount\": {geo.UnreadableCount},\n");
        sb.Append("  \"blocks\": [\n");
        for (int i = 0; i < geo.Blocks.Count; i++)
        {
            var b = geo.Blocks[i];
            sb.Append($"    {{ \"x\": {b.X}, \"y\": {b.Y}, \"z\": {b.Z}, \"size\": {b.Size}, \"guid\": \"{b.Guid}\" }}");
            if (i < geo.Blocks.Count - 1) sb.Append(",");
            sb.Append("\n");
        }
        sb.Append("  ]\n");
        sb.Append("}\n");

        Console.Write(sb.ToString());
        return 0;
    }

    // ========================================================================
    // models probe (issue #33): resolve each block definition of a grid to its
    // baked model and report how much triangle geometry the 3D viewer would draw.
    // Validates the asset-resolution chain (TSV -> .def -> .vrm) and the LOD
    // extraction without opening the GUI. Armor blocks resolve to .armblock and get a
    // reconstructed silhouette mesh (issue #43); only pure-cuboid armors stay on the box.
    // ========================================================================
    private static int CmdModels(string saveDir, Options o)
    {
        if (string.IsNullOrWhiteSpace(o.Grid))
        {
            Console.Error.WriteLine("'models' needs --grid <index|name> (indices/names come from 'grids').");
            return 1;
        }

        var geo = LoadGridGeometry(saveDir, o.MasterFile, o.Grid);
        if (!geo.Ok)
        {
            Console.Error.WriteLine(geo.Error);
            return 3;
        }

        var lib = new BlockModelLibrary();
        if (!lib.Available)
        {
            Console.Error.WriteLine("content root / contentcache-mapping.tsv not found (is --gamedir correct?).");
            return 3;
        }

        var byGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in geo.Blocks)
        {
            string g = b.Guid ?? "?";
            byGuid[g] = byGuid.GetValueOrDefault(g) + 1;
        }

        int meshBlocks = 0, armorMeshBlocks = 0, armorBlocks = 0, missBlocks = 0;
        int meshDefs = 0, armorMeshDefs = 0, armorDefs = 0, missDefs = 0;
        long[] lodTris = new long[4];
        long totalVerts = 0;
        var rows = new List<(string Guid, int Count, string File, bool Mesh, string Reason, int Lods, long Lod0Tris)>();

        foreach (var kv in byGuid.OrderByDescending(k => k.Value))
        {
            var model = lib.GetModel(kv.Key);
            string reason = lib.GetMissReason(kv.Key);
            bool isArmor = model.SourceFile.EndsWith(".armblock", StringComparison.OrdinalIgnoreCase);

            if (model.HasMesh)
            {
                if (isArmor) { armorMeshBlocks += kv.Value; armorMeshDefs++; }
                else { meshBlocks += kv.Value; meshDefs++; }
            }
            else if (isArmor) { armorBlocks += kv.Value; armorDefs++; }
            else { missBlocks += kv.Value; missDefs++; }

            long lod0 = 0;
            for (int li = 0; li < model.Lods.Count && li < 4; li++)
            {
                int tris = model.Lods[li].Indices.Length / 3;
                lodTris[li] += (long)tris * kv.Value;      // block-weighted, as the viewer would pay it
                if (li == 0) lod0 = tris;
            }
            foreach (var m in model.Lods) totalVerts += m.Positions.Length / 3;
            rows.Add((kv.Key, kv.Value, model.SourceFile, model.HasMesh, reason, model.Lods.Count, lod0));
        }

        Console.WriteLine($"models for grid #{geo.GridIndex} '{geo.GridName}': {geo.Blocks.Count} blocks, {byGuid.Count} distinct definitions");
        Console.WriteLine($"  baked mesh (.vrm):                 {meshBlocks,5} blocks / {meshDefs,3} defs");
        Console.WriteLine($"  armor mesh (.armblock):     {armorMeshBlocks,5} blocks / {armorMeshDefs,3} defs");
        Console.WriteLine($"  armor box (.armblock):      {armorBlocks,5} blocks / {armorDefs,3} defs");
        Console.WriteLine($"  unresolved (box fallback):         {missBlocks,5} blocks / {missDefs,3} defs");
        Console.WriteLine($"  distinct vertices extracted:       {totalVerts:N0}");
        Console.WriteLine($"  LOD triangle totals (block-weighted): LOD0={lodTris[0]:N0}  LOD1={lodTris[1]:N0}  LOD2={lodTris[2]:N0}  LOD3={lodTris[3]:N0}");
        Console.WriteLine("  top definitions by block count:");
        foreach (var r in rows.Take(20))
        {
            string kind = r.Mesh ? "mesh" : (r.File.EndsWith(".armblock", StringComparison.OrdinalIgnoreCase) ? "armor" : "miss");
            Console.WriteLine($"    {r.Count,5}x  {TruncFile(r.File),-42} {kind,-5} lods={r.Lods}  lod0tris={r.Lod0Tris}");
            if (kind == "miss" && r.Reason.Length > 0) Console.WriteLine($"            -> {r.Reason}");
        }
        return 0;
    }

    // ========================================================================
    // texture prepare/cache (issue #43 part 2): resolve every block material's
    // DDS textures on a grid and copy them into the local texture cache, so the
    // GPU renderer can bind them without re-walking the game content tree. This
    // is the offline "prepare" half of the texturing work; rendering lands later.
    // Read-only on the save; writes only to the cache directory.
    // ========================================================================
    private static int CmdPrepareTextures(string saveDir, Options o)
    {
        if (string.IsNullOrWhiteSpace(o.Grid))
        {
            Console.Error.WriteLine("'prepare-textures' needs --grid <index|name> (indices/names come from 'grids').");
            return 1;
        }

        var geo = LoadGridGeometry(saveDir, o.MasterFile, o.Grid);
        if (!geo.Ok) { Console.Error.WriteLine(geo.Error); return 3; }

        var lib = new BlockModelLibrary();
        if (!lib.Available)
        {
            Console.Error.WriteLine("content root / contentcache-mapping.tsv not found (is --gamedir correct?).");
            return 3;
        }

        var byGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in geo.Blocks)
        {
            string g = b.Guid ?? "?";
            byGuid[g] = byGuid.GetValueOrDefault(g) + 1;
        }

        var cache = new TextureCache();
        int texturedBlocks = 0, texturedDefs = 0, plainBlocks = 0, plainDefs = 0;
        int ddsResolved = 0, ddsMissed = 0;
        var resolvedMaterials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in byGuid)
        {
            var model = lib.GetModel(kv.Key);
            if (model.MaterialGuids.Count == 0) { plainBlocks += kv.Value; plainDefs++; continue; }
            texturedBlocks += kv.Value; texturedDefs++;

            foreach (var mg in model.MaterialGuids)
            {
                var tex = lib.ResolveMaterialTextures(mg);
                bool any = !string.IsNullOrEmpty(tex.ColorMetalPath) || !string.IsNullOrEmpty(tex.NormalRoughnessPath) || !string.IsNullOrEmpty(tex.ExtensionsPath);
                if (any) resolvedMaterials.Add(mg);
                foreach (var (g, p) in new[]
                {
                    (tex.ColorMetalGuid, tex.ColorMetalPath),
                    (tex.NormalRoughnessGuid, tex.NormalRoughnessPath),
                    (tex.ExtensionsGuid, tex.ExtensionsPath),
                })
                {
                    if (string.IsNullOrEmpty(p)) { ddsMissed++; continue; }
                    ddsResolved++;
                    if (cache.EnsureCached(g, p) == null) ddsMissed++;
                }
            }
        }
        cache.SaveManifest();

        long cacheBytes = 0;
        var formatCounts = new Dictionary<int, int>();
        foreach (var e in cache.Entries)
        {
            cacheBytes += e.Bytes;
            formatCounts[e.DxgiFormat] = formatCounts.GetValueOrDefault(e.DxgiFormat) + 1;
        }

        Console.WriteLine($"prepare-textures for grid #{geo.GridIndex} '{geo.GridName}': {geo.Blocks.Count} blocks, {byGuid.Count} distinct definitions");
        Console.WriteLine($"  textured (.vrm with materials):   {texturedBlocks,5} blocks / {texturedDefs,3} defs");
        Console.WriteLine($"  no materials (armor/box/miss):    {plainBlocks,5} blocks / {plainDefs,3} defs");
        Console.WriteLine($"  distinct materials with textures: {resolvedMaterials.Count,4}");
        Console.WriteLine($"  DDS references resolved:          {ddsResolved,5}  (unresolved: {ddsMissed})");
        Console.WriteLine($"  unique textures in cache:         {cache.CachedCount,5}");
        Console.WriteLine($"  cache size:                       {cacheBytes:N0} bytes");
        if (formatCounts.Count > 0)
        {
            var parts = formatCounts.OrderByDescending(k => k.Value).Select(k => $"{DdsFormatName(k.Key)}={k.Value}");
            Console.WriteLine($"  DXGI formats (cached):         {string.Join("  ", parts)}");
        }
        Console.WriteLine($"  cache dir: {cache.CacheDir}");
        return 0;
    }

    private static string DdsFormatName(int f) => f switch
    {
        71 => "BC1", 72 => "BC1_sRGB", 73 => "BC2", 74 => "BC2_sRGB",
        75 => "BC3", 76 => "BC3_sRGB", 77 => "BC4", 78 => "BC4_SN",
        79 => "BC5", 80 => "BC5_SN", 95 => "BC6H_UF", 96 => "BC6H_SF",
        98 => "BC7", 99 => "BC7_sRGB",
        _ => "fmt" + f,
    };

    private static string TruncFile(string s) =>
        string.IsNullOrEmpty(s) ? "(none)" : (s.Length <= 42 ? s : s.Substring(0, 39) + "...");

    // ========================================================================
    // anchor probe (issue #17): empirically determine whether a block's anchor
    // sits at a volume corner or the center, by measuring how adjacent,
    // identically-rotated blocks of KNOWN size are spaced along an axis.
    //
    // Method: group identity-rotated, known-size block pieces that share two
    // of their three local coordinates within the same grid frame (direct
    // parent chain; a subgrid starts a new frame). Within each group, only
    // CONSECUTIVE pairs (sorted along the third axis) can be truly adjacent.
    // For a touching pair with different sizes sLo/sHi, the anchor delta
    // along that axis discriminates:
    //   delta == sLo               -> min-corner anchor
    //   delta == (sLo + sHi) / 2   -> center anchor
    //   delta == sHi               -> max-corner anchor
    // With sLo != sHi the three values are distinct, so votes are unambiguous.
    // Same-size pairs can't discriminate but serve as a lattice sanity check
    // (delta should be an exact multiple of the block size).
    // ========================================================================
    private static int CmdAnchor(string saveDir, Options o)
    {
        var bundle = DeserializeBundle(saveDir, o.MasterFile);
        var grids = EnumerateGrids(bundle);

        if (!string.IsNullOrWhiteSpace(o.Grid))
        {
            var g = ResolveGridLocal(grids, o.Grid);
            if (g == null)
            {
                Console.Error.WriteLine($"no grid matched '{o.Grid}' (use a grid index or exact name; see 'grids')");
                return 3;
            }
            grids = new List<GridInfo> { g };
        }

        // Pure-cube whitelist: defNames that are true cubes (no corner/slope/half
        // shaping). Shaped pieces carry parent-size suffixes but occupy irregular
        // volumes, so they are excluded from the anchor vote to keep it clean.
        var pureCubeGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "5bde69a9-13f8-41d4-8eeb-30fa321a90cd", // ArmorCubeLight250 (2.5 m)
            "402fa427-ea7a-4900-9227-0a41e2f5eb05", // ArmorCubeLight250 (variant)
            "534cbc2b-5748-4e83-a3c2-0543fa913d8e", // ArmorCubeLight50 (0.5 m)
            "3277a77c-59fc-46db-9ba2-3f9b2ac1fead", // ArmorCubeLight50 (variant)
            "e004a810-ffe5-4725-8093-737632a2e82a", // ArmorCube50Heavy (0.5 m)
            "bc172714-00e7-4dfa-96b3-2af943bde6c0", // ArmorCube50Heavy (variant)
            "3a3f2576-ba79-47e0-8736-e15c17165c69", // DetailingCube25 (0.25 m)
            "766f352d-2d7a-4c41-86d0-f10ef38cb5c6", // DetailingCube25 (variant)
        };

        var pieces = new List<AnchorPiece>();
        int frameSeq = 0;
        int subgridEntities = 0; // true subgrids: grid components at depth > 0

        foreach (var g in grids)
        {
            var seen = new HashSet<EntityObjectBuilder>();
            var stack = new Stack<(EntityObjectBuilder Eob, int Frame, int Depth)>();
            stack.Push((g.Eob, 0, 0));

            while (stack.Count > 0)
            {
                var (cur, frame, depth) = stack.Pop();
                if (cur == null || !seen.Add(cur) || depth > 64) continue;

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

                if (depth > 0 && isGrid) subgridEntities++;

                if (depth > 0 && childTransform != null && (isBlock || isGrid) &&
                    TryReadRelativeTransform(childTransform, out double x, out double y, out double z, out string rot))
                {
                    string guid = DefinitionGuidOf(cur);
                    bool known = guid != null && PcUResearch.BlockSizes.ByCompositeGuid.ContainsKey(guid);
                    pieces.Add(new AnchorPiece
                    {
                        Grid = g.Index,
                        GridName = g.Name,
                        Frame = frame,
                        Depth = depth,
                        Kind = isGrid ? "subgrid" : "block",
                        Name = ProbeBlockName(cur),
                        Guid = guid,
                        Size = known ? PcUResearch.BlockSizes.ByCompositeGuid[guid] : (double?)null,
                        X = x, Y = y, Z = z,
                        RotIdentity = IsIdentityRot(rot),
                    });
                }

                // children of a grid live in the grid's own frame; a subgrid starts
                // a new frame (its children are subgrid-relative); non-grid pieces
                // keep the parent's frame
                int childFrame = isGrid ? ++frameSeq : frame;
                foreach (var c in ComponentsOf(cur))
                {
                    if (c == null || c.GetType().Name != "HierarchyComponentObjectBuilder") continue;
                    var children = c.GetType().GetField("Children")?.GetValue(c);
                    foreach (var child in EnumerateChildren(children))
                        stack.Push((child, childFrame, depth + 1));
                }
            }
        }

        int blockPieces = pieces.Count(p => p.Kind == "block");
        int subgridPieces = pieces.Count(p => p.Kind == "subgrid");
        Console.WriteLine($"grids scanned: {grids.Count}   true subgrid entities (grid at depth>0): {subgridEntities}");
        Console.WriteLine($"pieces with readable anchors: {pieces.Count} (blocks {blockPieces}, subgrids {subgridPieces})");

        // --- nesting diagnostic: depth histogram + 0.5 m parity split by depth.
        // If blocks are nested under other blocks, raw ChildTransform coords are
        // parent-relative (wrong frame) and would show up as depth > 1 pieces with
        // arbitrary 0.25-lattice parity. Nested transforms would also need to be
        // composed before any overlap/bbox math is trustworthy.
        var depthHist = new Dictionary<int, int>();
        foreach (var p in pieces)
            depthHist[p.Depth] = depthHist.TryGetValue(p.Depth, out int n) ? n + 1 : 1;
        Console.WriteLine();
        Console.WriteLine("--- hierarchy depth of pieces (1 = direct child of grid root) ---");
        foreach (var kv in depthHist.OrderBy(k => k.Key))
            Console.WriteLine($"  depth {kv.Key}: {kv.Value} pieces");
        int deep05 = 0, deep05Even = 0, deep05Odd = 0;
        foreach (var p in pieces)
        {
            if (p.Depth <= 1 || !p.Size.HasValue || Math.Abs(p.Size.Value - 0.5) > 1e-9) continue;
            deep05++;
            bool even = true;
            foreach (int axis in new[] { 0, 1, 2 })
            {
                double c = CoordOf(p, axis);
                double r = Math.Abs(c) - Math.Floor(Math.Abs(c) / 0.5) * 0.5;
                if (r > 1e-4 && r < 0.5 - 1e-4) { even = false; break; }
            }
            if (even) deep05Even++; else deep05Odd++;
        }
        Console.WriteLine($"  0.5 m pieces at depth>1: {deep05}  (coords even multiples of 0.5: {deep05Even}, odd multiples of 0.25: {deep05Odd})");

        // --- lattice-fraction pass: table-free corner-vs-center discriminator ---
        // Every placement coord is a multiple of the 0.25 m placement lattice.
        // Corner anchor: coord stays on-lattice for every block size (sizes are
        // multiples of 0.25). Center anchor: coord = corner + size/2, so blocks
        // whose size is an odd multiple of 0.25 m (the 0.25 m DetailingCube25)
        // land on half-lattice positions (odd multiples of 0.125).
        int onLattice = 0, halfLattice = 0, offLattice = 0;
        var halfExamples = new List<string>();
        foreach (var p in pieces)
        {
            foreach (int axis in new[] { 0, 1, 2 })
            {
                double c = CoordOf(p, axis);
                double r = c - Math.Floor(c / 0.25) * 0.25; // in [0, 0.25)
                if (r < 1e-4 || r > 0.25 - 1e-4) onLattice++;
                else if (Math.Abs(r - 0.125) < 1e-4)
                {
                    halfLattice++;
                    if (halfExamples.Count < 20)
                        halfExamples.Add($"  grid {p.Grid} frame {p.Frame} {p.Kind} '{Trunc(p.Name, 30)}' size {(p.Size.HasValue ? p.Size.Value.ToString("G") : "?")} axis {(axis == 0 ? "X" : axis == 1 ? "Y" : "Z")} coord {c}");
                }
                else offLattice++;
            }
        }
        Console.WriteLine();
        Console.WriteLine("--- lattice fractions (all anchors, all axes; lattice = 0.25 m) ---");
        Console.WriteLine($"  on-lattice (multiple of 0.25):        {onLattice}");
        Console.WriteLine($"  half-lattice (odd multiple of 0.125): {halfLattice}   <- proves center anchor if present");
        Console.WriteLine($"  off-lattice (neither):                {offLattice}");
        if (halfExamples.Count > 0)
        {
            Console.WriteLine("  half-lattice examples (up to 20):");
            foreach (var h in halfExamples) Console.WriteLine(h);
        }
        Console.WriteLine();

        // --- per-size lattice pass: corner-vs-center per size class ---
        // The 0.25 m lattice test above can only catch a center anchor for the
        // 0.25 m cubes (their center sits at odd multiples of 0.125). For bigger
        // sizes a center anchor still lands on the 0.25 lattice (e.g. 2.5 m cube
        // center at 1.25 = 5 x 0.25). This sharper pass asks, per piece with a
        // known size: is the coord a multiple of the piece's OWN size (corner
        // anchor) or an odd multiple of size/2 (center anchor)?
        var bySize = new Dictionary<double, int[]>(); // size -> [corner, center, other]
        foreach (var p in pieces)
        {
            if (!p.Size.HasValue || p.Size.Value <= 0) continue;
            double s = p.Size.Value;
            if (!bySize.TryGetValue(s, out var st)) { st = new int[3]; bySize[s] = st; }
            foreach (int axis in new[] { 0, 1, 2 })
            {
                double c = CoordOf(p, axis);
                double q = c / s;
                double frac = q - Math.Floor(q); // in [0, 1)
                if (frac < 1e-4 || frac > 1 - 1e-4) st[0]++;
                else if (Math.Abs(frac - 0.5) < 1e-4) st[1]++;
                else st[2]++;
            }
        }
        Console.WriteLine("--- per-size lattice pass (multiple of own size = corner; half-size offset = center) ---");
        foreach (var kv in bySize.OrderBy(k => k.Key))
        {
            var st = kv.Value;
            int total = st[0] + st[1] + st[2];
            Console.WriteLine($"  size {kv.Key:G} m: {total} coords -> corner-multiple {st[0]}, center-offset {st[1]}, other {st[2]}");
        }
        Console.WriteLine();

        // candidates for the delta vote: pure cubes only (whitelist), identity
        // rotation, known size from the table
        var cand = pieces.Where(p => p.Kind == "block" && p.RotIdentity && p.Guid != null
            && pureCubeGuids.Contains(p.Guid) && p.Size.HasValue).ToList();
        int pureCubes = pieces.Count(p => p.Kind == "block" && p.Guid != null && pureCubeGuids.Contains(p.Guid));
        Console.WriteLine($"candidates: {cand.Count} identity-rotated pure cubes with known size ({pureCubes} pure cubes total, {pieces.Count - pureCubes} other pieces skipped)");

        int votesLo = 0, votesCenter = 0, votesHi = 0, votesNone = 0, sameSizeSkipped = 0, pairsTested = 0;
        var matched = new List<string>();

        foreach (int axis in new[] { 0, 1, 2 })
        {
            string axisName = axis == 0 ? "X" : axis == 1 ? "Y" : "Z";
            var groups = new Dictionary<(int Grid, int Frame, double O1, double O2), List<AnchorPiece>>();
            foreach (var p in cand)
            {
                double o1 = axis == 0 ? p.Y : p.X;
                double o2 = axis == 0 ? p.Z : (axis == 1 ? p.Z : p.Y);
                var key = (p.Grid, p.Frame, Math.Round(o1, 3), Math.Round(o2, 3));
                if (!groups.TryGetValue(key, out var list)) { list = new List<AnchorPiece>(); groups[key] = list; }
                list.Add(p);
            }

            foreach (var list in groups.Values)
            {
                if (list.Count < 2) continue;
                list.Sort((a, b) => CoordOf(a, axis).CompareTo(CoordOf(b, axis)));
                for (int i = 0; i + 1 < list.Count; i++)
                {
                    var a = list[i]; var b = list[i + 1];
                    double delta = CoordOf(b, axis) - CoordOf(a, axis);
                    if (delta <= 1e-6) continue; // coincident anchors, not a touching pair
                    double sA = a.Size.Value, sB = b.Size.Value;
                    if (Math.Abs(sA - sB) < 1e-9) { sameSizeSkipped++; continue; } // equal sizes: all hypotheses agree
                    pairsTested++;

                    // a is the coord-LOWER piece, b the coord-HIGHER piece, b sits
                    // on a's +axis side. With unequal sizes the hypotheses differ:
                    //   min-corner anchor: delta = sA  (b's min corner = a's max corner)
                    //   max-corner anchor: delta = sB  (b's max corner = a's max corner + sB)
                    //   center anchor:     delta = (sA + sB) / 2
                    string verdict;
                    if (Math.Abs(delta - sA) < 1e-3) { votesLo++; verdict = "min-corner"; }
                    else if (Math.Abs(delta - sB) < 1e-3) { votesHi++; verdict = "max-corner"; }
                    else if (Math.Abs(delta - (sA + sB) / 2) < 1e-3) { votesCenter++; verdict = "center"; }
                    else { votesNone++; verdict = "none"; continue; }

                    if (matched.Count < 60)
                        matched.Add($"  grid {a.Grid} [{Trunc(a.GridName ?? "", 24)}] frame {a.Frame}: {Trunc(a.Name, 30)} ({sA} m) -> {Trunc(b.Name, 30)} ({sB} m)  delta {axisName} = {delta:F3}  => {verdict}");
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine("--- anchor hypothesis votes (pure-cube adjacent pairs, unequal sizes) ---");
        Console.WriteLine($"  delta == size of coord-LOWER piece [min-corner anchor]: {votesLo}");
        Console.WriteLine($"  delta == size of coord-HIGHER piece [max-corner anchor]: {votesHi}");
        Console.WriteLine($"  delta == (sA + sB) / 2               [center anchor]:     {votesCenter}");
        Console.WriteLine($"  no hypothesis matched (gap / not touching):             {votesNone}");
        Console.WriteLine($"  pairs tested: {pairsTested} (skipped {sameSizeSkipped} equal-size pairs - hypotheses agree there)");
        Console.WriteLine();

        var v = new[] { votesLo, votesCenter, votesHi };
        Array.Sort(v);
        int top = v[2], second = v[1];
        string winner = top == votesLo ? "min-corner anchor" : top == votesCenter ? "center anchor" : "max-corner anchor";

        if (top >= 5 && top >= 2 * second)
            Console.WriteLine($"verdict: {winner} ({top} votes vs {second} next) - strong evidence.");
        else if (top > 0)
            Console.WriteLine($"verdict: leaning {winner} ({top} votes vs {second} next) - weak evidence; inspect the dump below.");
        else
            Console.WriteLine("verdict: inconclusive - no discriminating pairs found. Natural mixed-size adjacency may not exist in this save; consider constructing one on a save copy.");

        Console.WriteLine();
        Console.WriteLine("--- sample of discriminating pairs (up to 60) ---");
        if (matched.Count == 0) Console.WriteLine("  (none)");
        foreach (var m in matched) Console.WriteLine(m);
        Console.WriteLine();

        // --- per-size residue histogram, pure cubes only (sizes certain) ---
        var bySizePure = new Dictionary<double, int[]>(); // size -> [corner, center, other]
        foreach (var p in cand)
        {
            double s = p.Size.Value;
            if (!bySizePure.TryGetValue(s, out var st)) { st = new int[3]; bySizePure[s] = st; }
            foreach (int axis in new[] { 0, 1, 2 })
            {
                double c = CoordOf(p, axis);
                double q = c / s;
                double frac = q - Math.Floor(q);
                if (frac < 1e-4 || frac > 1 - 1e-4) st[0]++;
                else if (Math.Abs(frac - 0.5) < 1e-4) st[1]++;
                else st[2]++;
            }
        }
        Console.WriteLine("--- per-size residues, whitelisted pure cubes only ---");
        foreach (var kv in bySizePure.OrderBy(k => k.Key))
        {
            var st = kv.Value;
            int total = st[0] + st[1] + st[2];
            Console.WriteLine($"  size {kv.Key:G} m: {total} coords -> corner-multiple {st[0]}, center-offset {st[1]}, other {st[2]}");
        }
        Console.WriteLine();

        // --- overlap consistency test: the decisive min-vs-max discriminator ---
        // Blocks in a valid save never intersect. Re-derive each identity-rotated
        // pure cube's 3D extent under each anchor hypothesis and count pairwise
        // intersections within each grid. The true convention yields 0 overlaps;
        // a wrong one yields overlaps wherever extents interleave. Debris grids
        // are reported separately (procedurally scattered wreckage may contain
        // generator artifacts), and coincident anchors are skipped because they
        // overlap under every hypothesis by construction.
        int ovMin = 0, ovMax = 0, ovCenter = 0;
        int ovMinND = 0, ovMaxND = 0, ovCenterND = 0;
        long ovPairs = 0, dupPairs = 0;
        var offenders = new List<(int Grid, string Name, int N, int Min, int Max, int Center)>();
        var ovSizePairs = new Dictionary<string, int>(); // "sA+sB" -> count of pairs overlapping under >=1 hypothesis
        var ovSamples = new Dictionary<string, List<string>>(); // "sA+sB" -> up to 3 sample pair descriptions (non-debris)
        // whitelisted pure-cube GUID -> short defName label, for readable dumps
        var cubeLabel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["5bde69a9-13f8-41d4-8eeb-30fa321a90cd"] = "ArmorCubeLight250",
            ["402fa427-ea7a-4900-9227-0a41e2f5eb05"] = "ArmorCubeLight250 (variant)",
            ["534cbc2b-5748-4e83-a3c2-0543fa913d8e"] = "ArmorCubeLight50",
            ["3277a77c-59fc-46db-9ba2-3f9b2ac1fead"] = "ArmorCubeLight50 (variant)",
            ["e004a810-ffe5-4725-8093-737632a2e82a"] = "ArmorCube50Heavy",
            ["bc172714-00e7-4dfa-96b3-2af943bde6c0"] = "ArmorCube50Heavy (variant)",
            ["3a3f2576-ba79-47e0-8736-e15c17165c69"] = "DetailingCube25",
            ["766f352d-2d7a-4c41-86d0-f10ef38cb5c6"] = "DetailingCube25 (variant)",
        };

        foreach (var grp in cand.GroupBy(p => p.Grid))
        {
            var list = grp.ToList();
            string gname = list[0].GridName ?? "";
            bool debris = gname.IndexOf("debris", StringComparison.OrdinalIgnoreCase) >= 0;
            int mn = 0, mx = 0, mc = 0;
            for (int i = 0; i < list.Count; i++)
                for (int j = i + 1; j < list.Count; j++)
                {
                    var a = list[i]; var b = list[j];
                    if (Math.Abs(a.X - b.X) < 1e-6 && Math.Abs(a.Y - b.Y) < 1e-6 && Math.Abs(a.Z - b.Z) < 1e-6)
                    { dupPairs++; continue; } // duplicate anchor: overlaps under all hypotheses
                    ovPairs++;
                    bool oMin = OverlapsUnder(a, b, "min");
                    bool oMax = OverlapsUnder(a, b, "max");
                    bool oCen = OverlapsUnder(a, b, "center");
                    if (oMin) mn++;
                    if (oMax) mx++;
                    if (oCen) mc++;
                    if (oMin || oMax || oCen)
                    {
                        double s1 = Math.Min(a.Size.Value, b.Size.Value);
                        double s2 = Math.Max(a.Size.Value, b.Size.Value);
                        string key = $"{s1:G}+{s2:G}";
                        ovSizePairs[key] = ovSizePairs.TryGetValue(key, out int n) ? n + 1 : 1;
                        if (!debris)
                        {
                            if (!ovSamples.TryGetValue(key, out var sl)) { sl = new List<string>(); ovSamples[key] = sl; }
                            if (sl.Count < 3)
                            {
                                string la = cubeLabel.TryGetValue(a.Guid ?? "", out var lta) ? lta : Trunc(a.Name, 24);
                                string lb = cubeLabel.TryGetValue(b.Guid ?? "", out var ltb) ? ltb : Trunc(b.Name, 24);
                                sl.Add($"grid {grp.Key} [{Trunc(gname, 26)}] {la} ({a.Size.Value} m) @ ({a.X:F3}, {a.Y:F3}, {a.Z:F3}) vs {lb} ({b.Size.Value} m) @ ({b.X:F3}, {b.Y:F3}, {b.Z:F3})  ov: min={oMin} max={oMax} cen={oCen}");
                            }
                        }
                    }
                }
            ovMin += mn; ovMax += mx; ovCenter += mc;
            if (!debris) { ovMinND += mn; ovMaxND += mx; ovCenterND += mc; }
            if (mn + mx + mc > 0) offenders.Add((grp.Key, gname, list.Count, mn, mx, mc));
        }
        Console.WriteLine("--- overlap consistency test (pure cubes, all pairs within each grid) ---");
        Console.WriteLine($"  pairs checked: {ovPairs}  (coincident/duplicate anchors skipped: {dupPairs})");
        Console.WriteLine($"  all grids:         min-corner {ovMin}   max-corner {ovMax}   center {ovCenter}");
        Console.WriteLine($"  non-debris grids:  min-corner {ovMinND}   max-corner {ovMaxND}   center {ovCenterND}");
        if (ovSizePairs.Count > 0)
        {
            Console.WriteLine("  overlap pairs by size combination (>=1 hypothesis):");
            foreach (var kv in ovSizePairs.OrderByDescending(k => k.Value))
                Console.WriteLine($"    {kv.Key} m: {kv.Value} pairs");
        }
        Console.WriteLine("  (a valid save has 0 intersections under the true convention)");
        if (offenders.Count > 0)
        {
            Console.WriteLine($"  grids with >=1 overlap: {offenders.Count}; top offenders (grid [name] pieces min/max/center):");
            var ordered = offenders.OrderByDescending(o => o.Min + o.Max + o.Center).ToList();
            foreach (var off in ordered.Take(15))
                Console.WriteLine($"    grid {off.Grid} [{Trunc(off.Name, 30)}] pieces {off.N}: min {off.Min}, max {off.Max}, center {off.Center}");

            // per-size-combination sample pairs (non-debris) so we can see the offsets behind each class
            Console.WriteLine("  sample overlapping pairs per size combination (non-debris, up to 3 each):");
            foreach (var kv in ovSamples.OrderBy(k => k.Key))
                foreach (var s in kv.Value)
                    Console.WriteLine($"    [{kv.Key} m] {s}");
        }
        Console.WriteLine();

        // verdict on the clean (non-debris) data
        int ovLo = Math.Min(ovMinND, Math.Min(ovMaxND, ovCenterND));
        if (ovLo == 0)
        {
            string ovWinner = ovMinND == 0 ? "min-corner anchor" : ovMaxND == 0 ? "max-corner anchor" : "center anchor";
            int ties = (ovMinND == 0 ? 1 : 0) + (ovMaxND == 0 ? 1 : 0) + (ovCenterND == 0 ? 1 : 0);
            if (ties == 1)
                Console.WriteLine($"verdict (overlap test): {ovWinner} - the only convention with zero intersections in clean grids.");
            else
                Console.WriteLine($"verdict (overlap test): inconclusive - {ties} conventions show zero intersections; sizes too sparse to separate.");
        }
        else
        {
            Console.WriteLine($"verdict (overlap test): clean grids still show intersections ({ovMinND}/{ovMaxND}/{ovCenterND}) - check size table or extent model; see offenders above.");
        }
        return 0;
    }

    /// <summary>Do two known-size pieces intersect under the given anchor hypothesis?</summary>
    private static bool OverlapsUnder(AnchorPiece a, AnchorPiece b, string mode)
    {
        double sA = a.Size.Value, sB = b.Size.Value;
        return AxisOverlap(a.X, sA, b.X, sB, mode)
            && AxisOverlap(a.Y, sA, b.Y, sB, mode)
            && AxisOverlap(a.Z, sA, b.Z, sB, mode);
    }

    private static bool AxisOverlap(double ca, double sa, double cb, double sb, string mode)
    {
        double loA, hiA, loB, hiB;
        switch (mode)
        {
            case "min": loA = ca; hiA = ca + sa; loB = cb; hiB = cb + sb; break;
            case "max": loA = ca - sa; hiA = ca; loB = cb - sb; hiB = cb; break;
            default: loA = ca - sa / 2; hiA = ca + sa / 2; loB = cb - sb / 2; hiB = cb + sb / 2; break;
        }
        // strict interior overlap; face-touching does not count
        return loA < hiB - 1e-6 && loB < hiA - 1e-6;
    }

    private static double CoordOf(AnchorPiece p, int axis) => axis == 0 ? p.X : axis == 1 ? p.Y : p.Z;

    /// <summary>True when the rotation string "Name(x, y, z, w)" (F3) is identity.
    /// An empty string means no orientation field was found - treat as identity.</summary>
    private static bool IsIdentityRot(string rot)
    {
        if (string.IsNullOrWhiteSpace(rot)) return true;
        int p = rot.IndexOf('(');
        if (p < 0) return false;
        var parts = rot.Substring(p + 1).TrimEnd(')').Split(',');
        if (parts.Length != 4) return false;
        double[] q = new double[4];
        for (int i = 0; i < 4; i++)
            if (!double.TryParse(parts[i].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out q[i]))
                return false;
        return Math.Abs(q[0]) < 1e-6 && Math.Abs(q[1]) < 1e-6 && Math.Abs(q[2]) < 1e-6 && Math.Abs(q[3]) > 0.999;
    }

    private sealed class AnchorPiece
    {
        public int Grid;
        public string GridName;
        public int Frame;
        public int Depth;        // hierarchy depth: 1 = direct child of grid root
        public string Kind;      // "block" | "subgrid"
        public string Name;
        public string Guid;      // composite definition GUID
        public double? Size;     // null = no size-suffixed entry in BlockSizes table
        public double X, Y, Z;
        public bool RotIdentity;
    }

    private sealed class BboxRow
    {
        public int Depth;
        public string Kind;
        public string Name;
        public double X, Y, Z;
        public string Rot;
        public string Guid;    // composite definition GUID (blocks only; null for subgrids)
        public double? Size;   // physical size in meters from BlockSizes; null = unknown
    }

    // Grid lookup shared with the GUI viewer (issue #32): index match, then
    // exact case-insensitive name, then case-insensitive substring.
    private static GridInfo ResolveGridLocal(List<GridInfo> grids, string nameOrIndex)
        => ResolveGrid(grids, nameOrIndex);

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

    // TryFindPosition / TryReadXYZ moved to SaveEngine (shared with the
    // issue-17 box walker); they resolve here via `using static`.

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

    // issue #17: orientation helpers (TryReadGridOrientation, RotateByQuat) moved to
    // Core\SaveEngine.cs so the GUI shares them; callers here resolve them via `using static`.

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

        // issue #5: the save name ALSO lives inside sessioncomponents.vrb
        // (GameSaveInfoSessionObjectBuilder.SaveName). Patch it so the clone's
        // internal name matches the new folder / display name.
        string sessPath = Path.Combine(destDir, "sessioncomponents.vrb");
        if (File.Exists(sessPath))
        {
            Console.WriteLine($"Patching internal save name in sessioncomponents.vrb -> '{newName}'");
            int patched = SaveEngine.PatchSessionSaveName(sessPath, newName);
            if (patched < 0)
            {
                Console.Error.WriteLine("failed to patch the internal save name; the clone would still show the old name in-game.");
                return 2;
            }
            if (patched == 0)
                Console.WriteLine("note: no internal save-name carrier found in sessioncomponents.vrb; skipped.");
        }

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
  SE2SaveEditor.exe blueprints <list|show> [name]
  SE2SaveEditor.exe <diagnosticMode> <path>

SAVE
  <saveName|path>  A save-folder name under %APPDATA%\SpaceEngineers2\AppData\SaveGames,
                   or a full path to a save folder (needs savegame.vrb or autosave slots).
                   Example: "Quick Start Survival"

EDIT COMMANDS (modify only the target file; a backup is taken first)
  subsaves                   List every sub-save target: current master, autosave slots, backups.
  grids                      List grids (diagnostic): name | owner | player | position | blocks | projected | PCU | power | ore-det | drills | damaged | distance.
  blocks                     Per-block breakdown of one grid: --grid <index|name> [--fields]. Read-only.
                             Summary line includes the count of blocks not at a perfect state.
  bbox                       Research probe (issue #17): dump a grid's absolute Position and every
                             block/subgrid entity's grid-relative transform (ChildTransform), then
                             compute the local bounding box. --grid <index|name>. Read-only.
  models                     Issue #33 probe: resolve each block definition to its baked model and
                             report mesh/armor/miss counts plus LOD triangle totals (the geometry the
                             3D viewer would draw). --grid <index|name>. Read-only.
  prepare-textures           Issue #43 part 2 prepare step: resolve each block material's DDS
                             textures and copy them into a local cache (%LOCALAPPDATA%\SE2SaveEditor
                             \texture-cache) for the 3D viewer's renderer. --grid <index|name>.
                             Read-only on the save; writes only to the cache directory.
  anchor                     Research probe (issue #17): determine empirically whether block anchors
                             sit at a volume corner or the center. Scans grids (default: all, or
                             --grid <index|name>), groups known-size identity-rotated blocks sharing
                             two local coordinates per grid frame, and votes on the anchor delta of
                             adjacent mixed-size pairs. Read-only.
  delete                     Delete selected grids and their child entities.
  move                       Move selected grids (rotation preserved), or the player with --player.
  power-off                  Turn off selected grids (IsTurnedOn=false).
  detectors-off              Disable ore detectors on selected grids (sets the detector's
                             Broadcast/Enabled flag to false; block power is not changed).
  fix-grid                   Issue #4: heal the selected grids back to a perfect/healthy state.
                             Every damaged fracture's Integrity is restored to 1 and
                             HealthIntegrity is set to 1. Only player-owned grids are touched;
                             a post-write re-read proves DamagedBlocks == 0. Selection via
                             --name / --id / --all, like move/power-off.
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
   projected-inspect [grid]   Issue #4 investigation: dump the structure of a grid's projection
                             sources (detached bundles holding projected blocks) and one welded
                             block child for comparison. --grid <index|name>, else first grid with
                             projected blocks. Read-only.

BLUEPRINT COMMANDS (issue #37) - operate on %APPDATA%\SpaceEngineers2\AppData\Blueprints
  blueprints list           List all blueprints: name | blocks | PCU | updated | UGC | grid file.
  blueprints show <name>    Details + per-grid geometry: position, blocks, PCU, local box, center,
                            orientation, distance from the paste origin. --grid <index|name>
                            limits to one grid. <name> = folder name, title, or a path to the
                            folder / grid.json.vrb. Read-only.
  blueprints reanchor <name|path>
                            Shift a grid so its anchor point lands on the grid origin (0,0,0) -
                            fixes the paste offset from issue #28. --mode center (default, bbox
                            center) | cockpit (first cockpit block's center) | point (--at x,y,z,
                            grid-local meters) | block (--block <index>, 0-based direct-child
                            block). --grid <index|name> picks the grid (default: first grid).
                            Other grids shift by the same world vector (rigid formation).
                            --dry-run reports without writing. Writes go to grid.json.vrb with
                            a .backups copy + re-read verification; UGC blueprints refused.
  blueprints replace-thrusters <name|path> [--to hydrogen|ion|atmospheric] [--dry-run]
                            Swap thrusters to the equivalent size in another family. Pairs:
                            1.0 m Ion/Atm, 2.5 m Hydro/Atmo, 5.0 m Ion/Atm, 7.5 m Hydro/Ion.
                            Without --to: auto-swap each thruster to the OTHER family offering
                            the same size. With --to: convert everything to that family where the
                            size exists. Sizes unique to one family (0.5, 1.5, 2.0, 10.0 m) are
                            reported and skipped. PCU delta is reported. Same backup + verify
                            discipline; UGC blueprints refused. Definition-GUID swaps should be
                            confirmed in game after conversion.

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
                            Colliding fan slots are skipped; the first free slot is used.
  --to <x,y,z>               Move grids to this exact world position (meters).
                            A destination that would overlap another grid is refused.
  --player                   With 'move': move the player character entity itself
                            (CompositeCharacterServer) instead of grids. Requires --to.
                            Every grid is verified unchanged before the file is replaced.

  Move checks every destination against the world-space boxes (position + rotation +
  extent) of all other grids: --dry-run prints [collision] warnings, a real move
  refuses colliding placements and writes nothing when every placement collided.

OTHER OPTIONS
  --dry-run                  Print what would change; write nothing.
  --grid <index|name>        Grid for the 'blocks', 'bbox', 'export', 'models', 'prepare-textures' and 'anchor' commands (index from 'grids', or exact name).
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
  grids <dir>                Grid table (name | owner | position | blocks | projected | power | ore-det | drills | dist).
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

