# SE2SaveEditor — Usage

An **offline** editor for Space Engineers 2 save files. It reads **and writes** `savegame.vrb`
without ever launching the game. It writes `savegame.vrb`; a resequencing delete also rewrites
`sessioncomponents.vrb` in lockstep (see Safety model). `assetjournal.vrb`, `modlist.vrb` and
`snapshots.vrb` are never touched.

It ships as three pieces:

- **Core** (`SE2SaveEditor.Core`) — the save reader/writer and all editing logic (class library).
- **CLI** (`SE2SaveEditor.exe`) — the command-line tool described below.
- **GUI** (`SE2SaveEditor.Gui.exe`) — a thin WinForms window over the same Core library.

Build and deploy every flavor together — one solution covers Core + CLI + GUI:

```powershell
dotnet build SE2SaveEditor\SE2SaveEditor.sln -c Release   # builds all three projects
& SE2SaveEditor\deploy.ps1                               # then publishes both exes into SE2SaveEditor\dist\
```

The binaries report their version: `SE2SaveEditor.exe --version` (CLI) and the GUI window title /
startup log. The version is set in `Directory.Build.props` at the repo root (single source of
truth — bump it when releasing).

Executables:

- **Deployed (recommended):** `SE2SaveEditor\dist\` — `SE2SaveEditor.exe` (CLI) and
  `SE2SaveEditor.Gui.exe` (GUI) plus the shared Core dll, produced by `deploy.ps1`.
- Per-project outputs: CLI `SE2SaveEditor\bin\Release\net9.0\SE2SaveEditor.exe`,
  GUI `SE2SaveEditor\Gui\bin\Release\net9.0-windows\SE2SaveEditor.Gui.exe`.

---

## Safety model — read this first

- **`savegame.vrb` is modified by every mutating command.** `sessioncomponents.vrb` is rewritten only
  by **resequencing delete** (see below), which renumbers entity ids across both files in lockstep.
  `assetjournal.vrb`, `modlist.vrb` and `snapshots.vrb` are never touched. Power state, position and
  ore-detector broadcast all live on the grid component inside `savegame.vrb`.
- **A timestamped backup is taken before every write.** The current file(s) are copied to
  `<saveDir>\.backups\<name>_<yyyyMMdd-HHmmss-fff>.<ext>` — resequencing delete backs up **both**
  `savegame.vrb` and `sessioncomponents.vrb`. The backup paths are printed.
- **Write pipeline:** the edited bundle is written to a temp file, re-read and verified, then the
  original `savegame.vrb` is backed up and replaced. If verification fails, the original is left
  untouched and the tool exits non-zero.
- **`--dry-run` prints exactly what WOULD change and writes nothing.** Always run it first.
- **Ownership guard:** only grids owned by the player identity resolved **from the save itself** are
  mutated (see below). There is no `--force` override.
- **Test on a COPY before touching a real save.** Point the tool at a copied folder, or restore from
  `.backups` if anything looks wrong.

---

## Quick start (CLI)

```powershell
$exe = "C:\Users\dherm\Documents\Strata\Workspace\SE2SaveEditor\bin\Release\net9.0\SE2SaveEditor.exe"

# 1. List the grids (read-only)
& $exe "Quick Start Survival" grids

# 2. See what a delete WOULD do (writes nothing)
& $exe "Quick Start Survival" delete --name "Grinder" --dry-run

# 3. Actually delete it (a backup is taken automatically first)
& $exe "Quick Start Survival" delete --name "Grinder"
```

---

## The GUI

Launch the GUI and pick a save from the dropdown (or **Browse…**). It is the same Core library as the
CLI, so the safety rules are identical — the window just wraps them:

- **Grid list** — name | owner | player? | position | blocks | **PCU** | power | ore-det, plus the
  resolved player position and player identity at the top.
- **Select grids** — All / Beyond distance / Below block count / **By object ID(s)** (the `#` builder
  number from the grid list, or a debug name; comma-separated) / **Selected row(s) in grid list**
  (clicking a row switches to this mode automatically) / By name fragment(s).
- **Move target** — fixed X/Y/Z or spread around the player (radius).
- **Include small debris — DELETE only** checkbox, with a **PCU <** threshold box (**default 10**,
  valid **1–99**). The threshold is validated before the action runs; an invalid value is reported in
  the log and the action is aborted (nothing is written).
- **Dry run** checkbox — preview only, writes nothing.
- **Action buttons** — Delete, Move, Power off, Detectors off, Clear debug flag, Refresh grid list.

Every **real** write goes through a dry-run preview first, then a confirmation dialog that shows the
exact planned changes and the `.backups` location. Nothing is written without that confirmation.

---

## The save argument

Either a save-folder **name** (resolved under
`%APPDATA%\SpaceEngineers2\AppData\SaveGames`) or a **full path** to the folder containing
`savegame.vrb`.

```powershell
# By name
& $exe "Quick Start Survival" grids

# Or by full path
& $exe "C:\Users\dherm\AppData\Roaming\SpaceEngineers2\AppData\SaveGames\Quick Start Survival" grids
```

---

## Ownership guard — only your grids are touched

The player identity is **derived from the save**, never hard-coded. The player character entity
(`CompositeCharacterServer`) carries an `OwnershipObjectBuilder` whose `Owner` is the player's
identity id; that value is the "player identity". Only grids whose `Owner` equals it are mutated.

- Explicit `--name` / `--id` that targets a **non-player** grid is **always refused** (exit `1`) — that
  grid is not modified. There is intentionally **no `--force` override**.
- If no recognizable player identity exists in the save, all mutating operations are refused outright.
- The `grids` table has a **PLAYER** column (`yes`/`no`) so you can see ownership before acting, and an
  `ownership` diagnostic dumps owner/identity facts (read-only).

This guard is absolute for `delete`, `move`, `power-off` and `detectors-off`. The **debris exception**
below is the one deliberate, delete-only, owner-agnostic carve-out.

---

## Session references and resequencing delete

`sessioncomponents.vrb` holds dense entity-id references used by session bookkeeping (encounters,
procedural-generation state, etc.), sharing the same int id space as `savegame.vrb`. There is no
session guard — the ownership guard above is the only gate, because:

- `move`, `power-off` and `detectors-off` never change entity ids (position writes and bit flips
  only), so grids the session references stay valid. These commands only rewrite `savegame.vrb`.
- `delete` removes session-referenced grids by **resequencing** when `sessioncomponents.vrb` exists:
  entity ids are renumbered across `savegame.vrb` and `sessioncomponents.vrb` in lockstep
  (gap-closing renumber, mirroring what the game itself does on delete). Both files are backed up,
  both are written to temp files, both are re-read and verified, then both are replaced. If either
  verification fails, nothing is touched.
- Requirements: when `sessioncomponents.vrb` exists it must be readable and the flat entity list must
  be parallel to the builder list. Otherwise delete refuses and nothing is modified.
- Known limitation: raw integer entity ids embedded inside component payloads do not go through the
  id-remapping proxy and keep their old values; the game leaves these counts unchanged on delete too.

---

## Grid selection

A grid matches if it meets **ANY** of the given criteria (OR-union). If none are given the tool exits
with a usage error.

| Option | Meaning |
|---|---|
| `--name <text>` | Case-insensitive **substring** match on the grid's display name. Repeatable. |
| `--id <id>` | Grid entity id / debug name. Repeatable. |
| `--beyond <km>` | Grids farther than `<km>` km from the player. |
| `--below-blocks <n>` | Grids with fewer than `<n>` blocks (block count). |
| `--below-pcu <n>` | Alias of `--below-blocks` — still **block count**, not real PCU (see PCU note). |
| `--all` | Every grid. |

> **Substring warning:** `--name "Base"` also matches "My Base", "Base X", etc. Always check the match
> count with `--dry-run` before a real write. If the count is not what you expect, narrow the name or
> use `--id`.

The player position used for distance calculations is the `CompositeCharacterServer` entity in the save.
Distances are in **meters**.

---

## Debris exception (delete-only)

Small, low-PCU grids that are **not** owned by the player can still be swept up by `delete`:

| Option | Meaning |
|---|---|
| `--debris` | Also include small **non-player** grids whose **real PCU** is below the threshold, regardless of owner. **Never** applies to move / power-off / detectors-off. |
| `--debris-pcu <n>` | Debris cut-off in PCU. Valid **1–99** (default **10**); must be strictly under **100**. |

`--debris-pcu` is validated at parse time: anything outside 1–99 (or a non-integer) is a usage error
(exit `1`). Debris grids are identified by their **real per-grid PCU** (see below), compared against the
threshold — a grid is "debris" when its PCU is below the cut-off.

```powershell
# Sweep grids with real PCU below 10 (default), plus your own grids
& $exe "Quick Start Survival" delete --debris --dry-run

# Use a higher cut-off (e.g. PCU below 50)
& $exe "Quick Start Survival" delete --debris --debris-pcu 50 --dry-run
```

---

## The editing commands

Examples use the real save name `"Quick Start Survival"`. Substitute a copied folder path to test
safely first.

### 1. Delete grids

```powershell
& $exe "Quick Start Survival" delete --name "Grinder" --dry-run
& $exe "Quick Start Survival" delete --name "Grinder"

# Several specific grids (OR-union of names)
& $exe "Quick Start Survival" delete --name "Raider Cargo Ship" --name "Six Driller"

# Every grid farther than 5 km from the player
& $exe "Quick Start Survival" delete --beyond 5 --dry-run

# Every grid with fewer than 20 blocks
& $exe "Quick Start Survival" delete --below-blocks 20 --dry-run

# Player grids + small debris (real PCU < 10)
& $exe "Quick Start Survival" delete --debris --dry-run
```

Deleting a grid removes its child entities as well (blocks are nested inside the grid's hierarchy, so
they go with it) and cleans stale hierarchy child references. The tool then re-reads the result and
checks that the removed grids are gone, that nothing still references them by id, and that the
ownership guard held (non-player grids untouched).

### 2. Reposition grids

```powershell
# Move one grid to 500 m from the player (rotation preserved)
& $exe "Quick Start Survival" move --name "Six Driller" --near-player 500

# Move several grids, spread on a spiral within 200 m of the player
& $exe "Quick Start Survival" move --name "Aquila" --near-player 200

# Move a grid to an exact world position (meters)
& $exe "Quick Start Survival" move --id <entity-id> --to 1449929,1539,-4043518
```

`--near-player <m>` places the selected grids around the player. A **single** grid lands exactly `<m>`
meters away; **multiple** grids are spread on a golden-angle spiral from the player out to `<m>` meters.
Rotation is preserved — only the position changes. `move` requires either `--to` or `--near-player`.
The debris exception never applies to `move`.

### 3. Power off grids

```powershell
& $exe "Quick Start Survival" power-off --name "Ion 8 Drill"
& $exe "Quick Start Survival" power-off --beyond 3 --dry-run
```

Sets the grid's `IsTurnedOn` to `false`. This flag lives on the grid component inside `savegame.vrb` —
no other save file is touched.

### 4. Disable ore detectors

```powershell
& $exe "Quick Start Survival" detectors-off --name "Some Base"
& $exe "Quick Start Survival" detectors-off --all --dry-run
```

Sets each ore detector block's `Broadcast` to `false`. If the save contains **no** ore detector blocks,
the tool reports that and writes nothing (exit `0`).

### 5. Clear the debug-menu flag

```powershell
& $exe "Quick Start Survival" clear-debug-flag --dry-run
& $exe "Quick Start Survival" clear-debug-flag
```

Removes the debug-menu flag from the save's `.container-info`. This is the one edit that is not a grid
operation; it still takes a backup first and honors `--dry-run`.

---

## PCU — real values, not a proxy

Per-grid PCU is **not stored** in the save, but this tool computes it **for real** using a per-block PCU
table (`PcUCosts`), rather than approximating it from block counts:

- The table holds **832 single-block composite GUIDs** and **416 inner block-definition GUIDs**,
  generated offline by `PcuProbe` from the game SDK's vanilla content (`GameData\Vanilla\Content`
  `*.def` files — the runtime definition source). Values are `CubeBlockDefinition.PCU`, verified
  against the raw `.def` files.
- Save block entities are keyed by **GUID**, never by display name (size variants share names with
  different PCUs). Blocks not present in the table default to **1 PCU**.
- The **PCU** column in the `grids` table is this real per-grid PCU. The **debris** cut-off
  (`--debris` / `--debris-pcu`) compares against it.
- **`--below-pcu` is still an alias of `--below-blocks`** (block count) — it does **not** use real PCU.
  Use `--debris-pcu` if you want a PCU-based cut-off.

---

## Important caveats

### Residual delete risk (`AttachedToGrid`)
Most references to a grid are hierarchical (its children) and are removed cleanly. However, some
components carry an `AttachedToGrid.ParentGrid` reference that points at a grid entity directly. If you
delete a grid that other entities are attached to, those references can be left dangling. The
post-delete check verifies no remaining entity still references a removed grid **by id** (only when the
removed grid has an id); it cannot catch every possible non-hierarchical reference.
**Recommendation:** before deleting a grid that other things attach to, run `--dry-run`, and consider
moving or powering it off instead of deleting — or verify in-game afterwards.

### Only `savegame.vrb`
Power state, position and ore-detector broadcast all live inside `savegame.vrb`. Nothing else is
modified.

---

## Exit codes

| Code | Meaning |
|---|---|
| `0` | Success (including "nothing to write" cases). |
| `1` | Usage / selection error (no criteria, bad option, invalid `--debris-pcu`, ownership guard refused a non-player grid, missing player position). |
| `2` | Load / write / verification failure — the original is left untouched. |
| `3` | No grids matched the selection criteria. |

---

## Diagnostics (read-only)

```powershell
& $exe "Quick Start Survival" grids          # grid table: name | owner | player | position | blocks | PCU | power | ore-det
& $exe "Quick Start Survival" ownership      # player identity + per-grid owner facts
& $exe "Quick Start Survival" investigate    # structural facts used by delete (roots/children/parallelism)
```

Legacy diagnostic modes also exist (`inspect`, `types`, `identify`, `read`, `write`) — see
`SE2SaveEditor.exe --help`.

---

## Recommended workflow for a real save

1. **Close the game.**
2. Rely on the tool's automatic `.backups` (or make your own copy of the save folder).
3. Run `grids` to see what is there (and confirm the PLAYER column / player identity).
4. Run each intended edit with `--dry-run`; confirm the match count and what would change.
5. Run the real edit — a timestamped backup is taken automatically and its path is printed.
6. Re-run `grids` to confirm the result.
7. If something is wrong, copy the newest `.backups\savegame_*.vrb` back over `savegame.vrb`.