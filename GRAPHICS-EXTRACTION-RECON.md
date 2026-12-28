# Graphics Extraction Recon (Space Engineers 2 content)

Follow-up research for issue #17: can block/mesh graphics be extracted from the game's
content files offline (no game running), and what does the pipeline look like?

Everything marked **VERIFIED** below was confirmed by actually parsing files with a
throwaway .NET 9 probe app (pattern described at the end). Locations:

- Content root: `D:\SteamLibrary\steamapps\common\SpaceEngineers2\GameData\Vanilla\Content`
- Game DLLs: `D:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2`

## 1. Content layout

Top-level directories (file counts from `contentcache-mapping.tsv`):

| Dir | Files | Notes |
|---|---|---|
| Blocks | 6138 | Block definitions, models, icons |
| Armors | 1355 | Armor plate models/defs |
| Environment | 4122 | Planets, brushes, voxels, biomes |
| Procedural | 6360 | Planet generation data |
| System | 3095 | System/equipment defs |
| Characters / CharacterTools | 2585 / 727 | Character models, animations |
| Components | 564 | Component defs |
| Items | 572 | Item defs |
| BlockMaterials | 622 | PBR material definitions |
| Materials / Textures / Decals | 12 / 44 / 207 | Raw texture assets |
| Templates / MainMenuData / UI / Colonization | 857 / 1031 / 1005 / 607 | Misc |

Root files: `contentcache-mapping.tsv` (3.8 MB), `contentcache.vrb`,
`contentcache_reference.vrb`, `definitionsets.vrb`.

TSV format: `GUID <TAB> Content <TAB> RelativePath`. It is the authoritative
GUID → file mapping for everything under Content.

## 2. File formats and container family

Extension histogram (TSV): `.def` 20431, `.dds` 5124, `.vrm` 1497, `.png` 1118,
`.vra` 757, `.loc-texts` 417, `.armside` 262, `.vx2` 182, `.armblock` 87,
`.sbm` 72, `.scm` 29, `.wmv` 13, `.bank` 7, `.vrb` 3, `.hkt` 2.

- `.def` — plain JSON text starting `{  "Bundles":` (VERIFIED).
- `.dds` — standard DDS (VERIFIED by magic).
- `.vrm`, `.vra`, `.sbm`, `.scm`, `.vx2`, `.armblock`, `.vrb` — **all share the magic
  `56 52 33 42 01 00 00 00` ("VR3B")**, the same container family as `savegame.vrb`
  (identical header). VERIFIED.
- `.hkt` — Havok collision data; out of scope.

**Root-chunk type fingerprints** (VERIFIED by requesting the wrong chunk type and
reading the incompatibility message the parser emits):

| Extension | Root chunk type |
|---|---|
| `.vrb` (savegame) | `Keen.VRage.Core.Game.Systems.EntityBundle` |
| `.vrm` | `Keen.VRage.Core.Model.Data.ModelData` (VRage.Core.dll) |
| `.vra` | `Keen.VRage.Animation.Client.Resources.Data.ClipData` |
| `.sbm` | `Keen.VRage.Voxels.Storage.Bitmaps.PlanetBitmaps.PlanetBitmapHeader` |
| `.scm` | `Keen.VRage.Voxels.Storage.Bitmaps.PlanetCubemapHeader` |
| `.vx2` | `Keen.VRage.Voxels.Storage.StreamedOctree.StreamedOctreeStorage+Header` |
| `.armblock` | `Keen.VRage.Game.Armor.Data.ArmorBlockModel` |
| `contentcache.vrb` | `Keen.VRage.Library.Filesystem.ContentCache.ContentBlobData` |
| `definitionsets.vrb` | `Keen.VRage.Library.Definitions.DefinitionSetCollection` |

## 3. GUID → path resolution chain (VERIFIED end-to-end)

For the antenna example (block GUID `5a6f0490-37fc-4ab8-aa2a-89e5be94829d`):

```
save block entity
  -> block definition GUID          (DefinitionGuidOf, already in SaveEngine)
  -> TSV lookup                     -> Blocks\Antennas\Antennas\150\*.def
  -> _BlockModelDefinition.def      -> Model "{G}5a6f0490-..."
  -> TSV lookup                     -> Blocks\...\150\Models\NonFractured\Antenna150.vrm
  -> parse .vrm                     -> vertices, indices, colliders, materials
  -> MaterialAssignments GUIDs      -> TSV lookup -> BlockMaterials\*.def (PBR)
  -> PBR def texture {G} GUIDs      -> TSV lookup -> *.dds / *_add.dds / *_cm.dds / *_nr.dds
```

Note the `{G}` prefix on GUID references inside `.def` JSON (e.g. `"Model": "{G}5a6f..."`).

## 4. `.def` JSON structure

```json
{
  "$Bundles": { "System.Runtime": "1.0.0.0", "VRage": "2.0.1.4600" },
  "$Type": "Game2:Keen.Game2.Simulation.WorldObjects.CubeBlocks.Models.BlockModelComponentDefinitionObjectBuilder",
  "$Value": { "Guid": "...", "Model": "{G}...", "Dummies": [ ... "$DeltaEncoded" ... ] }
}
```

Per-block folders are double-nested: `Blocks\<Category>\<Category>\<Size>\`, containing
`<Name>.def` (prefab binding), `_BlockModelDefinition.def`, `_BreakableBlockDefinition.def`,
`_PowerableBlockDefinition.def` (or CubeGrid variants), `_Client.def`, `_Server*.def`,
`_BlockMaterialSwapperDefinition.def`, `_Icon.png`, `LODMaterial\<Name>_LastLOD.def` +
texture triplets, and `Models\{NonFractured,Fractured,Deformed}\*.vrm`.

## 5. `.vrm` model file internals (VERIFIED by parsing Antenna150.vrm)

Archive chunk table (12 chunks):

```
[Main], Collider, PreciseCollider, PreciseColliderAux,
Vertex_0, Mesh_0, Vertex_1, Mesh_1, Vertex_2, Mesh_2, Vertex_3, Mesh_3
```

Read via the same parser stack used for saves:

```csharp
SaveEngine.PushGameMetadataContext();
using var fs = File.OpenRead(vrm);
using var ctx = SaveEngine.MakeReadContext(fs);          // both helpers are public
using var reader = new BinaryArchiveReader(ctx);
var model = reader.ReadMainChunk<ModelData>();            // [Main] chunk
reader.ReadChunk<VertexData>("Vertex_0");
reader.ReadChunk<MeshData>("Mesh_0");
```

`ModelData` (struct, VRage.Core.dll) fields:

- `BoundingBox` (local, **meters**): Antenna150 = (-0.126, -0.626, -0.126) .. (0.126, 0.875, 0.126) — Y extent 1.501 m matches the 150 cm block size.
- `BoundingSphere`
- `MaterialAssignments`: `Dictionary<MeshMaterialId, Guid>` — 8 entries for the antenna; every value GUID resolves in the TSV (e.g. `Antenna150_LastLOD` → `Blocks\...\150\LODMaterial\Antenna150_LastLOD.def`, `BrushedMetal` → `BlockMaterials\BrushedMetal.def`).
- `MaterialStateOverrides`: empty here.
- `LODs`: 4 entries, only `Distance` (0, 5.01, 10.02, 20.05) — geometry lives in the named chunks, not in ModelData.

`VertexData` (chunk `Vertex_N`): `Vertices Vector3[10018]`, `Normals Byte4[]`,
`Tangents Byte4[]`, `TexCoords HalfVector2[]`, `TriangleIndices Int32[28074]` (9358 triangles).

`MeshData` (chunk `Mesh_N`): `Parts[7]` with `PartId`, `Material` (MeshMaterialId),
`IndicesCount`; `Sections` empty for this file.

So a complete offline mesh export (positions + indices + normals + UVs + material
assignments, in local meters) is feasible with the existing reader stack.

## 6. Materials → textures

`BlockMaterials\BrushedMetal.def` is a `PBRMaterialDefinitionObjectBuilder`:
`ColorMetalTexture`, `NormalRoughnessTexture`, `ExtensionsTexture` as `{G}` GUIDs,
plus `DefaultState` GUID. LOD materials follow the same pattern with `_add/_cm/_nr`
DDS triplets in the block's `LODMaterial` folder. All GUIDs resolve via the TSV.

## 7. What is NOT yet done

- `.vra` (animations), `.sbm`/`.scm`/`.vx2` (voxel/planet data), `.armblock` (armor
  meshing): root types known, contents not parsed — out of scope unless needed.
- No code shipped yet: this recon is feasibility only. The probe app is throwaway.
- Fractured/Deformed variants exist per block but were not separately inspected.

## 8. Reproducing (probe app pattern)

A minimal net9 console app referencing `dist\SE2SaveEditor.Core.dll` + the Game2 DLLs
(`Private=false`), calling `CoreEnv.Initialize()` then parsing. Traps learned:

- Call the parse inside a `[MethodImpl(MethodImplOptions.NoInlining)]` separate method —
  otherwise Main's JIT resolves game types before the assembly resolver is hooked.
- `SaveEngine.DeserializeBundleFile` hardcodes `EntityBundle`; for other VR3B files use
  `PushGameMetadataContext` + `MakeReadContext` + `BinaryArchiveReader` + `ReadMainChunk<T>`.
- Reflection from PowerShell into net9 assemblies is a dead end (stack overflow /
  System.Runtime load failures); use compiled probes.