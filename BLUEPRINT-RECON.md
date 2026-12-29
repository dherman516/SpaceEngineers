# Blueprint Helper Recon (issue #28)

Investigation of SE2 blueprints: where they live, what format they use, why the
attachment point is "never optimal", and what the editor can do about it
(edit attachment points, 3D viewer, thruster replacer).

Everything marked **VERIFIED** below was confirmed by parsing real files with a
throwaway .NET 9 probe app (pattern at the end) against this machine's data:

- Blueprint storage root: `C:\Users\dherm\AppData\Roaming\SpaceEngineers2\AppData\Blueprints`
  (26 blueprints, 109 files at time of writing)
- Game DLLs: `D:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2`

## 1. Storage layout (VERIFIED)

One folder per blueprint, named by the blueprint title:

```
Blueprints\<Name>\
  .container-info   JSON metadata (~1.3 KB)
  grid.json.vrb     the grid data (VR3B EntityBundle) — despite the name, NOT JSON
  snapshot.vrb      EOB update cache (VR3B, different root chunk)
  icon.png          blueprint icon
  <timestamp>.jpg   screenshots (taken at creation/edit)
```

- `.container-info` is a `Keen.VRage.Library.Filesystem.StorageManagers.ContainerInfo`1<BlueprintMetadata>`
  serialized as JSON. Contains: `Title`, `Description`, `BlockCount`, `PCU`, `GameVersion`,
  `GameBuildNumber`, `LastEdited`, `CreatedAt`, plus UGC fields (`Visiblity`, `Tags`,
  `VotesUp/Down`, `WorkshopURL`, `IsSubscribed`). **VERIFIED** by reading all 26 files.
- `grid.json.vrb` starts with the VR3B magic `56 52 33 42 01 00 00 00` — same container
  family as `savegame.vrb`. **VERIFIED** by magic + successful `EntityBundle` read.
- `snapshot.vrb` is also VR3B but its root chunk is
  `Keen.VRage.DCS.Serialization.EOBUpdateContext`, **not** `EntityBundle` (VERIFIED by
  the parser's incompatibility message). It is an update/delta cache, not the grid data.

The folder sits next to `SaveGames` under `%APPDATA%\SpaceEngineers2\AppData` —
the editor's `SaveEngine.SaveGamesRoot` is the sibling path.

## 2. In-game systems (VERIFIED by DLL reflection)

`Game2.Simulation.dll`, namespace `Keen.Game2.Simulation.GameSystems.Blueprints`:

- `BlueprintId` — `StringId Id` + optional `UGCItemId` (Steam Workshop handle).
- `BlueprintHelpers` — `SerializeGrid(grid, targetedBlock)`, `CountBlocks(bundle)`,
  `ValidateBundle(bundle, allowNonBlocks, allowOverlappingBlocks)`. Blueprints are
  validated as `EntityBundle`s.

`Game2.Client.dll`, namespace `Keen.Game2.Client.GameSystems.Blueprints`:

- `Blueprint` — `Id`, `Meta` (BlueprintMetadata), `Container`, screenshot/icon loaders.
- `BlueprintMetadata` — exposes the container file names: `EntityBundleFile`
  (= `grid.json.vrb`) and `EOBSnapshotsFile` (= `snapshot.vrb`), plus `BlockCount`,
  `PCU`, `GameVersion`, `LastEdited`, display name, UGC info.
- `BlueprintSystemComponent` — `CreateAsync(name)`, `EnumerateAllAsync(...)`,
  `TryLoadAsync(BlueprintId)`, `AllocateBlueprint(container)`.
- `BlueprintWriter` — `UpdateGridData(BlueprintEntityBundle)`, `CommitAsync`,
  `PublishAsync`, `DeleteAsync`, screenshot/icon file creation.
- Paste side: `Keen.Game2.Client.GameSystems.BlockPlacement.BlockPlacer.GridPastingToolComponent`
  — `IsPasteMode`, `SetPrefab(BlockPlacerEntityBundle, IPrefabOrigin)`,
  `HandleBlueprintToolbarTile(BlueprintToolbarTile)`, `CaptureBlueprint`, `Copy/Cut`.
  A blueprint is loaded as a **prefab/projection** for the block-placer tool
  (cf. `PlaceBlueprintsAsNewProjections` in the simulation DLL).

## 3. Blueprint bundle structure (VERIFIED)

`grid.json.vrb` parses with the editor's existing `SaveEngine.DeserializeBundleFile`.
Probed: "Ion 9 Driller" (89 builders) and "Basic Base" (65 builders).

- The bundle holds **one or more grids** (blueprints can capture multiple grids).
  "Ion 9 Driller" contains 4 grids: Ion 9 Driller (78 blocks), Space Base v2 (79),
  Raider Cargo Ship (2557), Ion Roundabout (125).
- The **first grid's world transform is normalized to (0,0,0)**; other grids keep
  their relative offsets (e.g. SixDrill Mk2 at -53.6,-3.6,20.0 in "Basic Base").
  **VERIFIED** on both samples.
- Per-grid orientation is a quaternion (WorldTransform); "Ion 9 Driller" grid 0 is
  identity `(0,0,0,1)`. Readable via `SaveEngine.TryReadGridOrientation`.
- Blocks are child entities with: `ChildTransformComponentObjectBuilder` (grid-local
  position), `BreakableBlockObjectBuilder` / `PowerableBlockObjectBuilder` /
  `CubeBlockObjectBuilder`, a definition GUID, and a `DebugName` like
  `IonThruster100_ServerComposition` (some are `Root Entity`).
- Grid-local geometry is readable with `SaveEngine.TryCollectGridGeometry`
  (positions + sizes + GUIDs, all public API).

Example local boxes (grid 0):

| Blueprint | Blocks | Local box X | Y | Z | Center |
|---|---|---|---|---|---|
| Ion 9 Driller | 78 | [-11.25, -1.25] | [33.25, 44.50] | [-13.50, -1.50] | (-6.25, 38.88, -7.50) |
| Basic Base | 43 | [-10.25, 5.50] | [-2.50, 16.25] | [-32.25, 5.50] | (-2.38, 6.88, -13.38) |

## 4. The attachment-point problem

**There is no stored attachment/anchor anywhere.** Searched every builder and
descendant component in both samples for names matching
`Attach|Anchor|Target|Placement|Blueprint|Marker|Spawn|Pivot|Origin|Slot`:
the only hits are gameplay components (`TargetingGridComponentObjectBuilder`,
`NPCSpawnPointObjectBuilder`, `InventorySlotsObjectBuilder`,
`AutoTargetingComponentObjectBuilder`, `RespawnPointObjectBuilder`).
`BlueprintMetadata` and `.container-info` carry no placement fields either. **VERIFIED.**

Consequence: when pasting, the block-placer positions the prefab relative to the
grid's **world origin (0,0,0)** — but the ship's geometry is usually far from that
origin (see the table above: Ion 9 Driller's blocks sit ~38 m up in Y from the
origin). So the pasted ship lands offset from where the player is aiming, with an
arbitrary relationship between aim point and ship geometry. That is the
"attachment point is never optimal" complaint.

**What the optimal point should be** (design recommendation):

1. **Bounding-box center of the primary grid** — balanced, predictable, no
   preference required. Good default.
2. **Cockpit block** (if the grid has one, `CockpitObjectBuilder` is present on
   pilotable grids) — the natural "grab here" point for ships; aligns the cockpit
   with the aim target.
3. **User-chosen block/point** — for full control.

**The fix is a pure bundle edit (re-anchor):** shift every block's grid-local
transform by minus the desired anchor point so the anchor lands at the grid
origin. Local transforms are grid-local, so re-anchoring is independent of the
grid's orientation. For multi-grid blueprints, shift the other grids' world
transforms by the same vector to preserve their relative placement. The editor
can read (`DeserializeBundleFile`) and write (`WriteBundleFile`, line 902, public)
these bundles today.

## 5. What the editor can already do

- **Read blueprint bundles**: `SaveEngine.DeserializeBundleFile` works on
  `grid.json.vrb` (VERIFIED on 2 blueprints).
- **Write bundles back**: `SaveEngine.WriteBundleFile(bundle, path, ...)` exists
  and is used for save writes; a round-trip test on a blueprint is the first
  implementation step.
- **3D viewer**: issue #32's `ViewerRenderer` renders a `GridGeometryBundle`
  (block boxes + origin). A blueprint view can reuse it directly and mark the
  attachment point (grid origin) — full game-mesh rendering is issue #33.
- **Block identification**: `BlockSizes.cs` and `PcUCosts.cs` already map
  definition GUID → size / PCU / category for every thruster family:

  | Family | Sizes present (m) | Example GUIDs |
  |---|---|---|
  | Hydrogen | 0.5 / 2 / 2.5 / 7.5 | HydrogenThruster50/200/250/750 |
  | Ion | 1 / 1.5 / 5 / 7.5 | IonThruster100/150/500/750 |
  | Atmospheric | 1 / 2.5 / 5 / 10 | AtmosphericThruster100/250/500/1000 |

  Size-equivalent cross-family pairs: 1.0 (Ion100↔Atmo100), 2.5 (Hydro250↔Atmo250),
  5.0 (Ion500↔Atmo500), 7.5 (Ion750↔Hydro750). Note 1.5 (Ion150) and 2.0
  (Hydro200) have no same-size counterpart in the other families.
  Note also: **multiple GUIDs exist per type+size** (visual variants, e.g.
  HydrogenThruster200 has `0b3c842b-...` and `b2ca9e79-...`), and **PCU differs
  wildly between families** (IonThruster100 = 150 PCU vs HydrogenThruster250 = 1
  PCU), so a replacer must update `.container-info` PCU/BlockCount.

## 6. Proposed helper design

New Core area `BlueprintEngine` (plain types in, plain types out, like SaveEngine):

- `ListBlueprints()` — folder + `.container-info` metadata (name, blocks, PCU, date).
- `LoadBlueprint(name)` / `SaveBlueprint(name, bundle)` — read/write `grid.json.vrb`
  with a backup copy of the original folder before any write.
- `Reanchor(name, mode)` — mode = `center` (bbox center) | `cockpit` | `point x,y,z`
  | `block <index>`; shifts grid-0 block local transforms (and other grids' world
  transforms) so the anchor lands at the origin; `--dry-run` reports the shift.
- `ReplaceThrusters(name, to, size, dryRun)` — walk blocks, match thruster GUIDs
  from the tables above, rewrite the definition GUID (and DebugName) to the
  equivalent in the target family/size, update `.container-info`.
- CLI first (`blueprints list|view|reanchor|replace-thrusters`), GUI later; the
  GUI blueprint view reuses `ViewerRenderer` with an origin/attachment marker.

Safety rails: write to a temp file, re-read and verify, then replace the original;
keep the original folder as `.bak`; refuse UGC-subscribed blueprints
(`IsEditableByUser` is false for those).

## 7. Open questions (need in-game verification)

1. Exact paste anchoring: does the game place the prefab by grid origin, bbox, or
   the aimed-at block? Re-anchoring helps in all cases only if the origin (or the
   geometry) is the reference — worth one in-game test with a re-anchored blueprint.
2. Does the game regenerate `snapshot.vrb` (the `EOBUpdateContext` cache) when a
   blueprint is loaded/edited? If yes we can delete it after edits; if no, edits
   leave a stale preview.
3. Does swapping the definition GUID alone fully convert a block (thruster tuning
   lives in `ThrusterObjectBuilder` fields), or is a component-level edit needed?
4. Does the game validate `.container-info` (BlockCount/PCU) against the bundle?
   If strict, metadata must be updated on every edit.
   -> Offline evidence (issue #37 stage 1): NO strict validation. Stock vanilla
   blueprints already disagree: "Keen - Blockade Runner - Armed Rocket" metadata
   says 2341 blocks / 6408 PCU while its grid.json.vrb holds 235 blocks / 4494 PCU
   (probe-verified: the bundle contains exactly 1 grid entity + 235 descendant
   blocks; 33 KB file size rules out hidden content). Same pattern on Gladius
   (1504 vs 204) and Ion 9 Driller (2839 vs 539 across 4 grids); "Grid 2" matches
   (5 vs 5). Conclusion: the bundle is authoritative for loading/writing; the
   metadata counts are informational and may be stale. `blueprints show` flags the
   mismatch. Remaining in-game check: edited blueprints still load with untouched
   metadata.

## 8. Probe pattern (how this was verified)

Throwaway net9 console app in `%TEMP%\bp_probe` referencing
`SE2SaveEditor.Core.csproj` + in-place `VRage.Core.Game` / `VRage.DCS` references
(`Private=false`), `CoreEnv.Initialize()` first, all game-type code in a
`[MethodImpl(NoInlining)]` method (JIT resolver trap). DLL type discovery via
`Assembly.LoadFrom` + `GetTypes()` with `ReflectionTypeLoadException` handling and
literal-constant dumping (found `SCREENSHOTS_DIRECTORY = "screenshots"` etc.).
Bundle reads via the editor's own public `SaveEngine` API. The probe is
throwaway and not part of the repo.