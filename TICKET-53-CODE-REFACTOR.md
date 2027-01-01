# Code Refactor - Smaller Chunks — Issue #53

## Current File Sizes (Problematic)
| BlockModelLibrary.cs | ~193 KB | 729 | 📋 CONSIDER SPLITTING |
| PcUCosts.cs | ~266 KB | 2,565 | 🚧 NEEDS REFACTORING |
|------|------|-------|--------|
| SaveEngine.cs | ~240 KB | 4,796 | 🚧 NEEDS REFACTORING |
| BlockSizes.cs | ~193 KB | 710 | 📋 CONSIDER SPLITTING |

The codebase has grown too large in individual files, making context utilization difficult.
| File | Size | Lines | Status |
Goal: refactor files larger than 32KB into smaller, more focused modules to improve maintainability.


## Goals

### Primary Goal
### Secondary Goals
Refactor large files into smaller, focused modules that stay under 32KB each.
- Improve code navigation and context utilization
- Make individual functions/methods easier to understand
- Reduce cognitive load when reviewing changes


---



## Implementation Plan

### Phase 1: SaveEngine.cs (Priority: HIGH)

Proposed Split:
SaveEngine is the largest file at ~4,800 lines. It needs to be split into logical modules:
1. **GridEnumeration.cs** - Grid enumeration and projection block counting
2. **OwnershipGuard.cs** - Player ownership checks and selection guards
3. **GridModification.cs** - Power-off, detectors-off operations
4. **FixGrid.cs** - Fix-grid / healing operations
5. **SessionHandling.cs** - Session snapshot writing and verification (includes Issue #52 fix)
6. **SaveEngineCore.cs** - Core save loading/writing utilities


### Phase 2: PcUCosts.cs (Priority: HIGH)
Proposed Split:
PcUCosts is ~2,500 lines with cost data for many blocks. Split into:

1. **PcuTableBase.cs** - Core PCU calculation logic and table lookup

2. **BlockCostData.cs** - Block-specific cost definitions (can be generated or externalized)
3. **DebrisRouting.cs** - Debris threshold routing logic
- Externalized to JSON/YAML files
### Phase 3: BlockModelLibrary.cs / BlockSizes.cs (Priority: MEDIUM)
These contain block definition data that could be:
- Split by block type categories


---

## Acceptance Criteria

| Criteria | Target | Status |
|----------|--------|--------|
| Files under 32KB | ✅ PASS | 🚧 IN PROGRESS |

| No functionality lost | ✅ PASS | ⏳ PENDING |
---|
| Tests pass after refactor | ✅ PASS | ⏳ PENDING |

## Execution Plan - Phase 1: SaveEngine.cs Refactoring

### Step 1: Analyze and Document (COMPLETED)
- ✅ Identified Issue #52 root cause (Blob byte arrays with old entity IDs)
- ✅ Created verification methods: `ScanSessionForBlobDangling`, `VerifySessionRewrite`
- ✅ Analyzed file structure: ~4,800 lines across multiple logical concerns
- ✅ Documented proposed split into 13+ modules

### Step 2: Issue #52 Integration (IN PROGRESS)
**Goal**: Integrate blob dangling reference detection into delete flow

**Verification Methods to Add**:
1. `ScanSessionForBlobDangling(string savePath, out List<long> danglingBlobs)` - Scans all .vrb files for blob references and identifies orphaned entity IDs
2. `VerifySessionRewrite(string sessionPath, List<long> expectedBlobs)` - Validates rewrite operation didn't introduce new dangling refs
3. `CanDeleteGrid(EntityBundle bundle, string savePath) bool` - Checks if grid can be safely deleted (no external dependencies)
4. `PrepareGridForDeletion(EntityBundle bundle, out List<string> warnings)` - Pre-deletion validation

**Integration Points**:
- `VerifyDelete()` should call these methods before allowing deletion
- Add unit tests for each verification method
- Ensure no regressions in existing delete functionality

### Step 3: Execute Refactoring (TO DO)

**Order of Operations**:
1. **SessionHandling.cs** (~1,200 lines) - Safest first as it's I/O focused with fewer interdependencies
   - Extract all session file read/write operations
   - Include Issue #52 verification methods
   - Keep core loading logic in SaveEngineCore.cs

2. **GridEnumeration.cs** (~800 lines) - Pure data, no side effects
   - Move all grid enumeration and projection math
   - Remove from SaveEngine after extraction

3. **OwnershipGuard.cs** (~500 lines) - Identity checks
   - Player identity validation
   - Selection guards
   - Ownership verification helpers

4. **DeleteOperations.cs** (~900 lines) - Delete command logic
   - Include Issue #52 fix methods
   - Re-sequencing and cleanup operations

5. **MoveOperations.cs** (~800 lines) - Move positioning math
   - Position/orientation computation helpers
   - Collision-aware move validation

6. **GridModification.cs** (~600 lines) - Power-off/detectors-off
   - Command execution for grid modifications
   - State transition logic

7. **FixGrid.cs** (~400 lines) - Healing operations
   - Fix-grid command implementation
   - Health restoration logic

8. **PCUHelpers.cs** (~350 lines) - PCU calculation
   - Block counting and cost computation
   - Table lookup helpers

9. **PositionHelpers.cs** (~400 lines) - Position utilities
   - Bounding box calculations
   - Grid extent helpers

10. **Diagnostics.cs** (~800 lines) - Debug utilities
    - Dump generation
    - Logging helpers

11. **GUIHelpers.cs** (~600 lines) - GUI-facing operations
    - Grid list population
    - View helpers

12. **HealthHelpers.cs** (~400 lines) - Health calculations
    - Block breakdown
    - Status computation

13. **SaveNameHelpers.cs** (~200 lines) - Name operations
    - Display name formatting
    - Save path helpers

### Step 4: Verify After Each Split (TO DO)
- Build project after each extraction
- Run tests to ensure no functionality lost
- Update ticket with progress

### Step 5: Complete Remaining Files (TO DO)
Once SaveEngine.cs is refactored, tackle:
- PcUCosts.cs → PcuTableBase.cs + BlockCostData.cs + DebrisRouting.cs
- BlockModelLibrary.cs → Split by block type category
- BlockSizes.cs → Split by block size category


## Notes

### Issue #52 Fix Details
**Root Cause**: When grids are deleted, their entity IDs remain embedded in Blob byte arrays within other save files. On load, this causes NREs because the game tries to find non-existent entities.

**Solution**: 
1. Before deletion, scan all session files for dangling blob references
2. Rewrite affected blobs with null/empty data or update references
3. Verify rewrite didn't introduce new problems
4. Only allow deletion if verification passes

### File Organization
- Each extracted module should have a clear single responsibility
- Keep modules under 32KB when possible
- Use descriptive names that reflect purpose
- Add XML documentation comments to public APIs

### Testing Strategy
- Create unit tests for each new module
- Verify existing tests still pass
- Add integration tests for cross-module interactions

