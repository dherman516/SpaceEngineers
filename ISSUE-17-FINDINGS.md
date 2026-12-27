# Issue #17 — Grid Bounding Box: Research Findings & Design Proposal

Status: research complete, awaiting approval before implementation.
Branch: `research/issue-17-bounding-box` (base: `main` @ `2877fa8`; probe WIP @ `c0f3ac2`).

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

**Open item — anchor convention (center vs min-corner):**

- *Center-anchored:* extent = `a_p ± s_p/2`.
- *Corner-anchored:* extent = `a_p … a_p + s_p`.
- Evidence leans **corner/min-anchored**: the `InteriorWallPillarFlat250` block-model dummy sits at
  `Y=1.4`, which only fits inside a 2.5 m pillar if the model origin is at the bottom. Not
  conclusive.
- Impact: the convention shifts the bbox by half a piece size per axis, changing where the
  "nearest edge" lands. **Verify empirically during implementation** (read a model's bounding box,
  or place two known-size blocks adjacently and measure).

## 5. Subgrid transform composition

- Piece world position must compose the `ChildTransform` chain:

```
world = Position_grid + R_grid · ( a_sub + R_sub · a_piece )      (piece inside subgrid `sub`)
```

- The sampled grids (115, 116, 123, 176, 181) are all depth-1 (no subgrids), but the implementation
  must handle arbitrary depth. The probe already walks with a depth cap of 64 and records a DEPTH
  column; the bbox formula must use composed transforms, not raw relative anchors.

## 6. Proposed move semantics

Current `CmdMove` (SaveEngine.cs L434–497):

- `--to <x,y,z>`: sets `Position` to exact coords (pivot semantics).
- `--near-player <m>`: fans grids horizontally (golden-angle fan, radii `r = maxR·(i+1)/count`,
  angle `a = i·2.39996…`, Y fixed to the player's Y), placing each **pivot** at distance `r` from
  the player. This is the center-point semantics issue #17 must replace.

Proposal:

- **Nearest-edge semantics for `--near-player`:**
  1. Compute the grid's world bbox (physical, per §4).
  2. Find the nearest point `N` on the bbox to the player position `P`.
  3. Target: distance from nearest edge to `P` = `D` (the `--near-player <D>` value).
  4. Translate the grid along the `N→P` ray so the nearest-edge distance becomes exactly `D`.
  5. Translation only — keep the grid's rotation.
  6. Keep the golden-angle fan for distributing *multiple* grids (direction only); replace the
     pivot-distance placement with edge-distance placement.
- **Player position** = the `CompositeCharacterServer` transform origin point. (The character
  capsule extent is an ambiguity — use the point; noted as an open question.)
- **`--to`:** recommend keeping pivot semantics (sets `Position` exactly). Flag as an open question
  — should `--to` also become edge-based, or stay pivot-based?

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

## 8. Open questions for the user

1. **Anchor convention** (center vs min-corner): resolve empirically during implementation, or is
   the answer known?
2. **`--to` semantics:** keep pivot-based, or also make it edge-based?
3. **Default size** for the 184 suffix-less composites: 2.5 m acceptable, or a different generous
   default?
4. **Exact vs safe bbox for v1:** exact (requires resolving the anchor convention) or a safe
   over-approximation (anchor bbox + generous margin) to ship first?

---

### Probe artifacts (reusable)

- Probe copy: `%TEMP%\se2_bbox_probe` (savegame.vrb 1,007,213 B + sessioncomponents.vrb 5,409,490 B;
  184 grids; player at `4333420.2, 518.9, -2154332.3`).
- Outputs: `%TEMP%\bbox_115.txt`, `bbox_116.txt`, `bbox_123.txt`, `bbox_176.txt`, `bbox_181.txt`,
  `blocks_115.txt`, `blocks_115_fields.txt`.
- Size source: `pcu-research\data\composites.tsv` (832 composites; col1 composite GUID, col2 def
  GUID, col3 defName, col4 PCU, col5 type).