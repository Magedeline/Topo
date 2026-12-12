# Changelog

## 2.0.0

**PCG ▸ Generate with WFC (optional, needs a separate program)**
- Runs DeBroglieRoomGen, a Wave Function Collapse room generator, and adds its rooms to the map: fill the selected room, make a layout of connected rooms, or make a one-way path like a chapter. **Madeline only** leaves out rooms that need Kirby's float. The rooms are previewed first, and one Ctrl+Z undoes them.
- DeBroglieRoomGen is not part of Topo and not in these downloads. Without it the menu item is greyed out and everything else works as before; **PCG ▸ WFC generator location** sets where it is.
- Every generated room gets a spawn on solid ground. `Topo --wfc-test` checks the conversion.
- Lönn scripts still can't start programs.

**ProceduralLevel mod**
- No changes, only the version number.

## 1.8.0

**Metroidvania worlds (PCG ▸ Generate world layout ▸ Layout: Metroidvania)**
- Plans areas, abilities, locks, keys, bosses, treasure, shortcuts and optional challenge paths, then lays the plan out with [ManiaMap](https://github.com/mpewsey/ManiaMap) (BSD-3-Clause). 8 to 100 rooms, up to 6 areas, your own ability names, and the same seed gives the same world. The ingredients follow [ProMeLaGen](https://loganames.itch.io/promelagen); none of its code is used.
- Writes the plan as progression tags and checks that every room, item and the goal can be reached and that the player can't get stuck. The tags don't block the player: build the gates, pickups and bosses they describe. Undo and redo bring the tags back together with the rooms; replacing all rooms keeps the old tags in `.progression.json.bak`.
- Rooms that share a wall without a planned door stay closed, in terrain generation and in World design. Right-click a room there to allow a doorway.
- With terrain or a blockout, loot rooms get a strawberry and the goal a crystal heart, at a spot the player can reach.
- Command line: `--world … --metroidvania`. Agent tool (AI edition): `generate_metroidvania`.

**Fixes**
- Progression tags copied in memory no longer lose the position of a gate on a side with several openings.

## 1.7.1

**ProceduralLevel mod: closed edges for outdoor and open-space rooms**
- Outdoor and open-space rooms get a solid border on every room edge that is open air with no terrain behind it. Doorways stay open, and an edge that already has terrain against it is left as it is. Indoor rooms are unchanged.

## 1.7.0

**ProceduralLevel mod: surface detail for authored rooms**
- New Mod Options setting **Authored Rooms**: **Surface Detail** (default) or **Full Regeneration**. Surface Detail applies the 1.6.9 surface rules to `procgen` rooms that already have terrain, sectioned big rooms included: only wall faces roughen, the player's space stays open, no hazards are added and the tilesets stay. Empty rooms are generated in full as before.
- On 120 sectioned vanilla rooms, full regeneration added 143 floating blocks and 3580 hazards; Surface Detail added none and changed 0.8% of the tiles instead of 5.9%.
- The surface rules now live in the shared generator (`GenerationOptions.SurfaceOnly`), so Topo and the mod use the same code. In Topo this lets big rooms be regenerated in sections: before, the surface mask made every section look fully covered and such rooms were skipped.
- Floors the player stands on no longer move down a tile (a lower floor changes jump heights), and a new tile cut off from the authored rock by the same roll is removed.
- Topo's run over all 27 vanilla map files: 824 rooms, 770 regenerated (was 667), 43 with nothing to change (was 147), 11 kept as authored (was 10; 8 of them rooms the generator's movement check can't solve as drawn, 2 empty rooms that are generated in full).
- A fixed seed (the mod's Seed setting, Topo's `--seed`) now gives the same layout on every run; the per-room part of the seed used a hash that changes per process.

**Topo**
- The movement analysis (`analyze_room`, room scores, the regeneration check) gives the same answer every time. Entities without a width and height are sized from their sprites, and sprites load in the background, so a room analysed before and after a sprite arrived could disagree: Celestial Resort `00-a` lost its exits between two checks to suddenly bigger rotating-spinner boxes. The analysis now loads the sprite sizes it needs at once, and every spinner (track and rotating ones too) kills through its small hitbox around its position, not its whole sprite.

## 1.6.9

**Surface regeneration with the trained model (Topo + AI)**
- New **Room ▸ Regenerate surface detail (trained model)**: roughens the wall faces of the selected rooms (or the whole map) without changing their shape, route, entities or tilesets. One undo step. Also `Topo --regen-map` for whole map files, with a Markdown report and an optional live `--progress` file.
- What stays as authored: every air tile the player reaches (advanced tech), thin floors, platforms and walls, the room border, each spawn's surroundings (whole rooms too, not only sectioned ones), the full path of moving entities (zip movers, swap blocks, moving platforms, track spinners, the circle of rotating spinners), and 3 tiles in front of spikes, so facing spike walls keep their corridor. No hazards are added. A tile that stays solid keeps its tileset; a new solid tile takes the tileset of the wall it grows from, so City stays stone and Temple stays brick.
- Each roll is checked with Topo's movement model against the authored room: an exit, strawberry, refill, spring, ride or launcher that becomes unreachable rejects the roll (up to 8 rerolls), then the room keeps its authored terrain and is reported as failed.
- Beta-tested on all 27 vanilla map files (A/B/C sides, Prologue, Epilogue, Farewell): 824 rooms, 667 regenerated, 147 with nothing to change, 10 kept as authored (9 of them rooms the generator's movement check can't solve as drawn). About 1.8% of a room's tiles change on average. `tools/regen-dashboard.html`, `tools/regen-viewer.html` and `tools/regen_render.py` watch a run live and compare the results room by room.

**Trained terrain styles**
- The three styles now follow the chapters: **Indoor** = Forsaken City, Old Site, Celestial Resort, Mirror Temple, Core; **Outdoor** = Prologue, Golden Ridge, Reflection; **Open space** (was "Summit") = Summit, Farewell. Snow, girder and cement tiles count as Indoor (City), dirt stays Outdoor (Prologue). `--ml-style` takes `indoor`, `outdoor` or `open` (`summit` still works).
- Style guidance: the model runs with and without the style in one batch and pushes the result toward the style (strength 2 by default; ProceduralLevel Mod Options ▸ Style Strength). On 60 test rooms the styles now differ clearly in solid share (indoor 37%, outdoor 46%, open space 29%) where they used to differ in about 10% of tiles.
- The model itself is unchanged: a retrain on the new chapter labels separated the styles worse, so it was not shipped.

**ProceduralLevel mod**
- Same style mapping, Style Strength setting, spawn protection in whole rooms, moving-entity paths and spike fronts as above.

## 1.6.8

Procedural generation is now built into Topo. The PCGHelper mod is no longer needed.

- The seleCte Lua generator that PCG ▸ Generate rooms, Restyle rooms, world layout and the `pcg_*` agent tools use is embedded in Topo. Seeds, models and results are unchanged.
- Removed **PCG ▸ Locate PCGHelper…**, the saved PCGHelper folder setting and the `TOPO_PCGHELPER` / `MT_ZENITH_PCGHELPER` environment variables. If you have `Mods\PCGHelper` only for Topo, you can delete it.
- Added the seleCte (MIT, Louis Robinet) and Maple (MIT, Vexatos and Cruor) notices to THIRD-PARTY-NOTICES.txt.
- The ProceduralLevel mod is unchanged apart from its version number.

## 1.6.7

Topo itself is unchanged from 1.6.0. This release makes the optional ProceduralLevel mod (`ProceduralLevel-1.6.7.zip`) much better at filling empty rooms.

**Empty rooms**
- A doorway facing an empty neighbour used to be its whole shared edge, so a corridor got a full-height opening at each end and the generator rarely found a route through it. Such openings are now a normal doorway: the bottom 5 tiles of a side wall, or the middle 6 tiles of a top or bottom edge. The neighbour then lines up with the opening it finds. Room corners are never doorways.
- An empty room bigger than 1.5 screens is generated one screen-sized section at a time, as a chain: each section's openings are where the section before it left them. Long corridors (up to 24 screens in testing) now come out connected instead of staying empty.
- An empty room that can't be climbed as drawn (a tall empty shaft) is now generated too; it stays empty only if no roll passes.

**Benchmark**
- Empty rooms of a modded boss sequence (57 rooms, 228 tries): 226 generated and reachable (1.6.6: 149). Only 21 of 1167 chained sections had to stay empty. Median 15 ms per room.
- 1200 vanilla tries: unchanged (1167 regenerated, 13 left authored on purpose, 20 kept authored).

## 1.6.6

Topo itself is unchanged from 1.6.0. This release fixes two problems in the optional ProceduralLevel mod (`ProceduralLevel-1.6.6.zip`).

**Fixes**
- A spawn point could end up sealed in a small box of new rock: the movement check only asked whether the exits can be reached from the entrance. Now every spawn that can reach a doorway in the authored room must still reach one, or the layout is re-rolled.
- Small sealed pockets of air, often lined with spikes, are no longer left in generated terrain. A walled-in pocket of up to 24 tiles that the generator made, with no entity or spawn in it, is filled with rock of the surrounding tileset.

**Benchmark**
- 1200 vanilla tries: 1167 regenerated and reachable, 13 left authored on purpose, 20 kept authored after no passing roll (1.6.5: 1168 / 13 / 19). No trapped spawns and no new sealed pockets (1.6.5 left about 440 pockets on a 236-try run of a modded map).

## 1.6.5

Topo itself is unchanged from 1.6.0. This release updates the optional ProceduralLevel mod (`ProceduralLevel-1.6.5.zip`).

**Big rooms are regenerated in sections**
- A room with terrain over 4 screens is cut into screen-sized sections. Up to 6 of them, chosen among those with both terrain and open space, get new terrain; the rest keep the authored terrain, so big rooms keep their shape instead of turning into one generated mess.
- A 2-tile seam band keeps the authored terrain at section edges, so shapes carry on across them. Small floating islands and sealed pockets left inside a section are removed. New tiles use the section's own tilesets.
- Each entity's box and movement path, plus one tile around it, and a small box around each spawn keep their authored tiles, so springs, blocks and keys keep the ground they need.
- If a section would cut a route, only that section goes back to authored. A big room that fails the movement check even as authored is left alone. This replaces the 16-screen size limit: Summit's 141-screen `lvl_g-01` now regenerates in about 0.15 s (5.7 s when it was generated whole).

**Terrain styles**
- The model is now trained with a style: indoor (Old Site, Resort, Mirror Temple, Core), outdoor (Forsaken City, Golden Ridge, Reflection) or summit (Summit, Farewell). Summit comes out the most open; indoor has flatter ledges and straighter walls.
- Mod Options ▸ Style: Auto picks the chapter's style for vanilla chapters, and otherwise reads it from the room's tilesets (then the map's). You can also force Indoor, Outdoor or Summit.

**Spikes or spinners, from the tiles**
- Hazards touching a floor, ceiling or wall become spikes pointing away from it. Hazards floating in open air become spinners, but only in rooms with tilesets vanilla uses spinners with: Resort, Temple, Reflection, Summit and Farewell. City, Old Site, Golden Ridge cliffside and Core get spikes only.
- Spinners go along the outline of each floating group, 2 tiles apart, and stray single tiles are dropped. The game picks the spinner look per chapter (dust bunnies, red, purple, rainbow, blue).
- Mod Options ▸ Spinners: Auto, Always or Never.

**Other**
- A generated room is accepted when it reaches every exit, one exit in rooms with 10 or more openings, or at least as many exits as the authored room. Re-rolling stops after 300 ms.
- Mod Options: new Style, Spinners, SectionScreens and MaxSections settings; MaxScreens is gone.
- Benchmark on 1200 vanilla tries (605 rooms from chapters 1–7, Core and Farewell): 1168 regenerated and reachable, 13 left authored on purpose, 19 kept authored after no passing roll. All 148 sectioned rooms passed. Median 5 ms per room.

## 1.6.0.b

Topo itself is unchanged from 1.6.0. This release adds a separate download.

**ProceduralLevel (new, optional Everest mod: `ProceduralLevel-1.6.0.b.zip`)**
- Generates the terrain of rooms whose names start with `procgen` every time a chapter loads (start or retry), using a small fully convolutional network run on the CPU with ONNX Runtime. Windows, Linux and macOS (x64 and arm64) are included.
- Draw the room's outer wall in Lönn with gaps where the doorways are. A room left empty takes its doorways from the rooms it touches. Player spawns are kept clear, with a floor under them.
- Every layout is checked with an A* search over a jump, wall-jump and dash movement model. A room is re-rolled up to 10 times. If no layout is reachable, the authored room is kept.
- The game's own autotiler draws the tiles and builds the collision. Hazards become vanilla spikes.
- Mod Options: on/off, variation, hazards. The room prefix, tilesets and seed are in the mod's settings file.
- The training pipeline (`ProceduralLevel/training`: `.bin` parser, dataset builder, PyTorch training, ONNX export) is in the repository. The shipped model was trained on the vanilla maps and the mods in a local Celeste install.

## 1.6.0

Ideas and code adapted from [Metroidvania Studio](https://github.com/LBarimi/metroidvania-studio) (MIT).

**World design (View ▸ World design, Ctrl+Shift+W)**
- A minimap-style view of the whole map: rooms as blocks in their region colour, with white bars where two rooms share a wall of at least 3 tiles (a corner contact is not a passage).
- Pick a room chip (a size in Celeste screens of 40×23 tiles: screens, corridors, shafts) and a region colour, then click to place an empty room. It snaps flush against nearby rooms and shows the passages it will make before you click.
- Drag a room to move it (snapping; Alt for free), Shift+click to recolour it, double-click to open it in the editor, Del to delete. Undo and redo work from the window.
- The region colour is the room colour index (`c`), so it shows in Room properties too.

**World layout generator (PCG ▸ Generate world layout, Ctrl+Alt+G)**
- Generates 1–512 connected rooms from a seed: corridors, stairways, switchbacks and branch clusters, with occasional shortcuts that join rooms far apart on the route. Regions grow from spread-out centres (auto or 1–6). Choose which chips it may use. A live preview shows the layout before you generate.
- *Terrain*: generated terrain (below), a plain blockout (walls of one tileset, doorways at each shared wall, ledges under ceiling openings, a player spawn), or empty rooms. Add the world beside the map's rooms or replace them. One undo step.
- `Topo --world <map.bin> <rooms> [--seed N] [--regions N] [--chips 1x1,2x1,…] [--terrain full|walls|none] [--difficulty easy|normal|hard|progressive] [--tile c] [--replace]` does the same from the command line (both editions).

**Room terrain generator (Room ▸ Generate terrain for selected room(s), Ctrl+Alt+T; also the canvas and World design right-click menus, and the world generator)**
- Fills a room with a side-view terrain in one of eight forms (hollow, ridge, ravine, shaft, alcove, terraces, twin ridges, gallery): ground, a roof with eaves, doorways wherever the room shares a wall with a neighbour, banks that meet low doorways, shelves and jump-through flights up to high doorways and ceiling openings, holes down through the floor, shaft ledges, and a player spawn by each doorway.
- Difficulty sets the jump height between platforms and the spikes in ravines: *Easy* needs no dash, *Normal* and *Hard* use one, *Progressive* gets harder with distance from the first room.
- Tileset: one for every room, or *Match region colour* (each region gets a tileset by name, e.g. snow for teal, temple for violet, wood for gold). Optionally fills the background layer.
- Replaces only the foreground tiles and the entities a previous run made (marked `topoTerrain`), so your own entities stay. Every generated room is checked by the route analyser in the self-test: all doorways reachable from the spawns with the tier's tech.

**Room tool layout**
- Ctrl+click rooms to select several, then drag one to move them together.
- Moved rooms snap flush against, or aligned with, nearby rooms. Dropping a room onto another is refused (hold Alt to place it anyway). Passages the moved rooms will have are shown while dragging.
- Resizing a room carries the rooms touching the moved edge (and the rooms touching those) along. Hold Alt to resize without pushing. Both can be turned off in the View menu.
- View ▸ Frame selected room(s) (Ctrl+Shift+F).

**Metroidvania Studio JSON (File ▸ Metroidvania Studio JSON)**
- *Export map…* writes a Metroidvania Studio map (format version 2) in the encoding of the Studio's Celeste `.bin` bridge, exactly as that bridge would import the `.bin` itself: one Studio cell per Celeste tile, Y up, rooms named `lvl:<name>`, entities, triggers and decals as objects (`…/eN#<id>`), and the original data kept in `celeste.map` (stylegrounds, metadata, fillers), `celeste.level`, `celeste.import` and `celeste.orig`. So the map survives Topo → Studio → `.bin`: the Studio's *Export to Celeste .bin* writes untouched rooms and objects back exactly and applies your Studio edits. Save the file inside the Studio's folder (where `.studio/celeste-defs.json` is) to get its tileset, entity and decal ids and art; elsewhere they are written as plain Celeste ids (`cel:fg:<char>:custom`, `cel:raw:e:<name>`, `Decal`) that the bridge still exports correctly.
- Exporting and importing again in Topo is exact: tested on 09_Summit (123 rooms, 24,193 objects) and 10_Ruins, where Topo → Studio JSON → Topo saves a byte-identical `.bin`. Importing into an empty map also restores the map's own settings (stylegrounds, metadata, package).
- *Import rooms…* adds a Studio map's rooms to the open map, beside the existing rooms. Studio materials get a tile character each (slopes become solid tiles), its spawn markers become player spawns.
- Maps from a Studio build with Celeste `.bin` support come back as they were: rooms and objects that carry the original Celeste record (`celeste.level`, `celeste.orig`) are restored exactly, attribute types and ids included, and Studio edits on top are applied (moved, resized or renamed rooms, painted tiles, moved or resized objects, changed properties, copied objects get a new id). Materials named `cel:fg:<char>:…` keep their tile character. Objects without a record are placed the way that build exports them, using its `.studio/celeste-defs.json` when it is beside the map. The Studio's crash-recovery file (`.Recovery/*.map.json`) imports too.
- `Topo --studio-export <map.bin> <out.json>` and `Topo --studio-import <in.json> <map.bin>`.

## 1.5.1

**AI edition: run the agent on a local model**
- New agent preset *Local model (Goose + Ollama)*: Goose drives a model served by Ollama on your own PC, with no cloud account or API key. Install Goose and Ollama, run `ollama pull qwen3-coder:30b` (or any model that can call tools) and pick the preset. Change the model with `GOOSE_MODEL` in the command box.
- Small local models are much weaker at multi-step map building than the big cloud ones: give them one room at a time.
- Agent presets added in a new version now show up for existing users too. Your own edits to presets are kept.

**Command line**
- `Topo --script <map.bin> <steps.json> [--new] [--no-save] [--out dir]` runs map tools without the window, step by step. `steps.json` is a list of `{tool, args}`. Text results are printed and images saved to a folder. The map is saved at the end only if every step succeeded (a `.bak` is kept).
- `Topo --new-project <modsDir> <mod> <user> <campaign> <map> [--keep-room]` creates a standard project like *File ▸ New project*, without the template room unless `--keep-room` is given.

## 1.5.0

**Room analysis understands more entities** (used by analyze_room, analyze_map, room scores and the progression check)
- **Refills** also give a straight dash in any of 8 directions from where they are touched; **two-dash refills** (`twoDash`) chain a second dash.
- **Dream blocks**: a dash straight into one carries the player through to the far side, however thick it is, and the player comes out with the dash back.
- **Zip movers** that shoot upward launch the player well above their end point.
- **Jellyfish** (`glider`): picked up where it rests, it glides up to ~28 tiles while sinking slowly, and the player can let go anywhere.
- **Core bounce blocks** bounce the player off their top; **puffers** throw the player up.
- **Lock blocks** are solid until a key in the same room is reachable. With no key in the room they count as open (the key is carried in from elsewhere).
- On the CEL maps, 10 more real rooms are recognised as passable than before (410 misses instead of 418) and the synthetic false-positive checks still all agree. Two rooms with a key the analysis can't reach now count their lock as shut.

**View ▸ Progression (metroidvania) — Check progression (Ctrl+Shift+M)**
- Right-click near an opening in a room's border ▸ *Progression*: gate it (items needed to pass), make it exit-only or entry-only, or remove its gates. Right-click a room to tag an item picked up there or mark it as a goal.
- The overlay draws gates on their openings (blue = opened by an item the player can get, red = never opened, orange arrows = one-way), items in their rooms, the sphere each room opens in (S0, S1, …), unreached rooms hatched red, rooms that strand the player outlined orange, and goals in gold. It updates as you edit the map or the tags.
- *Check progression* writes the summary to the log: rooms reached, what each item opens, stranding, unreachable items, and gates that need something nothing gives.
- Stranding is checked against the goal when the goal can be reached, otherwise against getting back to the start, so one blocked goal doesn't mark every room.

**AI edition: metroidvania progression check (`progression` agent tool)**
- Tag what the player picks up (an ability, key or anything, in a room) and which room openings need it. Requirements can be several items, `a|b` for either, `key>=2` for a count, or `never` with a direction to make a one-way door.
- `analyze` walks the map from the start in spheres: what you can reach with nothing, then what each item opens. It reports items and goals that can't be reached, gates that need something no item gives, and places where the player can get stranded with the items they have at that point.
- Flags set in the map, crystal hearts, keys and cassettes count as items automatically (`flag:NAME`, `heart`, `key`, `cassette`), and flag-reading entities that look like gates are suggested for tagging.
- Optional movement mode uses the room movement model, so drops you can't climb back up count as one-way.
- Tags live beside the map in `<map>.progression.json`; the map itself is not changed.

**Animated entity sprites and decals**
- Entities and decals play their animation in the editor instead of showing only the first frame: refills, strawberries, boosters, keys, hearts, cassettes, feathers and clouds, mod entities whose texture is a numbered frame set, and every decal with several frames (12 fps, like the game).
- Decals with one frame stay baked into the room image. Animated ones are drawn live above their tile layer, flips and scale included, and the canvas only repaints while something animated is on screen. Zoomed far out, animations hold their first frame.

**Still entity sprites**
- Vanilla entities that were red boxes now show their art: zip movers (block, light, cogs at both ends), swap blocks (with the target ghost), kevins, move blocks, switch gates, cassette blocks (tinted per index), jump-throughs, wooden and sinking platforms, crumble blocks, wall boosters, dream blocks, water, lightning and seeker barriers.
- Crystal, dust and blade spinners (`spinner`, track and rotate variants, by colour), bounce blocks, fire barriers, ice blocks, star-jump blocks and invisible barriers.
- Mod cassettes such as CEL's `CEL/Cassette` show their cassette (from their `spritePath`) instead of a red box, and a mod texture that names a sprite folder uses that folder's idle animation.
- Single-sprite vanilla entities: Theo's jellyfish, puffers, lock blocks, lookouts, fireballs, torches, dust and blade spinners, fake hearts, summit gems, memorials, resort lanterns, core switches and more.

**PCG ▸ Generate rooms: Layout (room by room)**
- Pick the shape the generated rooms are laid out in, after the classic level-design chart: *Linear*, *Alternate path (shortcut)*, *Branched end*, *Branched start*, *Folded*, *Accordion*, *Origami* (mixed tall and wide rooms folding around) and *Pure organic* (mixed sizes with branches, loops and dead ends). *Random tree* is seleCte's own skeleton, as before.
- Each shape still has one spawn and one crystal heart on the main route, and that route gets the usual playability checks. Side routes and extra branch ends are optional rooms for strawberries or secrets. The log draws the shape (S = spawn, E = end).
- Same seed, same layout. The branch probability only applies to *Random tree* and *Pure organic*.

**AI edition:** `pcg_generate` takes `layout`, and `pcg_models` lists the layouts.

## 1.4.0

**Edit ▸ Find in map (Alt+F)**, inspired by OldmanG's [Lönn Searcher](https://gamebanana.com/tools/25016)
- Find placed entities, triggers, decals and rooms by type, texture, room name or any attribute, and jump to the result (Enter or double-click; F3 / Shift+F3 step through results).
- *Match* can be limited to names, attribute values, **flags** (flag attributes split into single flags, `!` handled) or **dialog keys**. Leave the box empty with Flags or Dialog keys to list them all. *Edit ▸ List flags in map…* opens it on Flags.
- Whole word, match case and current-room-only options.

**View ▸ Camera replay (Ctrl+Shift+C)**, for recordings from rifs's [Lönn Camera Simulator](https://gamebanana.com/tools/25020)
- Install that mod and press F8 in a level to record. Topo reads the recordings from `Celeste/ModFiles/CameraSim/Runs` and plays them over the map: player trail, hitbox, the game's camera, and active triggers. Pick a recording or follow the latest as it is written.
- Topo also simulates the camera for the map **as it is now**, using Celeste's camera rules: room bounds and camera offset, `cameraOffsetTrigger`, `cameraTargetTrigger`, `cameraAdvanceTargetTrigger`, `everest/smoothCameraOffsetTrigger`, killbox lower bound and the red-dash/feather/summit leads. Edit a trigger and the simulated camera updates at once, with no need to go back into the game. The window shows how far it is from the recorded camera.
- Force flags on or off to try flag-controlled cameras (`deleteFlag`). MaxHelpingHand camera triggers are listed as not simulated.
- Both tools are Topo's own code. Nothing from either plugin is bundled, and Topo only reads the recording files.

**AI edition:** new agent tools `find_in_map`, `list_flags` (who sets and who reads each flag, and flags read but never set), `camera_recordings` and `camera_replay` (replays a recording against the edited map and reports per-room differences from the recorded camera).

## 1.3.0

**PCG ▸ Restyle rooms (Ctrl+Shift+G, also on the canvas right-click menu)**
- Reworks the tiles of rooms you already have instead of generating new ones. Pick rooms (filter by name, e.g. `c-`), and the seleCte model resamples only the tiles near walls, floors and ceilings. Room size, position, border, openings, entities and the spawn stay as they are; new solids continue the tileset next to them.
- Fillers (the grey hatched blocks) and rooms you didn't pick are never touched.
- Thin pillars, ledges and stalactites (3 tiles or less) are never worn down. A wall is never cut in two, nothing new floats on its own, and no sealed air bubbles or one-tile slots are left.
- Each room is checked with the movement model against how it was. If an exit or item gets harder, Topo tries another seed, and after a few tries leaves the room as it was.
- Optional tileset swap (all solids, or only one tileset) and background regenerate/clear. Apply is one undo step.
- Works the same in both editions. The standard edition has only the dialog and contains no AI code.
- **AI edition:**
  - **Hand to AI agent…** in the dialog: the agent restyles the checked rooms with your settings, compares before and after, retunes rooms that look off, finishes them by hand and re-checks every exit. The prompt lands in the AI tab for you to review before sending.
  - Right-click a room → *Restyle room … with the AI agent…*, and *Design ▾ → Restyle the selected room with PCG and refine it*, start the same workflow.
  - New `pcg_restyle` agent tool (room names or `c-*` prefixes, `dry_run`) and `restyle_rooms` MCP prompt.

## 1.2.0

**Renamed to Topo** (was MT_Zenith)
- New logo: a contour map with a climbing route and a summit flag (a "topo" is a climber's route diagram).
- Each zip now carries an `everest.yaml` (`Topo`, with the release version) so Everest, Olympus and mod databases recognise the download. Topo is still a standalone tool: unzip it outside `Celeste/Mods`; Everest loads nothing from it.
- The exe is now `Topo.exe` and the downloads are `Topo-<ver>-…zip` / `Topo-AI-<ver>-…zip`. Delete the old `MT_Zenith.exe` after unzipping.
- Settings, presets and custom PCG models are copied from `%APPDATA%\MT_Zenith` to `%APPDATA%\Topo` on first run; the old folder is left in place.
- A mod's recorded credits are now saved as `Topo.credits.json`; an existing `MT_Zenith.credits.json` is still read.
- The MCP server is now called `topo` (was `mt-zenith`): re-add it in your AI client with *AI ▸ Copy MCP client config*. The port is unchanged.
- The `MT_ZENITH_PCGHELPER` environment variable is now `TOPO_PCGHELPER` (the old name still works); the build switch is `-p:TopoAi=false`.

**Two editions**
- **Topo** (main download) now has no AI features: the MCP server, agent panel and AI media tools aren't compiled into it at all.
- **Topo + AI** is a separate, optional download with the AI tools. The window title shows which edition you're running.
- `publish.ps1` and the release workflow build both editions (`Topo-<ver>-…zip` and `Topo-AI-<ver>-…zip`). Build the standard edition from source with `dotnet build -p:TopoAi=false`.

**Agent tools (AI edition)**
- `view_map`: the agent sees the map as the editor canvas draws it (autotiled tiles, decals, entity sprites, triggers, room names): the whole map, a room with its surroundings, an area, or exactly what you are looking at in the window with your selection outlined. `editor_state` reports the camera, tool, layer and selection.
- Hand-crafted placement: `add_entity` and `build_room` entities take `rest` (floor, ceiling, left, right) to set an item down on the surface like placing it by hand, and `snap` for the editor's 8px grid. Items the agent places show up selected in the editor.
- `placement_memory`: what the agent picked and placed is remembered across maps and sessions (`%APPDATA%\Topo\ai_placements.json`), with the surface, attributes and its own notes; the agent gets a digest every turn.
- Preset groups for the agent: `list_presets`, `save_preset`, `place_preset`, `delete_preset`, sharing the Presets menu's `presets.json`. Presets saved by another running Topo (or an `--mcp` server) show up without a restart.

## 1.1.0

Released as MT_Zenith. Update from 1.0.0: replace `MT_Zenith.exe` with the new one (or unzip over the old folder). Settings, caches and PCG models in `%APPDATA%\MT_Zenith` are kept.

**New**
- **Room properties dialog** (Ctrl+R, also used for *New room*): camera offset, colour, wind, flags, checkpoint, music and ambience.
- **Project menu**: choose campaign/map, new empty or standard project, open/resync project, new map in a campaign, zip the mod.
- **Presets menu**: save selected entities/triggers as presets or preset groups (relative positions kept) and place them at the mouse.
- **Scripts menu**: run installed mods' Lönn scripts on the current room or all rooms through an emulated Lönn script API, undoable.
- Ahorn `@mapdef`/`@pardef` entities and triggers in the palette.
- Convert a room's FG tiles to filler rectangles and back; fillers drawn on the canvas.
- **Asset credits** (Assets menu): every decal, styleground, tileset, entity and trigger the map uses with who to credit, matched via Maddie480's mod database; exports `credits.txt`. Also an `asset_credits` MCP tool.
- **Community Asset Drive** browser: author readmes, "Recommended for this map", add files to your mod with their credit recorded.
- **UI themes** (View > Theme): 13 themes including Dark, Celeste, Desolo Zantas, Strawberry Jam, Spring Collab and Game Boy, or System.
- **Agent tools**: room/map reachability analysis (`analyze_room`, `analyze_map`), `build_room`, `draw_tiles`, `connect_rooms`, `duplicate_room`, atomic `batch`, design notes, Strongest-effort mode and permission policy in the agent panel.
- **PCG pipeline**: best-of-N candidates scored by traversability and tier, repair, mechanics filter, previews, and custom Markov models trained from your maps.

**Fixes**
- `get_room` / `study_reference_map` with tiles failed on newer .NET runtimes.
- Failing edit tools roll back instead of leaving half-applied changes.
