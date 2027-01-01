# Issue Tracker for SpaceEngineers 2 (SE2) Save Editor

## Workflow Rules
1. **All tasks must be documented as issues** in `.github/TICKET-*.md` files
2. **Pull requests must reference their corresponding issue** using `Fixes #N` or `Closes #N` syntax
3. Issues should track progress with `[ ]` checklist format
4. Status changes marked with emojis: 📝 IN PROGRESS ✅ COMPLETE 🚧 BLOCKED

## Issue Documentation Path
- `.github/TICKET-[NUMBER]-[TITLE].md` - Main issue files
- Pull requests reference: `Fixes #<issue-number>` in PR description
- Commit messages should include: `Closes #<issue-number>`, `Fixes #<issue-number>`, or `Resolves #<issue-number>`

## Existing Issues

### TICKET-52-DELETE-CORRUPTS-SAVE.md - Issue #52 (IN PROGRESS)
**Title:** Grid delete corrupts save — ManagedWorldArea NRE on load
**Goal:** Find the reference left dangling by the resequenced delete and fix grid deletion so the resulting save loads in-game (or refuse the delete when a load-breaking reference cannot be cleaned up).

**Status:** 🚧 IN PROGRESS

**Files Modified:**
- `.github/TICKET-52-DELETE-CORRUPTS-SAVE.md` - Ticket for this issue
- `Core/SaveEngine.cs` - `CmdDelete` / session rewrite / verify (exact fix TBD)

**Implementation Progress:**
- [x] Phase 1: Evidence & Reproduction
  - [x] Locate suspect save + latest in-game log; parse load timeline and terminal exception
  - [x] Identify pre-edit backup pair (08:12:44 UTC) and stage under `_tmp_preedit`
  - [x] Diff `session-attrib` (pre-edit vs live) — 35/42, mostly renumbering
  - [x] Diff `session-inspect 116` — header-only
  - [ ] Confirm pre-edit backup loads in-game (restore test)
  - [ ] Re-capture full `session-attrib` diff in ~100-line slices; isolate non-renumber changes
  - [ ] First `OnSessionLoaded`/`Attach` occurrence in main log (excluding `UnrollInitFailure` noise)
- [ ] Phase 2: Root Cause
  - [ ] Review `SaveEngine.cs`: `CmdDelete` 1403–1803, session rewrite 2836+, `LoggingEntityProxy` 2684+, `SessionInspect` 3428+, `CollectEntityRefs` 3613+
  - [ ] Determine which reference left dangling (`Blob`-embedded id vs `AttachedToGrid.ParentGrid` vs sector data)
  - [ ] Add debug dump for hidden `Blobs` if inspect hides them
- [ ] Phase 3: Fix
  - [ ] Clean up or reject deletions leaving managed-area / entity / sector references dangling
  - [ ] Strengthen post-write verify to cover `Blob`-embedded ids
  - [ ] Retest: delete the same grid on a copy, reload in-game

---

### TICKET-3D-VIEWER.md - Issue #51 (IN PROGRESS)
**Title:** 3D Viewer Renderer Port (Vortice D3D12)
**Goal:** Add Vortice.Direct3D12 integration for GPU rendering within 50ms startup budget

**Status:** 🚧 IN PROGRESS

**Files Modified:**
- `_probe/vvirt/Program.cs` - Reflection-based type discovery probe
- `SOLUTION.md` - Documentation of reflection approach

**Implementation Progress:**
- [x] Phase 1: Project Setup & Dependencies
  - [x] Add Vortice.Direct3D12 (v3.9.0) NuGet package
  - [x] Create `_probe/vvirt/` minimal console app
- [ ] Phase 2: Device & Command Layer Abstraction
  - [ ] Create `Device.cs` wrapper with COM interop
  - [ ] Implement command queue, allocator, list interfaces
- [ ] Phase 3: Swapchain & Window Integration
  - [ ] Create swapchain descriptor
  - [ ] Implement `CreateSwapchain()` with Hwnd handling
- [ ] Phase 4: Frame Loop & Rendering
  - [ ] Create `DrawFrame()` matching existing signature
  - [ ] Render background + foreground models
- [ ] Phase 5: Testing & Performance
  - [ ] Benchmark startup time (<50ms goal)
  - [ ] Test various resolutions

**Blocker:** CS7000 aliasing syntax errors require reflection-based discovery

---

## Creating New Issues

### Template for Issue File (.github/TICKET-XX-TITLE.md):
```markdown
# [Title] - Issue #[NUMBER]

## Overview
[One-line summary of the issue]

## Issue Reference
- **Issue**: https://github.com/dherman516/SpaceEngineers/issues/[NUMBER]
- **Depends on**: If applicable

## Status: IN PROGRESS 🚧

---

## Goals
### Primary Goal
[Brief description]

### Secondary Goals
[Additional goals if any]

---

## Implementation Status
### Phase 1: Initial Setup
- [ ] Add dependencies
- [ ] Create test infrastructure

### Phase 2: Core Implementation
- [ ] Implement feature A
- [ ] Implement feature B

### Phase 3: Testing & Verification
- [ ] Write tests
- [ ] Benchmark performance

---

## Acceptance Criteria
| Criteria | Target | Status |
|----------|--------|--------|
| Runs without crash | ✅ PASS | - |
| Performance target met | <Xms | 🔴 FAIL |

---

## Files to Create/Modify
### Expected New Files
- [list]

### Modified Files
- [list]

---

## Implementation Notes
[Any technical notes]

---

*Ticket created for Issue #[NUMBER]*
```

## Closing Issues via Pull Requests

When creating a pull request:
1. Add `Fixes #ISSUE_NUMBER` to PR description (auto-closes issue on merge)
2. Or add `Closes #ISSUE_NUMBER` to commit message
3. Ensure all checklist items in `.github/TICKET-*.md` are completed
4. Update status in issue file from 🚧 IN PROGRESS to ✅ COMPLETE

## Issue Status Legend
- 📝 **READY**: Initial description written, awaiting implementation
- 🚧 **IN PROGRESS**: Active development on the issue
- ✅ **COMPLETE**: All acceptance criteria met, ready for PR
- 🔴 **BLOCKED**: Waiting on external dependencies or blockers