# Issue #17 — Grid Bounding Box: Findings & Implementation

Status: implemented and verified on save copies; ready for PR.
Branch: `feature/issue-17-grid-bbox` (research was on `research/issue-17-bounding-box`, base
`main` @ `2877fa8`; probe WIP @ `c0f3ac2`).

Issue text: *"Determine the grid's bounding box. Determine how SE2 relates a grid to a
position. is it the center point of the grid? when we move it make the distance from the
nearest edge (not the center point of the grid) to the player position. Think about other
issues around the 'move' function."*

---

## 1. What `Position` means (pivot semantics)

`CubeGridObjectBuilder.Position` (read through `WorldTransformComponentObjectBuilder`) is the
grid's **pivot / transform origin — NOT the bounding-box center**.

Evidence:

- **Grid 181** ("Base", the player base) has a `CargoContainer` piece whose relative anchor is
  exactly `(0,0,0)`. The pivot coincides with the first-placed block's anchor.
- **Grid 115** ("Tiny Asteroid Base B") has an `InteriorWallPillarFlat` at exactly `(0,0,0)`.
- **Grids 115 / 116** ("Tiny Asteroid Base B" / "A") share the *same* absolute `Position` — one
  base split into two grids, both keeping the original pivot. The split plane sits at `x≈11.75`.
- **Debris grids** keep original coordinates: grid 123 ("Centerline-H2 Debris") spans
  `z 34→46.25`, grid 176 ("Debris") spans `z -20.25→-15.25` — far from the origin. Debris is not
  re-centered, so the pivot is not the bbox center.
- SE1 lineage: the pivot is the position of the first block placed; SE2 inherits this.

**Consequence:** `Position` cannot be used as the grid's center for distance math. The bounding
box must be computed from the piece anchors.

## 2. Placement lattice

- SE2 unified grid: placement lattice = **0.25 m** (SE2 wiki). Block size tiers: 0.25 / 0.5 /
  2.5 m and up.
- Empirically: every observed `ChildTransform` relative anchor across grids 115, 116, 123, 176,
  181 is a multiple of `0.25`.
- The pivot lies on the lattice (it is the first block's anchor).

## 3. Block sizes — where they come from

**No size field exists anywhere.** Verified on every type inspected:

- `CubeBlockDefinitionObjectBuilder`: `Guid`, `UIData.Name`, `Icon`, `PlacerDefinition`, `Recipe`,
  `BlockKind`, `PCU` — no size.
- `BlockModelComponentDefinitionObjectBuilder`: Model GUID, `Dummies`, fracture/damaged/build-
  progress models — no size. (A dummy at `Y=1.4` hints at the pillar's vertical extent but is not
  a bbox field.)
- `PrefabBindingDefinitionObjectBuilder`: `Guid`, `ServerComposite`, `ClientPrefab` — no size.
- `CubeGridObjectBuilder`: `DisplayName`, `IsDampening`, `IsTurnedOn`, `AreLightsOn`,
  `DelayInitSyncOps`, `SpawnedFromSplit` — no size, no center, no lattice field.
- Block entities themselves carry no size field.

**Size is encoded in the defName suffix, in centimeters:**

| defName | suffix | size |
|---|---|---|
| `InteriorWallPillarFlat250` | 250 | 2.5 m |
| `PowerBattery50` | 50 | 0.5 m |
| `DetailingSlope25` | 25 | 0.25 m |
| `CargoContainer150 / 250 / 750` | 150 / 250 / 750 | 1.5 / 2.5 / 7.5 m |

Empirical confirmation from grid 115 piece anchors (adjacent, touching pieces):

- Pillar stack `Δ = 2.5 m` (pillars at `y = 0, 2.5, 5.0` and `y = -12, -9.5, -7`) → 250 = 2.5 m.
- Battery pair `Δ = 0.5 m` (`z = -1, -0.5`; `y = 1, 1.5`) → 50 = 0.5 m.
- DetailingSlope pair `Δz = 0.25 m` → 25 = 0.25 m.
- These match the wiki size tiers (0.25 / 0.5 / 2.5+). **Suffix units = centimeters.**

**The save stores the composite GUID, not the def GUID.** The field dump shows block entities
referencing `1516e120-…` (= the `HandrailCorner250` composite; grid 115 has exactly 3 of them).
The def GUIDs (`11faa436`, `a9c2652e`) are absent from the save.

**Resolution chain:**

```
block entity composite GUID
  → pcu-research\data\composites.tsv  (col1 = composite GUID)
  → col3 = defName  e.g. "HandrailCorner250_StructuralCubeBlockDefinition"
  → trailing numeric suffix  → centimeters → meters
```

Caveats:

- `UIData.Name` carries **no** size suffix ("InteriorWallPillarFlat", "DetailingSlope") — the size
  must come from the mined `defName`, not the UI name.
- Of 832 composites, **648 have a size suffix; 184 do not** (family/type defs such as
  `ArmorHeavyCubeBlockDefinition`, plus the base `CargoContainer`). Those need a fallback.
- The size table can be mined from `composites.tsv` the same way `PcUCosts.cs` mines PCU.

**Fallback policy (safe direction):** overestimating a piece size lands the grid *farther* than
requested (safe — no collision); underestimating lands it *closer* (collision risk). Unknown sizes
should err generous. Proposed default: **2.5 m** (largest standard structural tier), documented as
tunable.

## 4. World bounding-box formula

For each piece `p` with local anchor `a_p` (composed through the `ChildTransform` chain) and
physical size `s_p`:

```
world_corner = Grid.Position + R_grid · ( a_p + R_local · c )      c ∈ {±s_p/2}^3   (8 corners)
bbox         = min/max over all world corners
```

Because grids can be rotated (grid 115 has a non-identity quaternion
`(-0.126, -0.453, 0.820, W=0.325)`), the bbox must be computed over the **8 oriented corners** of
each piece and then AABB min/max'd in world space — not a naive anchor min/max.

- The anchor-only bbox (what the probe measures) undercounts extent by up to one piece size per
  direction. The physical bbox must add the half-sizes.
- Grid 115 anchor bbox: min `(-2.75, -12, -6)`, max `(11.5, 8, 1.25)`, extent `(14.25, 20, 7.25)`.
  The physical bbox is larger by up to one piece size per axis.

**RESOLVED — anchor convention: MIN-CORNER.** A piece anchor is the block's minimum corner; the
block extends in the positive direction per axis: extent = `a_p … a_p + s_p`. Encoded as
`SaveEngine.AnchorIsMinCorner` (public const, documented, one-line flip to center/max if ever
needed).

Evidence chain, strongest first:

1. **Structural (primary):** the reference editor's `GridShaper.cs`
   (`SpaceEditor_ref\Algorithms`) indexes grid cells from the **min corner extending positive** —
   same engine lineage as the save format. Its ShapeDB uses exactly the 2.5 / 0.5 / 0.25 m tiers.
2. **Lattice (rules out center-anchor for 0.25 m):** across 184 grids / 59,501 pieces, per-axis
   anchor coordinates land on the 0.25 m lattice 178,500 times (of 178,503 = 59,501 × 3 axes),
   half-lattice 0, off-lattice 3. Per-size adjacency residues: 0.25 m → 2,169 corner / 0 center /
   0 other.
3. **Pairwise delta-vote:** min 8, max 6, center 2, none 45 (61 informative pairs) — leans min.
   (0.5 m residues are ambiguous: 8,451 corner / 9,159 center, because 0.5 pieces neighbor smaller
   0.25 detail pieces; 2.5 m: 714 / 717 / 2,700 other, since 2.5 pieces often neighbor smaller
   pieces and the anchor lands mid-face.)
4. **Overlap test — INCONCLUSIVE, documented:** 1,126,920 grid-pair overlap counts were near-
   identical under each hypothesis (min 1,194 / max 1,141 / center 1,168 overall; non-debris
   1,025 / 979 / 997). Keen's own content contains genuine interpenetrations (top offenders: grid
   190 "Raider Cargo Ship" 641, grid 1128 "Nova35 Shipwreck" 498, grid 184 "Blockade Runner" 618),
   so overlap cannot discriminate. Grid 181 ("Base") is overlap-free under all three hypotheses.
   No further runs were spent on this discriminator.

## 5. Subgrid transform composition

- Piece world position must compose the `ChildTransform` chain:

```
world = Position_grid + R_grid · ( a_sub + R_sub · a_piece )      (piece inside subgrid `sub`)
```

- The sampled grids (115, 116, 123, 176, 181) are all depth-1 (no subgrids), but the implementation
  must handle arbitrary depth. The probe already walks with a depth cap of 64 and records a DEPTH
  column; the bbox formula must use composed transforms, not raw relative anchors.

## 6. Move semantics (resolved — user decision)

The old pivot-based `CmdMove` (exact-coords `--to`, pivot-distance fan) was replaced:

- **`--to <x,y,z>` is edge-based** (user override of the earlier pivot recommendation): the grid's
  rotated **local min corner** is placed at the target. Implementation: rotate the local box min
  corner by the grid quaternion, `Position = target − R·lo`. Rotation is kept.
- **`--near-player <D>` is nearest-edge:** each grid is placed along a golden-angle fan direction
  `d = (cos a, 0, sin a)`, `a = i·2.39996…`; the 8 rotated box corners are projected onto `d` and
  `Position = player + (D − pMin)·d`, so the **nearest edge lands exactly D meters** from the
  player point. Verified: D=100 → measured gap 100.0 m; D=250 → 250.0 m.
- **Player position** = the `CompositeCharacterServer` transform origin point. (The character
  capsule extent remains an ambiguity — the point is used; noted, unchanged.)
- Multi-select `--to` warns that the selected grids will stack at the same spot.
- Orientation fallback: if the grid quaternion is unreadable, identity is assumed with a warning.

## 7. Related issues discovered during research

- **Subgrid-count bug:** the `ListGridBlocks` callback (SaveEngine.cs L2894) has no depth guard, so
  the root grid is counted as a subgrid — the displayed "Subgrids" is always ≥1. *Live evidence:*
  grid 115's field dump shows `subgrids: 1`, but the grid actually has 0 subgrids (the bbox probe
  correctly reports `subgrids=0`).
- **Detailing* inclusion policy:** `GridInfo.Blocks`/PCU counts only exact-type
  `Breakable`/`Powerable` pieces, excluding `CubeBlockObjectBuilder` pieces such as
  `DetailingSlope`/`DetailingCube`. Grid 115: the probe sees **69** pieces vs GridInfo **55**
  blocks → diff = DetailingSlope (10) + DetailingCube (4). The bbox must include *all* piece types
  (Detailing* included), unlike the block count.
- **Duplicate pieces in grid 116:** two `InteriorWallPillarSlope` entities at identical anchors
  (`(12,-14.25,-4.5)` and `(12,-11.5,-4.5)`, each twice) — a split artifact. Harmless for the bbox
  (duplicated identical corners don't change min/max), but worth noting for block counts.
- **Rotated-grid AABB:** grids with non-identity rotation (e.g. 115) require the 8-corner
  computation, not a naive anchor min/max.
- **Piece-size fallback:** the 184 composites without a size suffix need the generous-default policy
  (§3).

## 8. Open questions — resolved

1. **Anchor convention:** MIN-CORNER, locked (§4 evidence chain). One-line flip:
   `SaveEngine.AnchorIsMinCorner`.
2. **`--to` semantics:** edge-based — local min corner placed at the target (user decision, §6).
3. **Default size:** 2.5 m (`PcUResearch.BlockSizes.DefaultSizeMeters`), applied per-piece with a
   warning naming the unknown count per grid; pending explicit user confirmation of the value.
4. **Exact vs safe bbox:** shipped exact under min-corner with the generous 2.5 m fallback — unknown
   sizes err generous (lands farther, never collides).

## 9. Implementation & verification (this branch)

- `bbox --grid <index|name>`: anchor-position table + a WORLD-SPACE section (grid-local box,
  orientation quaternion, world min/max/extent/center, block count, unknown-size note).
- `move` rewritten edge-based (§6); dry-run prints the local box, orientation and computed target.
- Shared issue-17 logic lives in `Core\SaveEngine.cs` (`AnchorIsMinCorner`, `TryComputeGridLocalBox`,
  `TryReadGridOrientation`, `RotateByQuat`, `DirectChildrenOf`) so the GUI shares it; `Program.cs`
  reaches it via `using static`. `Core\BlockSizes.cs`: ~666 composite GUIDs → meters (0.25 / 0.5 /
  2.5 tiers, lowercase GUID keys), `DefaultSizeMeters = 2.5`.
- Reflection rule kept: FIELD READS ONLY in probe code (property getters can crash the CLR with
  0x80131506). The quaternion walk starts at the `TransformWithEulerHint` **field** value;
  `TryReadXYZW` requires X/Y/Z/W all present, so a `Vector3D` (no W) is never mistaken for a
  quaternion.

Verified on `%TEMP%\se2_bbox_probe` copies (live save untouched):

- Clean build via `deploy.ps1`: 0 errors, 1 pre-existing warning (CS8669 in BlockSizes.cs).
- Grid 181 ("Base", 60 blocks): local box `(-6.250, -1.250, -52.250) .. (18.750, 13.500, 50.250)`,
  orientation `(-0.4888, -0.2076, 0.6362, 0.5596)`, world extent `(97.686, 56.108, 66.391)`.
- Move dry-run local box matches the bbox output exactly; hand-computed `--to 0,0,0` target
  `(-44.6, 20.1, 19.3)` matches the tool's computed position.
- Real move on throwaway copy (`%TEMP%\se2_bbox_move`): `--near-player 250` → position
  `(4333720.7, 518.9, -2154332.3)`; reload shows identical extent and rotation, nearest edge
  exactly 250.0 m from the player; backup written; non-player grids verified untouched.

---

### Probe artifacts (reusable)

- Probe copy: `%TEMP%\se2_bbox_probe` (savegame.vrb 1,007,213 B + sessioncomponents.vrb 5,409,490 B;
  184 grids; player at `4333420.2, 518.9, -2154332.3`).
- Outputs: `%TEMP%\bbox_115.txt`, `bbox_116.txt`, `bbox_123.txt`, `bbox_176.txt`, `bbox_181.txt`,
  `blocks_115.txt`, `blocks_115_fields.txt`.
- Size source: `pcu-research\data\composites.tsv` (832 composites; col1 composite GUID, col2 def
  GUID, col3 defName, col4 PCU, col5 type).