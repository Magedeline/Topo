# ProceduralLevel: ML room generation for Celeste (Everest)

A pipeline that learns room terrain from existing Celeste maps and generates new room layouts in-game:

```
.bin maps ──dataset.py──> dataset.pt ──train_and_export.py──> celeste_room_gen.onnx ──> Everest mod (ONNX Runtime, CPU)
```

| Part | File |
|---|---|
| Map parser + dataset builder | `training/dataset.py` |
| Model, training, ONNX export | `training/train_and_export.py` |
| Inference, post-processing, reachability | `mod/Source/RoomGenerator.cs` |
| Everest hook into room loading | `mod/Source/ProceduralLevelModule.cs` |
| Mod project, native libraries, model copy | `mod/ProceduralLevel.csproj`, `mod/everest.yaml` |
| Out-of-game test harness | `tests/` (+ `training/export_rooms.py`) |

## 1. Build the dataset

```powershell
cd training
pip install torch onnx onnxruntime
python dataset.py --celeste "C:\path\to\Celeste" --out dataset.pt
```

This reads `Content/Maps` and every map in `Mods` (folders and `.zip` archives). Each room is cut into 40×23 tile screens. The output tensors:

- `inputs (N, 3, 23, 40)`: doorway mask, platform anchor mask, Gaussian noise
- `targets (N, 23, 40)`: 0 air, 1 primary solid (`'1'`), 2 secondary solid (`'3'`), 3 hazard
- `edge (N, 23, 40)`: perimeter tiles that are real room edges. Seams between screens of a bigger room are excluded, so the border loss doesn't seal them.

- `style (N,)`: the room's terrain style, which the model is conditioned on:

  | Style | Vanilla chapters | Tilesets (`ForegroundTiles.xml` ids) |
  |---|---|---|
  | indoor | Forsaken City, Old Site, Celestial Resort, Mirror Temple, Core | `3 4 5 6 7 8 9 a c d e k` (snow, girder, tower, stone, cement, rock, wood, pool, temple, core) |
  | outdoor | Prologue, Golden Ridge, Reflection | `1 b f g G h l` (dirt, cliffside, reflection, grass) |
  | summit (open space) | Summit, Farewell | `i j m n` (summit, lost levels, sci-fi) |

  Vanilla chapters get their chapter's style whatever tiles a room borrows (most Summit rooms reuse earlier chapters' tilesets). Other maps use the style whose tilesets make up at least half of the room, else of the whole map, else none (-1). Crops without a style train the model's "no style" case.

Doorways are air tiles on real room edges. Anchors are the floor tiles under each side door (3 tiles deep into the room) and under player spawns. Crops that are almost empty or almost solid are dropped. Duplicate crops are removed. Horizontal flips double the set.

**Hazards come from entities, not tiles.** In Celeste, spikes and spinners are entities, and in vanilla `ForegroundTiles.xml` the character `'k'` is the Core tileset. So the hazard class is drawn from `spikes*` / `triggerSpikes*` and spinner entities. Mapping `'k'` to hazards would teach the model that Core walls are hazards. If your tileset really uses a character for hazards, pass `--hazard-chars k`. Tileset characters other than `'1'` and `'3'` count as primary solid.

## 2. Train and export

```powershell
python train_and_export.py --data dataset.pt --epochs 12 --out celeste_room_gen.onnx
```

- **Model:** a fully convolutional net of dilated residual blocks (about 150k parameters, receptive field about 77 tiles). It has no strided down/up-sampling, so any H×W works without shape arithmetic in the graph.
- **Input:** 6 channels: doorways, anchors, noise, then three style planes (one-hot indoor / outdoor / summit, filled across the room; all zero = no style). 15% of training samples drop their style (`--style-drop`), so the model also works without one. The mod still runs an older 3-channel model, without styles.
- **Loss:** class-weighted cross-entropy, plus a border penalty (real edges solid, doorways air), plus a connectivity penalty (2-tile doorway throats open, anchors solid).
- **Export:** `torch.onnx.export`, opset 17, dynamic `batch`/`height`/`width` on `input` and `logits`. The script checks the graph with ONNX Runtime at 23×40, 46×80, 23×120 and 30×52 and compares the results with PyTorch.

## 3. Build and install the mod

```powershell
cd mod
dotnet build -c Release                         # Celeste from CELESTEGAMEPATH, else ..\..\..\celeste
dotnet build -c Release -p:InstallToMods=true   # also copies to <Celeste>\Mods\ProceduralLevel
```

`bin/` gets `ProceduralLevel.dll`, `Microsoft.ML.OnnxRuntime.dll`, `celeste_room_gen.onnx` and `lib-native/<rid>/` (`onnxruntime.dll`, `libonnxruntime.so`, `libonnxruntime.dylib` for x64 and arm64). Mod folders aren't on the OS library path, so the module points ONNX Runtime's P/Invokes at `lib-native/<rid>/` with `NativeLibrary.SetDllImportResolver`. For a zipped mod, it first extracts the library to `Mods/Cache/ProceduralLevel`.

## 4. Use it in a map

1. In Lönn, make a room named `procgen…` (the prefix is a setting).
2. Draw only its outer wall, leaving gaps where the exits are. Add a player spawn if wanted. A room left completely empty takes its doorways from the open edge tiles of the rooms it touches. Next to a room that is empty too, the opening is a normal doorway (the bottom 5 tiles of a side, the middle 6 of a top or bottom edge), and an empty room bigger than 1.5 screens is generated one screen at a time, each section continuing from the openings the one before it left.
3. Every time the chapter loads (start or retry), the hook on `LevelLoader`'s constructor regenerates the room. This runs before the loading thread autotiles `LevelData.Solids` with `ForegroundTiles.xml`, so edges, corners and collision come from the game itself. Hazards become vanilla `spikesUp/Down/Left/Right` entities.
4. Generation always starts from the authored room, never from the previous generation. If none of the 10 attempts passes the reachability check (re-rolling stops after 300 ms), the authored room is kept and a warning is logged.
5. **Big rooms are regenerated in sections**, so they keep their overall shape instead of turning into one model-sized mess:
   - A room with terrain over **SectionScreens** (Mod Options, default 4 screens of 40×23 tiles) is cut into screen-sized sections. Up to **MaxSections** (default 6) get new terrain. Only sections with both terrain (5%+) and open space (10%+) qualify, so open sky and solid rock stay as authored.
   - Each section is generated as its own small room: its doorways are the room's real doorways on room edges, and the authored openings on seams. A 2-tile seam band keeps the authored terrain, so shapes carry on across section edges. Small new islands (under 12 tiles) and sealed air pockets (under 6) left in a section are removed. New tiles use the section's own two most common tileset characters.
   - Entities keep their ground: every entity's box and node path, plus one tile around it, keeps its authored tiles. So does a 7×6 box around each spawn. A section mostly covered by entities isn't regenerated.
   - A sectioned room passes if it reaches at least as many exits as the authored room. If the best roll doesn't, sections are added back one at a time onto the authored room, and any section that would cut a route stays authored. A big room the movement model can't solve as authored (it relies on entities) is left alone.
   - Smaller rooms, and empty `procgen` rooms, are still generated whole.

   On 800 tries over chapters 1–7, 795 rooms were regenerated and reachable, including all 72 sectioned ones. Sectioned rooms change about 8% of their tiles (whole rooms about 20%). The slowest, Summit's 141-screen `lvl_g-01`, takes 118 ms (5.7 s when it was generated whole).

   With the style model, 1200 tries over chapters 1–7, Core and Farewell (605 rooms): 1168 regenerated and reachable, 13 left authored on purpose, 19 kept authored after no passing roll (5 of them fail the movement check as authored too). All 148 sectioned rooms passed. Median 5 ms per room, 99th percentile 62 ms. The slowest is Farewell's 284-screen `lvl_j-16` at 0.6 s.
6. **Authored rooms** (Mod Options, default **SurfaceDetail**) decides what happens to a `procgen` room that already has terrain:
   - **SurfaceDetail** keeps the room's shape and route. The only tiles that may change are a 1-tile band on wall faces (a solid tile next to air with at least 2 more solid tiles behind it, never a floor the player stands on) and air next to a wall that the player never moves through (the generator's own movement flood fill). No hazards are added, any new solid that ends up cut off from the authored rock is removed, and changed tiles keep the authored tilesets. Big rooms are still regenerated in sections, so no section gets new floating blocks.
   - **FullRegeneration** is the behaviour described above: the model rebuilds the terrain of each section.
   - Empty rooms are always generated in full.

   On 120 sectioned vanilla rooms (more than 4 screens each), full regeneration added 143 floating blocks in 71 rooms and 3580 hazards, changing 5.9% of the tiles. Surface detail added none of either outside the one empty room in the set, changing 0.8% of the tiles; every room stayed reachable.
7. **Style** (Mod Options, default Auto) sets the shape of the terrain: Indoor, Outdoor or Summit (open space). Auto uses the chapter's style for vanilla chapters. Otherwise it uses the room's own tilesets, then the map's, with the same rule as the dataset. With no clear style, the model generates without one. Training on styles lowered validation cross-entropy from 0.956 to 0.914. On the same doorways, the styles differ in 10–13% of tiles: summit is the most open, indoor has flatter ledges and straighter walls.

### What happens in `RoomGenerator`

- **Inference:** one `InferenceSession` for the whole game, input `[1,3,H,W]`.
- **Variety:** a model trained with cross-entropy learns to mostly ignore its noise channel (`train_and_export.py` prints how much). Re-rolling the noise alone would therefore give near-identical rooms. Each attempt also adds a smooth random field (4-tile cells) to the logits, so re-rolls change whole platforms, not single tiles. The `Variation` setting scales this field.
- **Post-processing:**
  - remove speckles
  - seal the perimeter except doorways
  - keep 2-tile doorway throats open
  - put solid floors at anchors, with clear headroom at spawns
  - no hazards within 3 tiles of the entrance or spawns (spinners: 5)
- **Spikes or spinners, from the tiles:** the model has one hazard class, learned from both spike and spinner entities. What a hazard tile becomes depends on the tiles around it and on the room's tilesets:
  - Touching a floor, ceiling or wall: a spike pointing away from it (`spikesUp/Down/Left/Right`).
  - Floating in open air: spinners, if the room's tilesets are ones vanilla uses spinners with: Resort `9 a c`, Temple `d e`, Reflection `g G h`, Summit `i j`, Farewell `m n`. City, Old Site, Golden Ridge cliffside and Core keep spikes only, as in vanilla. The **Spinners** setting (Auto / Always / Never) overrides this. An empty room uses the whole map's tilesets.
  - Floating hazards are taken as connected groups. Groups under 3 tiles are stray noise and are dropped. Larger groups get spinners along their outline, at least 2 tiles apart (vanilla spinner walls and clumps), not a lattice filling the area. For the movement check, open tiles next to a spinner and the inside of a group count as hazard, since a spinner's hitbox reaches past its tile.
  - Spinners carry no `color`/`dust` attributes, so the game picks their look by chapter: dust bunnies in the Resort (and Summit's `d-` rooms), red in the Temple, purple in Reflection, rainbow in Farewell, blue elsewhere.

  On 800 tries over chapters 1–7, Core and Farewell: City, Old Site, Golden Ridge and Core rooms got no spinners; Resort 6.5 per room, Temple 13, Reflection 15, Summit 9, Farewell 10 (vanilla rooms in those chapters average 15–80).
- **Reachability:** A* over a tile-scale movement model, with states (x, y, jump rise, dash, wall jumps). The player is 1×2 tiles:
  - walking, plus jumps rising 3 tiles with air control
  - wall jumps (3 per airtime, standing in for stamina)
  - one 8-direction dash of 4 tiles, refilled on the ground
  - hazards are impassable
  - entering through a bottom door gives an upward boost

  Spawns must stay free: every spawn that can reach a doorway in the authored room must still reach one. Small sealed pockets (up to 24 tiles, no entity or spawn inside) that the generator made are filled with rock, so no unreachable spike-lined holes are left.

  The entrance is the door nearest the first spawn. By default every other door must be reachable from it. Rooms with 10 or more doorway openings need only one reachable exit: these are mostly open-air rooms whose gaps aren't all real exits (in 800 vanilla tries they passed the all-exits rule 11 of 16 times, and 16 of 16 with this rule). Run on the 793 vanilla rooms with two or more doors, this model finds a path in 91% of them. The rest need springs, moving blocks or other entities the model doesn't simulate.

## Tests

```powershell
cd training; python export_rooms.py "C:\path\to\Celeste\Content\Maps" --out rooms.txt
cd ..\tests; dotnet run -c Release -- ..\training\celeste_room_gen.onnx ..\training\rooms.txt
```

Benchmark on real rooms, as in game (authored terrain, entity keep-mask, sections), written as JSON for the report page:

```powershell
cd training; python export_rooms.py <map .bin files> --json --out rooms.json
cd ..\tests; dotnet run -c Release -- --bench ..\training\celeste_room_gen.onnx ..\training\rooms.json 800 ..\report\bench.json
```
