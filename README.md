# SE2 Save Editor

An **offline editor for Space Engineers 2 save files.** It reads **and writes** `savegame.vrb`
directly — no game launch required — to inspect and repair grids, cut power, silence ore detectors, and
move or delete structures. Every write is protected by automatic backups, a `--dry-run` preview, and a
hard ownership guard.

**It never starts the game.** Power state, position, and ore-detector broadcasts live on the grid
component inside `savegame.vrb`, so the tool edits them in place.

## Highlights

- **Read & write** the save offline — no game process, no in-game UI.
- **Grid operations** — list, delete, move (player-relative or absolute), power off, ore-detector off.
- **Per-block diagnostics** — `blocks` shows each block's integrity and fractures, and whether a grid is
  perfect.
- **Safety by construction** — a timestamped `.backups` copy before every write, `--dry-run` writes
  nothing, a verify-before-replace pipeline, and only **player-owned** grids are ever modified (no
  `--force`).
- **Three flavors, one solution** — a Core library, a CLI, and a WinForms GUI sharing the same logic.

## The three pieces

| Piece | What it is |
|---|---|
| **Core** (`SE2SaveEditor.Core`) | The save reader/writer and all editing logic (class library). |
| **CLI** (`SE2SaveEditor.exe`) | The command-line tool. |
| **GUI** (`SE2SaveEditor.Gui.exe`) | A thin WinForms window over the same Core library. |

## Requirements

- **Windows** (the GUI is WinForms) and the **.NET 9 SDK** to build.
- A **Space Engineers 2 install** — the editor references the game's `VRage.*` / `Game2.*` assemblies in
  place (they are not bundled). The install location defaults to
  `D:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2`; override it with the `Game2Dir` environment
  variable or a `Game2Dir.local.props` file.

## Build & run

Build and deploy every flavor together — one solution covers Core + CLI + GUI:

```powershell
dotnet build SE2SaveEditor\SE2SaveEditor.sln -c Release   # builds all three projects
& SE2SaveEditor\deploy.ps1                               # publishes both exes into SE2SaveEditor\dist\
```

The deployed binaries land in `SE2SaveEditor\dist\`:

- `SE2SaveEditor.exe` — the CLI
- `SE2SaveEditor.Gui.exe` — the GUI

Report the version with `SE2SaveEditor.exe --version` (the GUI shows it in its title bar). The version is
set once in `Directory.Build.props` at the repo root.

## Quick start (CLI)

```powershell
$exe = "SE2SaveEditor\dist\SE2SaveEditor.exe"

# 1. List the grids (read-only)
& $exe "Quick Start Survival" grids

# 2. See what a delete WOULD do (writes nothing)
& $exe "Quick Start Survival" delete --name "Grinder" --dry-run

# 3. Actually delete it (a backup is taken automatically first)
& $exe "Quick Start Survival" delete --name "Grinder"
```

## GUI

`SE2SaveEditor.Gui.exe` opens a WinForms window over the same Core library: pick a save, view the grid
list, select grids, preview an edit with a dry run, then apply it — the same safety rules as the CLI. A
full walkthrough is in [USAGE.md](USAGE.md).

## Commands

The shape is `SE2SaveEditor.exe <saveName|path> <command> [options]`. Full reference in
**[USAGE.md](USAGE.md)**:

| Command | What it does |
|---|---|
| `grids` | List grids: name, owner, player?, position, blocks, PCU, power, ore-det, drills, damaged, distance. |
| `blocks` | Per-block integrity / fracture breakdown, and whether the grid is perfect. |
| `delete` | Remove grids by name, id, distance, or selection. |
| `move` | Reposition grids — absolute offset or relative to the player. |
| `power` / `ore-det` | Turn off a grid's power or ore-detector broadcast. |
| `subsaves` / `session` | List sub-saves; inspect the session's grids and characters. |
| `clone` | Copy a save under a new display name (source untouched). |

Diagnostics: `ownership`, `investigate`, `findstring`, `session-roundtrip` (see `--help`).

Global options: `--dry-run`, `--subsave`, `--gamedir`. Exit codes: `0` success, `1` usage/selection,
`2` load/write/verify failure, `3` no grids matched.

## Safety model

The short version — details in **[USAGE.md](USAGE.md)**:

- **A timestamped backup is taken before every write** into `<saveDir>\.backups\`.
- **`--dry-run` prints exactly what WOULD change and writes nothing.** Run it first.
- **Verify-before-replace:** the edited bundle is written to a temp file, re-read and verified, then the
  original is backed up and replaced. If verification fails, the original is left untouched.
- **Ownership guard:** only grids owned by the player identity resolved from the save are mutated. There
  is no `--force`. Small non-player grids (`--debris`) are only ever *reported*, never deleted.
- **Test on a copy** before touching a real save.

## Project layout

```
SE2SaveEditor/
├── Core/                  # SE2SaveEditor.Core — reader/writer + editing logic
├── Gui/                   # SE2SaveEditor.Gui — WinForms front-end
├── Program.cs             # CLI entry point
├── SE2SaveEditor.csproj   # CLI project
├── SE2SaveEditor.sln      # solution: Core + CLI + GUI
├── Directory.Build.props  # single version source
├── deploy.ps1             # build + publish both exes into dist\
├── USAGE.md               # full CLI/GUI usage reference
├── ANALYSIS.md            # how the save format was reverse-engineered
└── Old Scripts/           # reference in-game SE1 scripts (never compiled)
```

## Documentation

- **[USAGE.md](USAGE.md)** — the full command reference, the GUI walkthrough, and the safety model.
- **[ANALYSIS.md](ANALYSIS.md)** — how the `.vrb` save format and the editing targets were worked out.

---

*Version 1.0.0 — see `Directory.Build.props`.*