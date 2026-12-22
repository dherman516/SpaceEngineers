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
    public bool All;
    public bool DryRun;
    public bool Debris;
    /// <summary>Debris cut-off in PCU (from --debris-pcu). Null => PcuTable.DefaultDebrisThreshold. Must be &lt; 100.</summary>
    public int? DebrisPcu;
    public string GameDir;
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
    public int Index;
}

/// <summary>
/// Offline definition resolver: concrete definition types get placeholder instances (cached 1:1 by GUID);
/// abstract/unresolvable ones report "not found" so the serializer records them via UnknownDefinitionReferencesContext.
/// </summary>
public sealed class OfflineDefinitionContext : Keen.VRage.Library.Definitions.DefinitionSerializationContext
{
    private readonly Dictionary<Guid, Keen.VRage.Library.Definitions.Definition> _cache = new();

    public override bool TryLocateDefinition(Guid id, Type hintType, out Keen.VRage.Library.Definitions.Definition definition)
    {
        if (_cache.TryGetValue(id, out definition)) return true;
        if (hintType != null && !hintType.IsAbstract && !hintType.IsInterface && !hintType.IsGenericTypeDefinition)
        {
            try
            {
                var d = Keen.VRage.Library.Utils.FastActivator.Instance.Create<Keen.VRage.Library.Definitions.Definition>(hintType);
                typeof(Keen.VRage.Library.Definitions.Definition)
                    .GetMethod("SetGuid", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(d, new object[] { id });
                _cache[id] = d;
                definition = d;
                return true;
            }
            catch
            {
                // fall through to "not found"
            }
        }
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
