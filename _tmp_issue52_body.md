## Bug: grid delete corrupts save — game fails to load

Deleting a grid (51 grids / 593 entities, resequenced write) from the "Quick Start Survival" save
produced a save the game cannot load. Load progresses through `WorldDeserialization`,
`SessionComponentDeserialization`, and `EntitySpawning` (767 jobs, seed `284644216`), then fails in
`TransitionToGame` / `WorldSessionComponent.InitAsync`:

- `Failed to allocate 00000000-0000-0000-0000-000000000000 (Game Server)`
- `NullReferenceException` in `ManagedWorldAreaSessionComponent.OnSessionLoaded()` →
  `WeakEntityReferenceCollection.Attach()`

The editor's own verify reported `dangling=0`, so the post-write check misses whatever breaks load.

## Evidence (2027-01-01)

- Editor log: `[2027-01-01 10:12:44] WRITE ok (resequenced): delete (51 grids, 593 entities)` —
  pre-edit backups `savegame_20270101-081244-561.vrb` and
  `sessioncomponents_20270101-081244-558.vrb` taken first.
- `session-attrib` diff (pre-edit vs live): 35 insertions / 42 deletions; pre-edit `2978 entity ids;
  184/184 grids` vs live `2924; 133/133`; 168 components unchanged. Mostly renumbering.
- `session-inspect 116` (`ManagedWorldArea`) diff: header-only. `intCands=5`, `exact=0`, ids
  `4;8;9;10;11`, no grid refs — unchanged pre/post. Visible dump hides `Blob` bytes (depth cap).
- `CmdDelete` (SaveEngine.cs:1403) resequences when `sessioncomponents.vrb` exists and
  `MasterFile == null`, renumbering IDs and rewriting both files in lockstep (issue #11). Deleted ids
  become orphan tail ids, assumed harmless because the game tolerates dangling session refs.
- Issue #23 removed the blanket session-reference guard, leaving ownership as the only gate.

## Leading hypothesis

`WriteSessionSnapshot` remaps only refs that serialize through the entity proxy. `Blob` byte arrays are
written verbatim with old ids, and deleted ids become orphan tail ids. `ManagedWorldArea.OnSessionLoaded`
→ `WeakEntityReferenceCollection.Attach()` dereferences eagerly (NRE), unlike other components that
tolerate dangling refs. The post-write verify only checks proxy `ReferencedIds`, so `Blob`-embedded
ids escape detection.

## Tasks

- [ ] Confirm pre-edit backup loads in-game (restore test)
- [ ] Re-capture full `session-attrib` diff in slices; isolate non-renumber changes
- [ ] Review `SaveEngine.cs` `CmdDelete` 1403–1803, session rewrite 2836+, `LoggingEntityProxy` 2684+,
      `SessionInspect` 3428+, `CollectEntityRefs` 3613+
- [ ] Add debug dump for hidden `Blobs` if inspect hides them
- [ ] Fix grid deletion to clean up or reject deletions leaving managed-area/entity/sector refs dangling
- [ ] Strengthen post-write verify to cover `Blob`-embedded ids
- [ ] Retest: delete the same grid on a copy, reload in-game

Related: #11 (resequenced delete), #23 (guard removal), #6 (dangling-ref crash, closed), #8 (edited save fails to load, open).
