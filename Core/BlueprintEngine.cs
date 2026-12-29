#nullable disable
using System.Globalization;
using System.Text.Json;
using Keen.VRage.Core.Game.Systems;

namespace SE2SaveEditor.Core;

// ============================================================================
// BlueprintEngine - offline reader for SE2 blueprints (issue #37, recon #28).
//
// Blueprints live in %APPDATA%\SpaceEngineers2\AppData\Blueprints\<Name>\:
//   .container-info   JSON metadata (ContainerInfo<BlueprintMetadata>)
//   grid.json.vrb     VR3B EntityBundle (binary, despite the name)
//   snapshot.vrb      EOBUpdateContext cache (not read here)
//   icon.png          icon
//   <timestamp>.jpg   screenshots
//
// This stage is READ-ONLY: listing + metadata + per-grid geometry description.
// grid.json.vrb parses with SaveEngine.DeserializeBundleFile - the same
// serializer stack as savegame.vrb. Write operations (re-anchor, thruster
// replacer) come in later stages via SaveEngine.WriteBundleFile with backup +
// round-trip verification; UGC-subscribed blueprints (IsSubscribed) are refused.
// ============================================================================

/// <summary>One blueprint folder as the CLI/GUI list it. Pure types only.</summary>
public sealed class BlueprintInfo
{
    /// <summary>Folder name, trimmed (folder names can carry trailing spaces).</summary>
    public string Name = "?";
    /// <summary>Raw folder name (may contain trailing spaces).</summary>
    public string FolderName;
    /// <summary>Absolute path of the blueprint folder.</summary>
    public string Path;
    /// <summary>Title from .container-info; falls back to the folder name.</summary>
    public string Title;
    /// <summary>Block count from .container-info; 0 when unknown.</summary>
    public int BlockCount;
    /// <summary>PCU from .container-info; 0 when unknown.</summary>
    public int Pcu;
    public DateTime? UpdatedAt;
    public DateTime? CreatedAt;
    /// <summary>True for UGC/Workshop-subscribed blueprints - editing is refused for these.</summary>
    public bool IsSubscribed;
    public bool HasContainerInfo;
    public bool HasGridFile;
    /// <summary>Path to grid.json.vrb; null when the file is missing.</summary>
    public string GridFile;
    /// <summary>Path to icon.png; null when missing.</summary>
    public string IconPath;
}

/// <summary>Per-grid summary of a blueprint bundle, for 'blueprints show'. Pure types only.</summary>
public sealed class BlueprintGridRow
{
    public int Index;
    public string Name = "?";
    public WorldPos? Position;
    public int Blocks;
    public int Pcu;
    /// <summary>True when the grid-local extent box could be computed.</summary>
    public bool HasBox;
    public double LoX, LoY, LoZ, HiX, HiY, HiZ;
    public bool HasOrientation;
    public double Qx, Qy, Qz, Qw;
    /// <summary>Distance from the grid origin (0,0,0) to the box center, in meters.
    /// This is the paste-anchor offset: the bigger it is, the more the ship lands
    /// away from the aim point when the blueprint is pasted (issue #28).</summary>
    public double OriginOffset;
}

public static class BlueprintEngine
{
    public static string BlueprintsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SpaceEngineers2", "AppData", "Blueprints");

    /// <summary>All blueprint folders with at least a .container-info or grid.json.vrb.
    /// Newest first (by LastEdited/UpdatedAt); folders without a usable date sort last.</summary>
    public static List<BlueprintInfo> ListBlueprints()
    {
        var result = new List<BlueprintInfo>();
        var root = BlueprintsRoot;
        if (!Directory.Exists(root)) return result;

        foreach (var dir in Directory.GetDirectories(root))
        {
            var info = ReadInfo(dir);
            if (info != null) result.Add(info);
        }

        return result
            .OrderByDescending(b => b.UpdatedAt ?? DateTime.MinValue)
            .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Resolve a blueprint by folder name (trimmed, case-insensitive), by title,
    /// or by a path (folder or grid.json.vrb inside it). Null when nothing matches.</summary>
    public static BlueprintInfo FindBlueprint(string nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath)) return null;

        if (Path.IsPathRooted(nameOrPath))
        {
            string dir = nameOrPath.EndsWith(".vrb", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(nameOrPath)
                : nameOrPath;
            if (Directory.Exists(dir) &&
                (File.Exists(Path.Combine(dir, "grid.json.vrb")) || File.Exists(Path.Combine(dir, ".container-info"))))
                return ReadInfo(dir);
            return null;
        }

        string want = nameOrPath.Trim();
        var all = ListBlueprints();
        var match = all.FirstOrDefault(b => string.Equals(b.FolderName.Trim(), want, StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;
        match = all.FirstOrDefault(b => string.Equals(b.Title, want, StringComparison.OrdinalIgnoreCase));
        return match;
    }

    /// <summary>Parse grid.json.vrb into an EntityBundle. Throws when the file is missing.</summary>
    public static EntityBundle LoadBundle(BlueprintInfo bp)
    {
        if (bp == null) throw new ArgumentException("blueprint not found");
        if (!bp.HasGridFile)
            throw new FileNotFoundException($"blueprint '{bp.Name}' has no grid.json.vrb", bp.Path);
        return SaveEngine.DeserializeBundleFile(bp.GridFile);
    }

    /// <summary>Per-grid summary of a blueprint bundle (position, blocks, PCU, local box,
    /// orientation, distance from the paste origin).</summary>
    public static List<BlueprintGridRow> DescribeGrids(EntityBundle bundle)
    {
        var rows = new List<BlueprintGridRow>();
        foreach (var g in SaveEngine.EnumerateGrids(bundle))
        {
            var row = new BlueprintGridRow
            {
                Index = g.Index,
                Name = g.Name ?? "?",
                Position = g.Position,
                Blocks = g.Blocks,
                Pcu = g.Pcu,
            };

            if (SaveEngine.TryComputeGridLocalBox(g.Eob,
                    out double loX, out double loY, out double loZ,
                    out double hiX, out double hiY, out double hiZ,
                    out _, out _, out _))
            {
                row.HasBox = true;
                row.LoX = loX; row.LoY = loY; row.LoZ = loZ;
                row.HiX = hiX; row.HiY = hiY; row.HiZ = hiZ;
                double cx = (loX + hiX) / 2, cy = (loY + hiY) / 2, cz = (loZ + hiZ) / 2;
                row.OriginOffset = Math.Sqrt(cx * cx + cy * cy + cz * cz);
            }

            if (SaveEngine.TryReadGridOrientation(g.Eob, out double qx, out double qy, out double qz, out double qw))
            {
                row.HasOrientation = true;
                row.Qx = qx; row.Qy = qy; row.Qz = qz; row.Qw = qw;
            }

            rows.Add(row);
        }
        return rows;
    }

    /// <summary>Describe every grid of a blueprint, loading it from disk.
    /// Convenience for callers that have no bundle (e.g. the GUI). Distinct name so
    /// GUI callers never bind the EntityBundle overloads - that would need a game
    /// assembly reference (CS0012) the GUI deliberately does not have.</summary>
    public static List<BlueprintGridRow> DescribeBlueprintGrids(BlueprintInfo bp) => DescribeGrids(LoadBundle(bp));

    /// <summary>Viewer-ready geometry for one grid of a blueprint bundle (issue #32's
    /// GridGeometryBundle). Mirrors SaveEngine.LoadGridGeometry minus save-specific
    /// player fields: blueprints have no player identity, so IsPlayer is false.</summary>
    public static GridGeometryBundle LoadGridGeometry(EntityBundle bundle, string nameOrIndex)
    {
        var grids = SaveEngine.EnumerateGrids(bundle);
        var g = SaveEngine.ResolveGrid(grids, nameOrIndex);
        if (g == null)
            return new GridGeometryBundle { Ok = false, Error = $"no grid matched '{nameOrIndex}' (use a grid index or exact name; see 'blueprints show')" };

        var geo = new GridGeometryBundle
        {
            Ok = true,
            GridName = g.Name ?? "?",
            GridIndex = g.Index,
            Owner = g.Owner ?? "?",
            IsPlayer = false,
            Position = g.Position ?? new WorldPos(0, 0, 0),
        };

        if (!SaveEngine.TryReadGridOrientation(g.Eob, out double qx, out double qy, out double qz, out double qw))
        {
            qx = 0; qy = 0; qz = 0; qw = 1;
            geo.HasOrientation = false;
        }
        else
        {
            geo.Qx = qx; geo.Qy = qy; geo.Qz = qz; geo.Qw = qw;
            geo.HasOrientation = true;
        }

        if (!SaveEngine.TryCollectGridGeometry(g.Eob, out var blocks, out int unknownSizeCount, out int unreadableCount))
            return new GridGeometryBundle { Ok = false, Error = $"no blocks found in grid '{nameOrIndex}'" };

        geo.Blocks = blocks;
        geo.UnknownSizeCount = unknownSizeCount;
        geo.UnreadableCount = unreadableCount;

        if (SaveEngine.TryComputeGridLocalBox(g.Eob, out double loX, out double loY, out double loZ,
                out double hiX, out double hiY, out double hiZ, out _, out _, out _))
        {
            geo.HasBox = true;
            geo.LoX = loX; geo.LoY = loY; geo.LoZ = loZ;
            geo.HiX = hiX; geo.HiY = hiY; geo.HiZ = hiZ;
        }
        return geo;
    }

    /// <summary>Viewer-ready geometry for one grid of a blueprint, loading it from
    /// disk. Convenience for callers that have no bundle (e.g. the GUI) - see
    /// DescribeBlueprintGrids for why this has a distinct name.</summary>
    public static GridGeometryBundle LoadBlueprintGridGeometry(BlueprintInfo bp, int gridIndex) =>
        LoadGridGeometry(LoadBundle(bp), gridIndex.ToString(CultureInfo.InvariantCulture));

    // ------------------------------------------------------------------------
    // internals
    // ------------------------------------------------------------------------

    private static BlueprintInfo ReadInfo(string dir)
    {
        var info = new BlueprintInfo
        {
            FolderName = Path.GetFileName(dir),
            Name = Path.GetFileName(dir).Trim(),
            Path = dir,
            Title = Path.GetFileName(dir).Trim(),
        };

        string gridFile = Path.Combine(dir, "grid.json.vrb");
        info.HasGridFile = File.Exists(gridFile);
        info.GridFile = info.HasGridFile ? gridFile : null;

        string icon = Path.Combine(dir, "icon.png");
        info.IconPath = File.Exists(icon) ? icon : null;

        string containerInfo = Path.Combine(dir, ".container-info");
        if (File.Exists(containerInfo))
        {
            info.HasContainerInfo = true;
            ParseContainerInfo(containerInfo, info);
        }

        // Skip folders that carry neither real content (e.g. stray cloud placeholders).
        if (!info.HasContainerInfo && !info.HasGridFile) return null;
        return info;
    }

    private static void ParseContainerInfo(string path, BlueprintInfo info)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("$Value", out var value)) return;
            if (!value.TryGetProperty("Meta", out var meta)) return;

            if (meta.TryGetProperty("BaseMetadata", out var bm))
            {
                if (bm.TryGetProperty("Title", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    string title = t.GetString();
                    if (!string.IsNullOrWhiteSpace(title)) info.Title = title.Trim();
                }
                if (bm.TryGetProperty("IsSubscribed", out var sub) && sub.ValueKind == JsonValueKind.True)
                    info.IsSubscribed = true;
                info.CreatedAt = ReadDate(bm, "CreatedAt");
                info.UpdatedAt = ReadDate(bm, "UpdatedAt");
            }

            var lastEdited = ReadDate(meta, "LastEdited");
            if (lastEdited.HasValue) info.UpdatedAt = lastEdited;

            if (meta.TryGetProperty("BlockCount", out var bc) && bc.ValueKind == JsonValueKind.Number)
                info.BlockCount = bc.GetInt32();
            if (meta.TryGetProperty("PCU", out var pcu) && pcu.ValueKind == JsonValueKind.Number)
                info.Pcu = pcu.GetInt32();
        }
        catch
        {
            // Malformed or unexpected metadata: leave defaults (folder name, zero counts).
        }
    }

    private static DateTime? ReadDate(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var el) || el.ValueKind != JsonValueKind.String) return null;
        string s = el.GetString();
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (DateTimeOffset.TryParse(s, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dto))
            return dto.LocalDateTime;
        return null;
    }
}