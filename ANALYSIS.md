# SE2 Save Editor — Analysis Notes

This file records **how the save format and the editing targets were worked out**: what was done,
where the information came from, and what was executed. It intentionally contains **no raw outputs,
dumps or log files** — only the method and the findings that drove the tool.

The tool is offline: it never launches Space Engineers 2 and only reads/writes `savegame.vrb`.

---

## 1. Goal

Edit Space Engineers 2 saves without starting the game: delete / reposition grids, power them off,
disable ore detectors, and clear the debug-menu flag — safely, with backups, and only on grids the
player owns.

---

## 2. Where we looked

- **The game install's managed assemblies.** The save's object graph is built from the
  `Keen.VRage.*` types (serialization + object builders). These DLLs are **not bundled** with the
  editor; they are resolved from the game install at runtime (`CoreEnv` assembly resolution), so the
  repo stays free of game binaries.
- **The block definition files.** `GameData\Vanilla\Content\*.def` — the runtime definition source for
  every block. Each carries a `CubeBlockDefinition.PCU` field where one is set. This is the provenance
  of the real PCU table (see §4).
- **The save files themselves.** Under
  `%APPDATA%\SpaceEngineers2\AppData\SaveGames\<save>\` — the `.vrb` containers and the
  `.container-info` JSON metadata. The editor resolves a save by name or path from this install
  location; nothing is copied into the repo.
- **The container format of `.vrb`.** A chunked archive: indexed entries with offset / checksum / raw
  size / uncompressed size / compression, and a root **`[Main]`** chunk holding the world object graph.

---

## 3. What we did — cracking the save format

1. **Container first.** Parsed the `.vrb` chunk index to confirm the archive layout and compression,
   independent of any game code.
2. **Root type identification.** Used the game's own
   `Keen.VRage.Library.Serialization.Binary.BinaryHelper.TryIdentifyMainChunkType` against the `[Main]`
   chunk to discover the root object type, then deserialized the graph with
   `BinaryArchiveReader` over a `SerializationContext` that loads the game's reflection bundles.
3. **Object model.** Walked the resulting graph of `Keen.VRage.DCS.ObjectBuilders.*` types to learn the
   real shape of a save:
   - A **grid** is an `EntityObjectBuilder` carrying a `CompositeGridObjectBuilder`.
   - **Blocks** are nested children under `HierarchyComponentObjectBuilder.Children` (not a flat list).
   - **Ownership** is an `OwnershipObjectBuilder` component with an `Owner` field (an identity id).
   - The **player character** is a `CompositeCharacterServer` entity.
   - Power (`IsTurnedOn`), position and ore-detector `Broadcast` all live on the grid component inside
     `savegame.vrb`.
4. **Which files matter.** Confirmed only `savegame.vrb` carries the editable world graph;
   `sessioncomponents.vrb`, `assetjournal.vrb`, `modlist.vrb` and `snapshots.vrb` are separate and are
   never touched.

---

## 4. What we did — real PCU

Per-grid PCU is **not stored** in the save; the game derives it at runtime from block definitions. To
get real values instead of a block-count proxy:

- A probe (`PcuProbe`) walked block entities, resolved each block's **definition GUID**, and looked the
  PCU up from the `.def` files. The result is `PcUCosts`: **832 single-block composite GUIDs** and
  **416 inner block-definition GUIDs**. Only 119 of the 20,431 `.def` files carry an explicit PCU field;
  the rest default to 1. Values were verified against the raw `.def` files.
- Blocks are keyed by **GUID only** — display names are not unique (size variants share names with
  different PCUs). Blocks absent from the table default to 1 PCU.
- **Provenance note:** the `.container-info` records `Meta.PCU = 449,468`, but that value is stale /
  drifted (that save used the debug menu). The game itself reports ~**145,990** for the same save, which
  is what the editor's per-grid PCU sum reproduces. The editor therefore does **not** validate its PCU
  sums against 449,468.

This real per-grid PCU drives the **debris** classification: a non-player grid is "debris" when its PCU
is below the configurable cut-off (default 10, valid 1–99), and only `delete` may sweep it.

---

## 5. What we did — ownership and the player identity

- Every grid's `OwnershipObjectBuilder.Owner` is compared against the **player identity resolved from
  the save** — the `Owner` of the `CompositeCharacterServer`'s `OwnershipObjectBuilder`. It is never
  hard-coded.
- Only grids whose owner equals that identity are mutated. Explicit `--name` / `--id` targeting a
  non-player grid is refused, and there is no `--force`. The delete-only debris exception is the single
  deliberate, owner-agnostic carve-out.
- Before/after snapshots of non-player grids are taken and re-verified post-write, so a write can never
  silently touch a grid it shouldn't.

---

## 6. What we did — grid structure for delete / move

- Grids are roots in the entity list; their blocks are nested children. Delete removes the grid, its
  nested children, and cleans stale hierarchy child references.
- After a write the tool re-reads the result and checks the removed grids are gone and nothing still
  references them by id.
- **Residual risk:** some components hold an `AttachedToGrid.ParentGrid` reference that points at a grid
  directly (non-hierarchical). Deleting a grid others attach to can leave such a reference dangling —
  the post-delete id check cannot catch every case. Prefer move/power-off for attached grids, or verify
  in-game after deleting.

---

## 7. What we executed

- **Probe tooling (development-time, outside this repo):** a save-format probe to identify/read/dump the
  container and object graph, and `PcuProbe` to extract the PCU table from the `.def` files into
  `PcUCosts.cs`.
- **Built and run here:** `SE2SaveEditor.Core` (class library), `SE2SaveEditor.exe` (CLI) and
  `SE2SaveEditor.Gui.exe` (WinForms) — all built 0 warnings / 0 errors.
- **Validation runs (on copies of a save, never the live one):** `grids` listings; `--dry-run`
  selections; real `delete` / `move` / `power-off` / `detectors-off` / `clear-debug-flag` runs; each
  checked for a timestamped `.backups` entry, a successful post-write re-read/verify, the ownership
  guard holding, and non-player grids left untouched.
- **Anchor:** on the pristine test save the grid listing sums to **136 grids** and **PCU total 145,990**,
  matching the value the game reports — confirming the real-PCU path end to end.

---

## 8. What is deliberately NOT in this repo

- No game DLLs (resolved from the user's install at runtime).
- No save files or `.vrb` copies (real save data stays out of the repo; point the tool at your own
  install under `%APPDATA%\SpaceEngineers2\AppData\SaveGames`).
- No build outputs (`bin/`, `obj/`) and no raw probe outputs/dumps.