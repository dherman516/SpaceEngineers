// ============================================================================
// PcuTable.cs - PCU handling for the debris report (the ownership guard refuses non-player debris).
// Lives in SE2SaveEditor.Core so the CLI and GUI share one PCU route.
//
// Per-grid PCU is NOT persisted in an SE2 save; the game derives it at runtime from
// per-block-type costs. A REAL per-block table is now WIRED IN (PcUCosts.cs, copied
// verbatim from Workspace\pcu-research\PcUCosts.cs; namespace PcUResearch):
//   * PcUCosts.ByCompositeGuid  - composite GUID -> PCU (832 entries; PRIMARY key, because
//     save block entities reference the composite GUID, not the block-def GUID).
//   * PcUCosts.ByBlockDefGuid   - block-def GUID -> PCU (416 entries; secondary).
//   * PcUCosts.TryGetPcu(guid)  - case-insensitive, null-safe; false when unknown.
// Per-grid PCU = sum of its blocks' definition PCUs. Unknown/missing blocks default to
// 1 PCU (matches the ObjectBuilder default) so debris detection still works for unknowns.
// SaveEngine.SumGridPcu performs the faithful walk (definition-GUID resolution over the
// HierarchyComponentObjectBuilder children) and validates against the research anchor.
//
// Data provenance: extracted from the SDK's GameData\Vanilla\Content *.def files. Only 119
// of 20,431 defs set the PCU field explicitly; the rest rely on the default of 1.
// ============================================================================

namespace SE2SaveEditor.Core;

public static class PcuTable
{
    /// <summary>Default debris cut-off (real PCU) used when --debris-pcu is not supplied.</summary>
    public const int DefaultDebrisThreshold = 10;

    /// <summary>Hard upper bound: the debris cut-off must be strictly BELOW this (valid range 1..99).</summary>
    public const int DebrisPcuCap = 100;

    /// <summary>Human-readable label of the PCU route currently in use (reported to the user).</summary>
    public const string Route = "real per-block PCU table (PcUCosts: 832 composites / 416 defs; unknown blocks default to 1 PCU)";

    /// <summary>True when a --debris-pcu value is acceptable: positive and strictly under DebrisPcuCap.</summary>
    public static bool IsValidDebrisPcu(int n) => n > 0 && n < DebrisPcuCap;

    /// <summary>Effective debris threshold: the requested value, or the default when none was given.</summary>
    public static int ResolveDebrisThreshold(int? requested) => requested.HasValue ? requested.Value : DefaultDebrisThreshold;

    /// <summary>
    /// Fallback proxy (~1 PCU per block). Only meaningful when the real table is unavailable;
    /// SumGridPcu already defaults unknown blocks to 1 PCU, so an empty table yields this same result.
    /// </summary>
    public static int EstimatePcu(int blockCount) => blockCount;

    /// <summary>True when a grid's real PCU is below the given debris threshold.</summary>
    public static bool IsDebris(int gridPcu, int threshold) => gridPcu < threshold;
}