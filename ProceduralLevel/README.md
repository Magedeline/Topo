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

Doorways are air tiles on real room edges. Anchors are the floor tiles under each side door (3 tiles deep into the room) and under player spawns. Crops that are almost empty or almost solid are dropped. Duplicate crops are removed. Horizontal flips double the set.

**Hazards come from entities, not tiles.** In Celeste, spikes and spinners are entities, and in vanilla `ForegroundTiles.xml` the character `'k'` is the Core tileset. So the hazard class is drawn from `spikes*` / `triggerSpikes*` and spinner entities. Mapping `'k'` to hazards would teach the model that Core walls are hazards. If your tileset really uses a character for hazards, pass `--hazard-chars k`. Tileset characters other than `'1'` and `'3'` count as primary solid.

## 2. Train and export

```powershell
python train_and_export.py --data dataset.pt --epochs 12 --out celeste_room_gen.onnx
```

- **Model:** a fully convolutional net of dilated residual blocks (about 150k parameters, receptive field about 77 tiles). It has no strided down/up-sampling, so any H×W works without shape arithmetic in the graph.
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
2. Draw only its outer wall, leaving gaps where the exits are. Add a player spawn if wanted. A room left completely empty takes its doorways from the open edge tiles of the rooms it touches.
3. Every time the chapter loads (start or retry), the hook on `LevelLoader`'s constructor regenerates the room. This runs before the loading thread autotiles `LevelData.Solids` with `ForegroundTiles.xml`, so edges, corners and collision come from the game itself. Hazards become vanilla `spikesUp/Down/Left/Right` entities.
4. Generation always starts from the authored room, never from the previous generation. If none of the 10 attempts passes the reachability check, the authored room is kept and a warning is logged.

### What happens in `RoomGenerator`

- **Inference:** one `InferenceSession` for the whole game, input `[1,3,H,W]`.
- **Variety:** a model trained with cross-entropy learns to mostly ignore its noise channel (`train_and_export.py` prints how much). Re-rolling the noise alone would therefore give near-identical rooms. Each attempt also adds a smooth random field (4-tile cells) to the logits, so re-rolls change whole platforms, not single tiles. The `Variation` setting scales this field.
- **Post-processing:**
  - remove speckles
  - seal the perimeter except doorways
  - keep 2-tile doorway throats open
  - put solid floors at anchors, with clear headroom at spawns
  - no hazards within 3 tiles of the entrance or spawns, and only spikes that sit on a surface
- **Reachability:** A* over a tile-scale movement model, with states (x, y, jump rise, dash, wall jumps). The player is 1×2 tiles:
  - walking, plus jumps rising 3 tiles with air control
  - wall jumps (3 per airtime, standing in for stamina)
  - one 8-direction dash of 4 tiles, refilled on the ground
  - hazards are impassable
  - entering through a bottom door gives an upward boost

  The entrance is the door nearest the first spawn. By default every other door must be reachable from it. Run on the 793 vanilla rooms with two or more doors, this model finds a path in 91% of them. The rest need springs, moving blocks or other entities the model doesn't simulate.

## Tests

```powershell
cd training; python export_rooms.py "C:\path\to\Celeste\Content\Maps" --out rooms.txt
cd ..\tests; dotnet run -c Release -- ..\training\celeste_room_gen.onnx ..\training\rooms.txt
```
