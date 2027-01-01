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
---
| Tests pass after refactor | ✅ PASS | ⏳ PENDING |

## Pull Request Workflow

When creating PRs for refactoring:
---

3. Verify no functionality is lost

*Ticket created for Issue #53 (2027-01-01).*
4. Update this ticket with progress
1. Add `Fixes #53` to PR description
2. Ensure all tests still pass
