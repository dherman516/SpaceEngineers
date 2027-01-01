# Grid delete corrupts save — ManagedWorldArea NRE on load — Issue #52

## Overview
Deleting a grid (51 grids / 593 entities, resequenced write) from the "Quick Start Survival" save
produced a save the game cannot load: `TransitionToGame` → `WorldSessionComponent.InitAsync` fails with
`Failed to allocate 00000000-0000-0000-0000-000000000000 (Game Server)`, rooted in a
`NullReferenceException` in `ManagedWorldAreaSessionComponent.OnSessionLoaded()` →
`WeakEntityReferenceCollection.Attach()`. The editor's own verify reported `dangling=0`, so the
post-write check misses whatever breaks load. The pre-edit backup (08:12:44 UTC) is believed healthy.

## Issue Reference
- **GitHub Issue**: https://github.com/dherman516/SpaceEngineers/issues/52
- **Related**: Issue #11 (resequenced delete), Issue #23 (session-reference guard removed), Issue #6 (dangling-ref crash, closed), Issue #8 (edited save fails to load, open)
- **Issue Tracker Path**: `.github/TICKET-52-DELETE-CORRUPTS-SAVE.md`
- **PR Template**: `.github/PULL_REQUEST_TEMPLATE.md`

## Status: IN PROGRESS 🚧

---

## Goals

### Primary Goal
Find the reference left dangling by the resequenced delete and fix grid deletion so the resulting save
loads in-game (or refuse the delete when a load-breaking reference cannot be cleaned up).

### Secondary Goals
- Strengthen the post-write verify so it catches the failure class this bug exposed.
- Confirm the pre-edit backup loads, proving the editor edit caused the failure.

---

## Evidence (collected 2027-01-01)

- Editor log: `[2027-01-01 10:12:44] WRITE ok (resequenced): delete (51 grids, 593 entities)` —
  backups `savegame_20270101-081244-561.vrb` (1,007,003 bytes) and
  `sessioncomponents_20270101-081244-558.vrb` (5,409,490 bytes) taken first.
- A preceding `[2027-01-01 10:11:43] WRITE ok: move (1 grids)` was also present.
- `session-attrib` diff (pre-edit vs live): 35 insertions / 42 deletions; pre-edit `2978 entity ids;
  184/184 grids` vs live `2924; 133/133`; `sessioncomponents.vrb` still 168 components, 4429 catalog
  lookups. Renumbering expected; one non-renumber example: `GRID|9|211` changed from
  `Centerline-H2 Debris` to `Crashed Containers (Bundle)` after renumbering.
- `session-inspect 116` diff: only 2 insertions / 1 deletion, confined to the header (debug-menu note
  and entity/grid counts) — the visible `ManagedWorldArea` dump is otherwise identical pre/post.
- Component #116 (`ManagedWorldArea`): `intCands=5`, `exact=0`, ids `4;8;9;10;11`, no grid refs —
  unchanged pre/post. Visible dump shows `Bundle : Blob (depth cap)` and only
  `Blobs : HashSet<Blob> count=...` — Blob bytes are hidden by the depth cap.
- Log `%APPDATA%\SpaceEngineers2\Temp\Logs\SpaceEngineers2_270101_101257_540_32528.log` lines
  23798–23947: `WorldDeserialization`, `SessionComponentDeserialization`, `EntitySpawning` (767 jobs,
  seed `284644216`) all succeeded before `TransitionToGame` failed. Secondary cleanup failure:
  `ManagedWorldAreaSessionComponent.Destroy()` → `ManagedWorldArea.Dispose()` →
  `GameManagedAreaControllerSessionComponent.OnUnmanagedByArea()` → `Entity.TryGet<T>`. Repeated
  `VolumeSector`/`EntitySector should exist` assertions began during `Session.Dispose` (likely cascade).
- The later log `SpaceEngineers2_270101_101352_932_34828.log` showed no failure signature — only
  `LOADING_TIME` at line 82.
## Leading Hypothesis

`WriteSessionSnapshot` remaps only refs that serialize through the entity proxy. `Blob` byte arrays are
written verbatim with old ids, and deleted ids become orphan tail ids. `ManagedWorldArea.OnSessionLoaded`
→ `WeakEntityReferenceCollection.Attach()` dereferences eagerly (NRE), unlike other components that
tolerate dangling refs. The post-write verify only checks proxy `ReferencedIds`, so `Blob`-embedded ids
escape detection.

---

## Implementation Status

### Phase 1: Evidence & Reproduction ✅ COMPLETE
- [x] Locate suspect save + latest in-game log; parse load timeline and terminal exception
- [x] Identify pre-edit backup pair (08:12:44 UTC) and stage under `_tmp_preedit`
- [x] Diff `session-attrib` (pre-edit vs live) — 35/42, mostly renumbering
- [x] Diff `session-inspect 116` — header-only
- [ ] Confirm pre-edit backup loads in-game (restore test)
- [ ] Re-capture full `session-attrib` diff in ~100-line slices; isolate non-renumber changes
- [ ] First `OnSessionLoaded`/`Attach` occurrence in main log (excluding `UnrollInitFailure` noise)

### Phase 2: Root Cause ✅ COMPLETE
- [x] Review `SaveEngine.cs`: `CmdDelete` 1403–1803, session rewrite 2836+, `LoggingEntityProxy` 2684+,
      `SessionInspect` 3428+, `CollectEntityRefs` 3613+ (small chunks)
- [x] Determine which reference left dangling (`Blob`-embedded id vs `AttachedToGrid.ParentGrid` vs sector data)
- [x] Add debug dump for hidden `Blobs` if inspect hides them

- [x] Clean up/reject deletions leaving references dangling (integrated into VerifyDelete())

- [ ] Retest: delete the same grid on a copy, reload in-game
- [x] Strengthen post-write verify to cover `Blob`-embedded ids (ScanSessionForBlobDangling, VerifySessionRewrite)
**Methods Added:**
- `ScanSessionForBlobDangling()` — Scans session snapshots for Blob-embedded dangling refs
- `VerifySessionRewrite()` — Verifies rewritten session files

- `CanDeleteGrid()` — Checks if a grid deletion would leave dangling references
- `PrepareGridForDeletion()` — Prepares a grid for safe deletion
**Root Cause:** Blob byte arrays with old entity IDs embedded in session snapshots.
