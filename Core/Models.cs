using System.Reflection;

using Keen.VRage.DCS.ObjectBuilders;

namespace SE2SaveEditor.Core;

// ============================================================================
// Shared data types.
//   * GridRow / GridListView are the GUI-facing DTOs (pure types; no game DLLs).
//   * WorldPos / Options / GridInfo / OfflineDefinitionContext are the engine's
//     internal models (GridInfo carries game-DLL references, so it stays Core-side).
// ============================================================================
public readonly record struct WorldPos(double X, double Y, double Z)
{
    public double DistanceTo(WorldPos o)
    {
        double dx = X - o.X, dy = Y - o.Y, dz = Z - o.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}

public sealed class Options
{
    public List<string> Names = new();
    public List<string> Ids = new();
    public double? BeyondKm;
    public int? BelowBlocks;
    public bool BelowPcuAlias;
    public double? NearPlayerM;
    public WorldPos? To;
    /// <summary>'move --player': move the player character entity itself (CompositeCharacterServer)
    /// instead of grids. Requires --to. See SaveEngine.CmdMovePlayer.</summary>
    public bool Player;
    public bool All;
    public bool DryRun;
    public bool Debris;
    /// <summary>Debris cut-off in PCU (from --debris-pcu). Null => PcuTable.DefaultDebrisThreshold. Must be &lt; 100.</summary>
    public int? DebrisPcu;
    public string GameDir;
    /// <summary>Target grid for the 'blocks' command: exact grid name (case-insensitive, substring
    /// fallback) or the index shown by 'grids'.</summary>
    public string Grid;
    /// <summary>'blocks --fields': dump block component type names and their fields/properties.</summary>
    public bool Fields;
    /// <summary>Explicit target .vrb file (an autosave slot or a backup picked in the GUI,
    /// or resolved from the CLI --subsave). Null/empty => the save's current savegame.vrb.</summary>
    public string MasterFile;
    /// <summary>Raw --subsave value from the CLI (slot number, 'master', a file name, or a path).
    /// Resolved to MasterFile in Main once the save folder is known. Null when not given.</summary>
    public string SubsaveArg;
}

public sealed class GridInfo
{
    public EntityObjectBuilder Eob;
    public object GridOb;
    public string Name = "?";
    public string Id = "?";
    public string Owner = "?";
    public WorldPos? Position;
    public int Blocks;
    /// <summary>Real PCU: sum of the grid's block definition PCUs (default 1 for unknown). Computed by SaveEngine.SumGridPcu.</summary>
    public int Pcu;
    public bool? Powered;
    public bool HasOreDetector;
    /// <summary>Drill block count: child entities whose composite GUID resolves to a drill name. Computed by EnumerateGrids.</summary>
    public int Drills;
    /// <summary>Grid health (issue #3): number of blocks NOT at a perfect state - any fracture with
    /// Integrity &lt; 1 (damaged or destroyed) on the block's BreakableBlockObjectBuilder. Includes
    /// subgrid content, mirroring Blocks/PCU. Computed by EnumerateGrids.</summary>
    public int DamagedBlocks;
    /// <summary>Projected (unwelded) block count for this grid (issue #21): blocks stored in the
    /// grid's projection-source detached bundle(s), not among the grid's welded children. Computed
    /// by EnumerateGrids via AttachProjectedBlockCounts; 0 when the bundle lacks projection data.</summary>
    public int ProjectedBlocks;
    public int Index;
    /// <summary>The int entity id the game uses for cross-file references (sessioncomponents.vrb,
    /// missions, procedural generation). Resolved from the read context's entity-proxy map during
    /// deserialization; -1 when unavailable. Used by the session-reference guard (issue #6).</summary>
    public int EntityId = -1;
}

/// <summary>
/// Offline definition resolver: concrete definition types get placeholder instances
/// (cached per GUID+type so a base-type lookup never shadows a derived-type one);
/// abstract/unresolvable ones report "not found" so the serializer records them via UnknownDefinitionReferencesContext.
/// </summary>
public sealed class OfflineDefinitionContext : Keen.VRage.Library.Definitions.DefinitionSerializationContext
{
    private readonly Dictionary<(Guid, Type), Keen.VRage.Library.Definitions.Definition> _cache = new();

    public override bool TryLocateDefinition(Guid id, Type hintType, out Keen.VRage.Library.Definitions.Definition definition)
    {
        if (hintType != null && !hintType.IsAbstract && !hintType.IsInterface && !hintType.IsGenericTypeDefinition)
        {
            if (_cache.TryGetValue((id, hintType), out definition)) return true;
            try
            {
                var d = Keen.VRage.Library.Utils.FastActivator.Instance.Create<Keen.VRage.Library.Definitions.Definition>(hintType);
                typeof(Keen.VRage.Library.Definitions.Definition)
                    .GetMethod("SetGuid", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(d, new object[] { id });
                _cache[(id, hintType)] = d;
                definition = d;
                return true;
            }
            catch
            {
                // fall through
            }
        }
        // No usable hint: reuse any instance already cached for this GUID.
        foreach (var kv in _cache)
            if (kv.Key.Item1 == id) { definition = kv.Value; return true; }
        definition = null;
        return false;
    }
}


// ============================================================================
// GUI-facing DTOs (pure types - safe for the GUI to reference without game DLLs)
// ============================================================================

/// <summary>One grid row as the GUI displays it. No game-DLL types.</summary>
public sealed class GridRow
{
    public int Index;
    public string Name = "?";
    public string Owner = "?";
    public bool IsPlayer;
    public WorldPos? Position;
    public int Blocks;
    public int Pcu;
    public bool? Powered;
    public bool HasOreDetector;
    public int Drills;
    /// <summary>Blocks not at a perfect state (issue #3); mirrors GridInfo.DamagedBlocks.</summary>
    public int DamagedBlocks;
    /// <summary>Projected (unwelded) block count; mirrors GridInfo.ProjectedBlocks (issue #21).</summary>
    public int ProjectedBlocks;
    /// <summary>Distance from the player position in meters; null if the grid or player position is unknown.</summary>
    public double? Distance;
}

/// <summary>Per-block geometry for the 3D viewer (grid-local anchor + size).</summary>
public sealed class BlockGeometry
{
    public double X, Y, Z;
    public double Size;
    public string Guid = "?";
    /// <summary>Per-block orientation relative to the grid frame (issue #33): the block's
    /// ChildTransform quaternion. False when unreadable - treat as identity. Extracted block
    /// models are rotated by this; box rendering ignores it (boxes stay axis-aligned in the
    /// grid frame, matching grid-viewer.html).</summary>
    public bool HasOrientation;
    public double Qx, Qy, Qz, Qw;
}

/// <summary>Grid geometry bundle for the export CLI and the GUI 3D viewer (issue #32): world transform + per-block data.</summary>
public sealed class GridGeometryBundle
{
    public bool Ok;
    public string Error;
    public string GridName = "?";
    public int GridIndex;
    public string Owner = "?";
    public bool IsPlayer;
    public WorldPos Position;
    public double Qx, Qy, Qz, Qw;
    public bool HasOrientation;
    public List<BlockGeometry> Blocks = new();
    public int UnknownSizeCount;
    public int UnreadableCount;
    /// <summary>True when the grid's local extent box could be computed (TryComputeGridLocalBox).</summary>
    public bool HasBox;
    public double LoX, LoY, LoZ, HiX, HiY, HiZ;
    public WorldPos? PlayerPos;
}

/// <summary>One LOD of an extracted block model (issue #33): a triangle soup in model-local
/// space (meters). Baked .vrm meshes are re-centered on their bounding-box center; reconstructed
/// armor silhouettes (issue #43) keep the model origin at the block-cell center. Pure data -
/// the GUI renders it without touching game DLLs.</summary>
public sealed class BlockModelMesh
{
    public double[] Positions = Array.Empty<double>();   // xyz triples, length 3*vertexCount
    public int[] Indices = Array.Empty<int>();           // triangle list, length must be a multiple of 3
    public double Radius;                               // bounding-sphere radius from the origin
}

/// <summary>Extracted geometry for one block definition (issue #33). HasMesh=false means the
/// definition carries no mesh - either unknown, or a pure-cuboid armor block whose box fallback
/// is already exact (issue #43 reconstructs every other armor silhouette). The viewer falls back
/// to its box when HasMesh=false. Lods[0] is the finest level; higher indices are coarser
/// distance tiers.</summary>
public sealed class BlockModel
{
    public string Guid = "?";
    public bool HasMesh;
    public string SourceFile = "";   // model file name, for diagnostics
    public List<BlockModelMesh> Lods = new();
    /// <summary>Material GUIDs referenced by the baked .vrm mesh (issue #43 part 2): the
    /// de-duplicated values of ModelData.MaterialAssignments. Empty for armor / unresolved
    /// models. The texture layer resolves each to its PBR material def + DDS textures.</summary>
    public List<string> MaterialGuids = new();
}

/// <summary>The DDS textures one mesh material references (issue #43 part 2). Each channel is a
/// texture GUID plus the resolved absolute DDS path (empty when absent or unresolved). Pure data -
/// the renderer binds these without touching game DLLs.</summary>
public sealed class BlockMaterialTextures
{
    public string MaterialGuid = "";        // PBR material definition GUID
    public string SourceDef = "";           // PBR .def file name, for diagnostics
    public string ColorMetalGuid = "";      // albedo + metallic texture GUID
    public string ColorMetalPath = "";      // albedo + metallic DDS path
    public string NormalRoughnessGuid = ""; // normal + roughness texture GUID
    public string NormalRoughnessPath = ""; // normal + roughness DDS path
    public string ExtensionsGuid = "";      // detail / overlay texture GUID
    public string ExtensionsPath = "";      // detail / overlay DDS path
}

/// <summary>One grid's collision-box inputs (issue #34): position, orientation and
/// local extent box - everything needed to build the grid's oriented bounding box,
/// with no game-DLL types. Produced by SaveEngine.LoadGridBoxes for the move
/// preview; the GUI turns rows into OBBs via OBB.FromLocalBox.</summary>
public sealed class GridBoxRow
{
    public int Index;
    public string Name = "?";
    /// <summary>False when the grid entity carries no world position (box then unplaceable).</summary>
    public bool HasPosition;
    public WorldPos Position;
    public bool HasOrientation;
    public double Qx, Qy, Qz, Qw;
    /// <summary>False when no readable direct blocks contributed an extent box.</summary>
    public bool HasBox;
    public double LoX, LoY, LoZ, HiX, HiY, HiZ;
}

/// <summary>All grids' collision boxes in a save (issue #34), for the move preview.
/// Pure data - no console output. excludeIndex drops one grid (the one being
/// previewed/moved, which must never count as its own obstacle).</summary>
public sealed class GridBoxesView
{
    public bool Ok;
    public string Error;
    public WorldPos? PlayerPos;
    public List<GridBoxRow> Rows = new();
}

/// <summary>Result of listing a save's grids for the GUI.</summary>
public sealed class GridListView
{
    public bool Ok;
    public string Error;
    public string PlayerOwner;
    public string How;
    public WorldPos? PlayerPos;
    public List<GridRow> Rows = new();
}

/// <summary>One block-type aggregation inside a grid: contents-window row / 'blocks' command row.</summary>
public sealed class BlockAggRow
{
    public string BlockType = "?";
    public int Qty;
    /// <summary>PCU per unit from the composite table (1 for unknown block-like entities).</summary>
    public int PcuPerUnit;
    public int TotalPcu;
    public int PoweredOn;
    public int PoweredOff;
    public int PoweredUnknown;
}

/// <summary>Block-type breakdown of a single grid, for the GUI contents window and the 'blocks' CLI command.</summary>
public sealed class GridBlocksView
{
    public bool Ok;
    public string Error;
    public string GridName = "?";
    public string Owner = "?";
    public bool IsPlayer;
    public int Blocks;
    public int Pcu;
    public bool? Powered;
    /// <summary>Child entities that are themselves grids (subgrids); listed separately, not block-counted.</summary>
    public int Subgrids;
    /// <summary>Blocks not at a perfect state within this grid (issue #3), subgrid content included.</summary>
    public int DamagedBlocks;
    public List<BlockAggRow> Rows = new();
}

/// <summary>One selectable edit target inside a save folder (GUI sub-save picker):
/// the current master savegame.vrb, an autosave slot, or a backup.
/// Path == "" means "the current master".</summary>
public sealed class SubsaveRow
{
    public string Label = "?";
    /// <summary>Full path to the target .vrb; "" => the save's current savegame.vrb.</summary>
    public string Path = "";
    /// <summary>True for the current master row.</summary>
    public bool IsCurrent;
    public long Bytes;
    public DateTime Modified;
}
