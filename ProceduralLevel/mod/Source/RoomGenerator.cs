using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Celeste.Mod.ProceduralLevel;

// This file has no Celeste dependencies: it turns doorway masks into tile grids, so it can be
// tested outside the game (see ProceduralLevel/tests).

public enum DoorSide { Left, Right, Top, Bottom }

/// <summary>One contiguous opening on a room edge. Rows/columns are tile indices, End is exclusive.</summary>
public readonly record struct Door(DoorSide Side, int Start, int End)
{
    public int Length => End - Start;
}

public enum SpikeDirection { Up, Down, Left, Right }

/// <summary>A hazard tile, turned into a spike entity by the caller. X/Y are tile coordinates.</summary>
public readonly record struct Spike(int X, int Y, SpikeDirection Direction);

/// <summary>A crystal spinner centred on tile X/Y, for hazards floating in open air.</summary>
public readonly record struct Spinner(int X, int Y);

/// <summary>Terrain style the model is conditioned on (matches STYLE_NAMES in dataset.py).</summary>
public enum TerrainStyle { Indoor = 0, Outdoor = 1, Summit = 2 }

public sealed class GenerationOptions
{
    /// <summary>Style to generate. Null: detect it from the authored room's tilesets, then <see cref="FallbackStyle"/>.</summary>
    public TerrainStyle? Style;
    /// <summary>Style used when the room's own tiles don't decide it (the caller passes the map's style).</summary>
    public TerrainStyle? FallbackStyle;
    /// <summary>How hard to push the terrain toward its style: the logits become no-style + g * (style - no-style)
    /// (classifier-free guidance; the model is trained with its style dropped 15% of the time). 1 = the plain
    /// style-conditioned output; above 1 makes indoor, outdoor and open-space rooms differ more.</summary>
    public float StyleGuidance = 2f;
    /// <summary>Tile character for the primary solid class (model class 1).</summary>
    public char PrimaryTile = '1';
    /// <summary>Tile character for the secondary solid class (model class 2).</summary>
    public char SecondaryTile = '3';
    /// <summary>Re-rolls of the noise channel before giving up.</summary>
    public int MaxAttempts = 10;
    /// <summary>Strength of the smooth random field added to the logits (0 = plain argmax).</summary>
    public float Variation = 1.5f;
    /// <summary>Size in tiles of the random field's cells; larger = bigger coherent changes.</summary>
    public int VariationScale = 4;
    /// <summary>Every exit must be reachable from the entrance (false: at least one).</summary>
    public bool RequireAllExits = true;
    /// <summary>Rooms with at least this many doorway openings need only one reachable exit (0 = never relax).
    /// Such rooms are mostly open-air rooms whose many gaps are not all real exits: in 800 vanilla tries,
    /// rooms with 10+ openings passed the all-exits rule 11/16 times against 766/771 for the rest.</summary>
    public int AnyExitFromDoors = 10;
    /// <summary>Spawn hazards (spikes). False turns every hazard tile into air.</summary>
    public bool Hazards = true;
    /// <summary>Hazards the model puts in open air become spinners (false: they are dropped, only spikes stay).
    /// Null: decided from the room's tilesets (see <see cref="RoomGenerator.SpinnerTilesets"/>), then <see cref="FallbackSpinners"/>.</summary>
    public bool? Spinners;
    /// <summary>Spinner choice when the room's tiles don't decide it (the caller passes the map's).</summary>
    public bool FallbackSpinners;
    /// <summary>Stop re-rolling once this much time has passed (0 = no limit). The first attempt always runs.</summary>
    public int TimeBudgetMs = 300;

    /// <summary>Rooms larger than this (in tiles) that already have terrain are generated in screen-sized
    /// sections instead of in one pass (0 = always one pass). One screen is 40x23 = 920 tiles.</summary>
    public int SectionTiles = 4 * ScreenTiles;
    /// <summary>At most this many sections are regenerated per load; the rest keep their authored terrain.</summary>
    public int MaxSections = 6;
    /// <summary>Tiles of authored terrain kept on each side of a seam between sections, so terrain continues across it.</summary>
    public int SeamBand = 2;
    /// <summary>Generated terrain uses the tilesets the authored room (or section) already uses, most common first.</summary>
    public bool MatchAuthoredTiles = true;
    /// <summary>Surface detail only (rooms with authored terrain): the room keeps its shape and route. The only
    /// tiles that may change are a 1-tile band on wall faces (a solid tile next to air with 2 more solid tiles
    /// behind it) and air next to a wall that the player never moves through. No hazards are added, and changed
    /// tiles keep the authored tilesets. Empty rooms are generated in full either way.</summary>
    public bool SurfaceOnly;
    /// <summary>With <see cref="SurfaceOnly"/>: air the player moves through, [row, column], which stays air.
    /// Null: worked out with the generator's own movement model (see <see cref="RoomGenerator.PlayerSpace"/>).</summary>
    public bool[,]? PlayerSpace;
    public int? Seed;

    public GenerationOptions Clone() => (GenerationOptions)MemberwiseClone();

    public const int ScreenTiles = 40 * 23;
}

/// <summary>A rectangle of the room in tiles; Regenerated = false means it kept its authored terrain.</summary>
public readonly record struct Section(int X, int Y, int W, int H, bool Regenerated);

public sealed class GenerationResult
{
    /// <summary>The room's tiles: the accepted layout, or the authored tiles when nothing was accepted.</summary>
    public char[,] Tiles = new char[0, 0];
    public List<Spike> Spikes = new();
    public List<Spinner> Spinners = new();
    public List<Door> Doors = new();
    public Door? Entrance;
    /// <summary>A generated layout was accepted (see <see cref="RoomGenerator.Generate(char[,], bool[,], IReadOnlyList{ValueTuple{int, int}}, GenerationOptions, bool[,])"/>).</summary>
    public bool Reachable;
    /// <summary>The accepted layout differs from the authored room.</summary>
    public bool Changed;
    public int Attempts;
    /// <summary>Re-rolling stopped early because TimeBudgetMs ran out.</summary>
    public bool OutOfTime;
    /// <summary>How the room was split. One whole-room section unless the room was generated in sections.</summary>
    public List<Section> Sections = new();
    /// <summary>Generated sections put back to authored terrain to make the room pass the movement check.</summary>
    public int RevertedSections;
    /// <summary>Exits reachable from the entrance: in the authored room, and in the result.</summary>
    public int AuthoredExitsReached, ExitsReached, Exits;
    /// <summary>The style the model was given (null: none, or the model has no style input).</summary>
    public TerrainStyle? Style;
}

/// <summary>
/// Runs celeste_room_gen.onnx on CPU with one persistent <see cref="InferenceSession"/> and
/// post-processes the result into a playable Celeste tile grid. Grids are indexed [row, column].
/// </summary>
public sealed class RoomGenerator : IDisposable
{
    public const int Air = 0, SolidPrimary = 1, SolidSecondary = 2, Hazard = 3, NumClasses = 4;
    /// <summary>Not a model class: open air a spinner's hitbox reaches into. Blocks movement, stays air in the tiles.</summary>
    public const int Danger = 4;
    public const int AnchorDepth = 3;   // matches ANCHOR_DEPTH in dataset.py
    public const int ThroatDepth = 2;   // tiles kept open inside each doorway

    private readonly InferenceSession session;
    private readonly string inputName, outputName;
    private readonly int inputChannels;   // 3 (no style input) or 3 + style planes
    private readonly object gate = new();
    private Random rng;
    private int currentStyle = -1;        // style planes for RunModel; -1 = all zero
    private float currentGuidance = 1f;   // GenerationOptions.StyleGuidance of the room being generated
    private bool useSpinners;             // this room's spinner choice (GenerationOptions.Spinners resolved)

    /// <summary>The model takes a style input.</summary>
    public bool SupportsStyle => inputChannels > 3;

    // Vanilla ForegroundTiles.xml ids per style (STYLE_CHARS in dataset.py).
    private const string IndoorChars = "3456789acdek", OutdoorChars = "1bfgGhl", SummitChars = "ijmn";

    public static TerrainStyle? StyleOfChar(char c) =>
        IndoorChars.IndexOf(c) >= 0 ? TerrainStyle.Indoor
        : OutdoorChars.IndexOf(c) >= 0 ? TerrainStyle.Outdoor
        : SummitChars.IndexOf(c) >= 0 ? TerrainStyle.Summit : null;

    /// <summary>The style whose tilesets make up at least half of the terrain, or null.</summary>
    public static TerrainStyle? DetectStyle(IReadOnlyDictionary<char, int> counts)
    {
        var votes = new int[3];
        int total = 0;
        foreach (var (c, n) in counts)
        {
            if (c == '0' || c == ' ') continue;
            total += n;
            if (StyleOfChar(c) is TerrainStyle s) votes[(int)s] += n;
        }
        if (total == 0) return null;
        int best = 0;
        for (int i = 1; i < 3; i++) if (votes[i] > votes[best]) best = i;
        return votes[best] * 2 >= total ? (TerrainStyle)best : null;
    }

    /// <summary>
    /// Tilesets whose vanilla chapters use spinners: Resort wood and pool (dust bunnies), Temple, Reflection
    /// (+ its grass), Summit, Farewell. City, Old Site, Golden Ridge cliffside and Core use spikes only.
    /// </summary>
    public const string SpinnerTilesets = "9acdegGhijmn";

    /// <summary>Spinners suit these tiles: spinner tilesets make up at least half of the terrain. Null if no terrain.</summary>
    public static bool? SpinnersSuit(IReadOnlyDictionary<char, int> counts)
    {
        int total = 0, spin = 0;
        foreach (var (c, n) in counts)
        {
            if (c == '0' || c == ' ') continue;
            total += n;
            if (SpinnerTilesets.IndexOf(c) >= 0) spin += n;
        }
        return total == 0 ? null : spin * 2 >= total;
    }

    public static Dictionary<char, int> CountTiles(char[,] tiles, Dictionary<char, int>? into = null)
    {
        var counts = into ?? new Dictionary<char, int>();
        foreach (char c in tiles)
            if (c != '0' && c != ' ') counts[c] = counts.GetValueOrDefault(c) + 1;
        return counts;
    }

    public RoomGenerator(byte[] model, int? seed = null)
    {
        var opts = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
        };
        session = new InferenceSession(model, opts);
        inputName = "input";
        outputName = "logits";
        foreach (string n in session.InputMetadata.Keys) { inputName = n; break; }
        foreach (string n in session.OutputMetadata.Keys) { outputName = n; break; }
        int[] dims = session.InputMetadata[inputName].Dimensions;
        inputChannels = dims.Length > 1 && dims[1] > 0 ? dims[1] : 3;
        rng = seed.HasValue ? new Random(seed.Value) : new Random();
    }

    public void Dispose() => session.Dispose();

    // ----------------------------------------------------------------------------------
    // Public API
    // ----------------------------------------------------------------------------------

    /// <summary>Generates a room that has only an outer wall: solid perimeter except at <paramref name="doorMask"/>.</summary>
    public GenerationResult Generate(bool[,] doorMask, IReadOnlyList<(int X, int Y)> spawns, GenerationOptions options)
    {
        int h = doorMask.GetLength(0), w = doorMask.GetLength(1);
        var authored = new char[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                authored[y, x] = (y == 0 || x == 0 || y == h - 1 || x == w - 1) && !doorMask[y, x] ? options.PrimaryTile : '0';
        return Generate(authored, doorMask, spawns, options, null);
    }

    /// <summary>
    /// Generates new terrain for an authored room.
    /// <list type="bullet">
    /// <item>Small rooms, and rooms with no terrain inside their outer wall, are generated in one pass.</item>
    /// <item>Larger rooms with terrain are split into screen-sized sections. Up to MaxSections of them are
    /// regenerated; sections with a spawn and all the others keep their authored terrain. A band of
    /// authored terrain (SeamBand) is kept along every seam, and its openings are the regenerated section's
    /// doorways, so platforms continue across seams.</item>
    /// <item><paramref name="keep"/> marks tiles that must keep their authored value whatever happens,
    /// e.g. the terrain under and around the room's entities.</item>
    /// </list>
    /// A layout is accepted when it passes the exit rule (all exits reachable from the entrance, or one in
    /// rooms with AnyExitFromDoors+ openings) or reaches at least as many exits as the authored room does.
    /// Otherwise, in sectioned rooms, generated sections are put back one at a time while that helps.
    /// If nothing is accepted, Reachable is false and Tiles holds the authored room.
    /// </summary>
    public GenerationResult Generate(char[,] authored, bool[,] doorMask, IReadOnlyList<(int X, int Y)> spawns,
                                     GenerationOptions o, bool[,]? keep)
    {
        int h = authored.GetLength(0), w = authored.GetLength(1);
        if (h < 4 || w < 4) throw new ArgumentException("room is smaller than 4x4 tiles");
        if (doorMask.GetLength(0) != h || doorMask.GetLength(1) != w) throw new ArgumentException("door mask size differs from the room");

        lock (gate)
        {
            if (o.Seed.HasValue) rng = new Random(o.Seed.Value);
            bool surface = o.SurfaceOnly && HasInteriorTerrain(authored, h, w);
            if (surface && o.Hazards) { o = o.Clone(); o.Hazards = false; }
            var doors = FindDoors(doorMask);
            Door? entrance = PickEntrance(doors, spawns, h, w);
            int exits = entrance is null ? 0 : doors.Count - 1;
            bool requireAll = o.RequireAllExits && !(o.AnyExitFromDoors > 0 && doors.Count >= o.AnyExitFromDoors);

            var tileCounts = CountTiles(authored);
            TerrainStyle? style = SupportsStyle ? o.Style ?? DetectStyle(tileCounts) ?? o.FallbackStyle : null;
            currentStyle = style.HasValue ? (int)style.Value : -1;
            currentGuidance = o.StyleGuidance;
            useSpinners = o.Spinners ?? SpinnersSuit(tileCounts) ?? o.FallbackSpinners;

            int[,] authCls = ClassesOf(authored);
            int authoredReached = CountReachable(authCls, doors, entrance, spawns);
            bool ExitRule(int reached) => exits == 0 || (requireAll ? reached == exits : reached > 0)
                                          || (reached > 0 && reached >= authoredReached);
            // Spawns that can get out of the authored room (reach any doorway) must still get out: a respawn
            // point sealed in a box passes the exit rule, since the entrance alone reaches the exits.
            var freeSpawns = doors.Count == 0 ? new List<(int X, int Y)>()
                : spawns.Distinct().Where(p => SpawnEscapes(authCls, doors, p)).ToList();
            bool Accept(int[,] c, int reached) => ExitRule(reached) && freeSpawns.All(p => SpawnEscapes(c, doors, p));

            var result = new GenerationResult
            {
                Doors = doors, Entrance = entrance, Tiles = (char[,])authored.Clone(),
                Exits = exits, AuthoredExitsReached = authoredReached, ExitsReached = authoredReached,
                Style = style,
            };
            List<Section> sections = PlanSections(authored, spawns, keep, h, w, o);
            result.Sections = sections;
            var regen = sections.Where(s => s.Regenerated).ToList();
            if (regen.Count == 0) { result.Reachable = true; return result; }   // nothing may change: the authored room stays
            bool sectioned = sections.Count > 1;
            // An empty room cut into sections is generated as a chain: each section's openings on a seam are
            // where the section before it left them, and the first one picks a normal-sized opening.
            bool chain = sectioned && !HasInteriorTerrain(authored, h, w);
            // A big authored room the movement model can't solve (it relies on entities) can't be checked,
            // so it is left alone rather than changed blindly.
            // (An empty room has nothing to keep: it is generated, and kept empty only if no roll passes.)
            if (sectioned && !chain && exits > 0 && authoredReached == 0)
            {
                result.Reachable = true;
                foreach (var s in sections) if (s.Regenerated) result.RevertedSections++;
                result.Sections = sections.Select(s => s with { Regenerated = false }).ToList();
                return result;
            }

            // Tiles that always keep their authored value.
            var forced = keep != null ? (bool[,])keep.Clone() : new bool[h, w];
            // Each spawn keeps its authored surroundings: the floor under it and room to stand.
            // (A chained empty room has nothing authored around its spawns: its sections build their floors.)
            // Whole rooms too, when they have authored terrain: a respawn point's shaft or ledge is part of the
            // room's design (a whole-room roll used to build over spawns in entry shafts).
            if (!chain && (sectioned || HasInteriorTerrain(authored, h, w)))
                foreach (var (sx, sy) in spawns)
                    for (int y = Math.Max(0, sy - 4); y <= Math.Min(h - 1, sy + 1); y++)
                        for (int x = Math.Max(0, sx - 3); x <= Math.Min(w - 1, sx + 3); x++)
                            forced[y, x] = true;
            foreach (var s in sections)
            {
                if (!s.Regenerated) { Mark(forced, s.X, s.Y, s.W, s.H); continue; }
                if (!sectioned || chain) continue;
                int b = Math.Max(0, o.SeamBand);
                if (s.X > 0) Mark(forced, s.X, s.Y, b, s.H);
                if (s.X + s.W < w) Mark(forced, s.X + s.W - b, s.Y, b, s.H);
                if (s.Y > 0) Mark(forced, s.X, s.Y, s.W, b);
                if (s.Y + s.H < h) Mark(forced, s.X, s.Y + s.H - b, s.W, b);
            }
            if (surface)
                SurfaceBand(authCls, o.PlayerSpace ?? PlayerSpace(authCls, doors, entrance, spawns), forced);

            var clock = System.Diagnostics.Stopwatch.StartNew();
            int bestReached = -1;
            int[,]? bestCls = null;
            char[,]? bestTiles = null;
            bool accepted = false;
            int attempts = Math.Max(1, o.MaxAttempts);
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                if (attempt > 1 && o.TimeBudgetMs > 0 && clock.ElapsedMilliseconds >= o.TimeBudgetMs)
                {
                    result.OutOfTime = true;
                    break;
                }
                var cls = (int[,])authCls.Clone();
                var tiles = (char[,])authored.Clone();
                foreach (var s in regen)
                    GenerateSection(s, authored, authCls, doorMask, forced, sectioned && !chain ? Array.Empty<(int, int)>() : spawns,
                                    sectioned ? null : entrance, o, cls, tiles, h, w, chain);
                CleanHazards(cls, spawns, entrance, h, w, o, useSpinners);
                FillSealedPockets(cls, tiles, forced, spawns, h, w);
                if (surface) DropDetached(authCls, cls, tiles);

                int reached = CountReachable(cls, doors, entrance, spawns);
                result.Attempts = attempt;
                if (reached > bestReached) { bestReached = reached; bestCls = cls; bestTiles = tiles; }
                if (Accept(cls, reached)) { accepted = true; bestCls = cls; bestTiles = tiles; bestReached = reached; break; }
            }

            // Sectioned rooms: start again from the authored room (which passes) and add the best attempt's
            // sections back one at a time, keeping each only if the room still passes. Sections that would
            // cut a route stay authored; the rest keep their new terrain.
            if (!accepted && sectioned && authoredReached > 0 && bestCls != null && bestTiles != null)
            {
                var cls = (int[,])authCls.Clone();
                var tiles = (char[,])authored.Clone();
                int reachedNow = authoredReached;
                for (int i = 0; i < sections.Count; i++)
                {
                    var s = sections[i];
                    if (!s.Regenerated) continue;
                    var tryCls = (int[,])cls.Clone();
                    var tryTiles = (char[,])tiles.Clone();
                    Copy(bestCls, tryCls, s); Copy(bestTiles, tryTiles, s);
                    int reached = CountReachable(tryCls, doors, entrance, spawns);
                    if (Accept(tryCls, reached)) { cls = tryCls; tiles = tryTiles; reachedNow = reached; continue; }
                    sections[i] = s with { Regenerated = false };
                    result.RevertedSections++;
                }
                accepted = true;
                bestCls = cls; bestTiles = tiles; bestReached = reachedNow;
            }

            if (accepted && bestCls != null && bestTiles != null)
            {
                result.Reachable = true;
                if (style is TerrainStyle.Outdoor or TerrainStyle.Summit) SealOpenEdges(bestCls, bestTiles, doorMask, o.PrimaryTile);
                if (surface) KeepAuthoredTilesets(authored, bestTiles);
                result.Tiles = bestTiles;
                result.Spikes = ToSpikes(bestCls);
                result.Spinners = ToSpinners(bestCls);
                result.ExitsReached = bestReached;
                result.Changed = !SameTiles(bestTiles, authored) || result.Spikes.Count > 0 || result.Spinners.Count > 0;
            }
            return result;
        }
    }

    // ----------------------------------------------------------------------------------
    // Sections
    // ----------------------------------------------------------------------------------

    private List<Section> PlanSections(char[,] authored, IReadOnlyList<(int X, int Y)> spawns, bool[,]? keep, int h, int w, GenerationOptions o)
    {
        bool interiorTerrain = HasInteriorTerrain(authored, h, w);
        // An empty room is chained from 1.5 screens up: a corridor several screens long generated in one
        // piece rarely has a route through it, one screen at a time it nearly always does.
        int limit = interiorTerrain ? o.SectionTiles : Math.Min(o.SectionTiles, GenerationOptions.ScreenTiles * 3 / 2);
        if (o.SectionTiles <= 0 || h * w <= limit)
            return new List<Section> { new(0, 0, w, h, true) };

        // Screen-sized cells: about 40x23 each, splitting the room evenly.
        int nx = Math.Max(1, (int)Math.Round(w / 40.0)), ny = Math.Max(1, (int)Math.Round(h / 23.0));
        var list = new List<Section>();
        // A big empty room: every section is generated (a chain, see Generate), or it would stay a void.
        if (!interiorTerrain)
        {
            for (int j = 0; j < ny; j++)
                for (int i = 0; i < nx; i++)
                {
                    int x0 = i * w / nx, x1 = (i + 1) * w / nx, y0 = j * h / ny, y1 = (j + 1) * h / ny;
                    list.Add(new Section(x0, y0, x1 - x0, y1 - y0, true));
                }
            return list;
        }
        var mixed = new List<int>();    // sections with both terrain (5%+) and open space (10%+)
        for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
            {
                int x0 = i * w / nx, x1 = (i + 1) * w / nx, y0 = j * h / ny, y1 = (j + 1) * h / ny;
                var s = new Section(x0, y0, x1 - x0, y1 - y0, false);
                int kept = 0, solid = 0, area = s.W * s.H;
                for (int y = y0; y < y1; y++)
                    for (int x = x0; x < x1; x++)
                    {
                        if (keep != null && keep[y, x]) kept++;
                        if (authored[y, x] != '0') solid++;
                    }
                // Sections mostly covered by entities keep their terrain. (Spawns are protected by the forced mask.)
                if (s.W >= 8 && s.H >= 6 && kept * 2 < area && solid * 20 >= area && solid * 10 <= area * 9)
                    mixed.Add(list.Count);
                list.Add(s);
            }
        // Only sections with real terrain in them change: open sky and solid rock stay as authored.
        Shuffle(mixed);
        foreach (int idx in mixed.Take(Math.Max(0, o.MaxSections)))
            list[idx] = list[idx] with { Regenerated = true };
        return list;
    }

    private static bool HasInteriorTerrain(char[,] authored, int h, int w)
    {
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
                if (authored[y, x] != '0') return true;
        return false;
    }

    /// <summary>
    /// Air the player's body moves through, [row, column]: the movement flood fill from the entrance and the
    /// spawns (the same one that counts reachable exits). When the model reaches nothing (a room that relies
    /// on entities), every air tile counts, so nothing the player might use is filled.
    /// </summary>
    public static bool[,] PlayerSpace(int[,] cls, List<Door> doors, Door? entrance, IReadOnlyList<(int X, int Y)> spawns)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        var space = new bool[h, w];
        var starts = entrance is Door d ? StartStates(cls, d, h, w) : new List<State>();
        foreach (var (x, y) in spawns)
            if (Clear(cls, x, y - 1) && Clear(cls, x, y - 2)) starts.Add(new State(x, y - 1, 0, 1, 0));
        bool any = false;
        if (starts.Count > 0)
        {
            bool[] cells = FloodFill(cls, starts, h, w);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (cells[y * w + x] && cls[y, x] == Air) { space[y, x] = true; any = true; }
        }
        if (!any)
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    space[y, x] = cls[y, x] == Air;
        return space;
    }

    /// <summary>
    /// Surface detail only: marks in <paramref name="forced"/> every tile outside the surface band, so the room
    /// keeps its shape. The band is a solid tile next to air with at least 2 more solid tiles behind it (floors,
    /// platforms and thin walls never get holes) and that is not a floor the player stands on (air above it in
    /// <paramref name="playerSpace"/>), and air next to a solid tile that is not in <paramref name="playerSpace"/>.
    /// The room's border never changes.
    /// </summary>
    public static void SurfaceBand(int[,] cls, bool[,] playerSpace, bool[,] forced)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        bool Solid(int x, int y) => x >= 0 && y >= 0 && x < w && y < h && IsSolid(cls[y, x]);
        var dirs = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) };
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (forced[y, x]) continue;
                bool band = false;
                if (x > 0 && y > 0 && x < w - 1 && y < h - 1)
                {
                    // Floors the player stands on stay: a lower floor changes jump heights and cuts routes.
                    if (Solid(x, y) && !playerSpace[y - 1, x])
                        foreach (var (dx, dy) in dirs)
                            band |= !Solid(x + dx, y + dy) && Solid(x - dx, y - dy) && Solid(x - 2 * dx, y - 2 * dy);
                    else if (cls[y, x] == Air && !playerSpace[y, x])
                        foreach (var (dx, dy) in dirs) band |= Solid(x + dx, y + dy);
                }
                if (!band) forced[y, x] = true;
            }
    }

    /// <summary>
    /// Surface detail only: new solid tiles must grow out of the authored rock. Any solid shape that no longer
    /// touches a tile that was solid in the authored room and still is (or the room's edge) becomes air again;
    /// that happens when a wall-face tile is carved away in the same roll a tile grew against it.
    /// </summary>
    private static void DropDetached(int[,] authCls, int[,] cls, char[,] tiles)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        var joined = new bool[h, w];
        var stack = new Stack<(int X, int Y)>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (IsSolid(cls[y, x]) && (IsSolid(authCls[y, x]) || x == 0 || y == 0 || x == w - 1 || y == h - 1))
                { joined[y, x] = true; stack.Push((x, y)); }
        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
                if (nx >= 0 && ny >= 0 && nx < w && ny < h && !joined[ny, nx] && IsSolid(cls[ny, nx]))
                { joined[ny, nx] = true; stack.Push((nx, ny)); }
        }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (IsSolid(cls[y, x]) && !joined[y, x]) { cls[y, x] = Air; tiles[y, x] = '0'; }
    }

    /// <summary>
    /// Outdoor and open-space rooms get a solid border on every room edge that is open air with no terrain
    /// against it, so the room is closed. Doorways (<paramref name="doorMask"/>) stay open, and an edge tile with
    /// solid terrain right behind it is left alone. Corners are skipped. New tiles take the tileset around them
    /// in <see cref="KeepAuthoredTilesets"/>.
    /// </summary>
    public static void SealOpenEdges(int[,] cls, char[,] tiles, bool[,] doorMask, char fill)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                bool onEdge = y == 0 || x == 0 || y == h - 1 || x == w - 1;
                if (!onEdge || doorMask[y, x] || IsSolid(cls[y, x])) continue;
                bool corner = (y == 0 || y == h - 1) && (x == 0 || x == w - 1);
                if (corner) continue;
                // The tile just inside the edge: if it is solid, terrain already meets this edge.
                int ix = x == 0 ? 1 : x == w - 1 ? w - 2 : x;
                int iy = y == 0 ? 1 : y == h - 1 ? h - 2 : y;
                if (IsSolid(cls[iy, ix])) continue;
                cls[y, x] = SolidPrimary;
                tiles[y, x] = fill;
            }
    }

    /// <summary>
    /// Gives generated solid tiles the authored room's tilesets: a tile that was solid keeps its authored
    /// character, a new solid tile takes the most common authored solid tile around it (8 neighbours, then 2
    /// tiles out), so a City wall grows stone, not snow.
    /// </summary>
    public static void KeepAuthoredTilesets(char[,] authored, char[,] tiles)
    {
        int h = tiles.GetLength(0), w = tiles.GetLength(1);
        static bool IsAirChar(char c) => c is '0' or ' ';
        var counts = new Dictionary<char, int>();
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (IsAirChar(tiles[y, x])) continue;
                if (!IsAirChar(authored[y, x])) { tiles[y, x] = authored[y, x]; continue; }
                for (int r = 1; r <= 2; r++)
                {
                    counts.Clear();
                    for (int dy = -r; dy <= r; dy++)
                        for (int dx = -r; dx <= r; dx++)
                        {
                            int nx = x + dx, ny = y + dy;
                            if (nx < 0 || ny < 0 || nx >= w || ny >= h || IsAirChar(authored[ny, nx])) continue;
                            counts[authored[ny, nx]] = counts.GetValueOrDefault(authored[ny, nx]) + 1;
                        }
                    if (counts.Count > 0) { tiles[y, x] = counts.MaxBy(kv => kv.Value).Key; break; }
                }
            }
    }

    /// <summary>
    /// Shortens long doorway runs on the edges of a door mask to a normal opening: on a side wall the bottom
    /// 5 tiles stay open (the player walks in near the floor), on a top or bottom edge the middle 6. A whole
    /// side left open (next to an empty room or an ungenerated section) would otherwise make the generator
    /// carve a full-height shaft and rarely find a route. Only cells marked in <paramref name="only"/> change.
    /// </summary>
    public static void NarrowDoorRuns(bool[,] mask, bool[,]? only = null, int minRun = 9, int side = 5, int across = 6)
    {
        int h = mask.GetLength(0), w = mask.GetLength(1);
        bool May(int y, int x) => only == null || only[y, x];
        void Runs(int n, Func<int, (int Y, int X)> at, bool vertical)
        {
            int start = -1;
            for (int i = 1; i <= n - 1; i++)   // corners (0 and n-1) are never doorways
            {
                var (y, x) = at(i);
                bool open = i < n - 1 && mask[y, x] && May(y, x);
                if (open) { if (start < 0) start = i; continue; }
                if (start < 0) continue;
                int end = i;   // run is [start, end)
                if (end - start >= minRun)
                {
                    int keepFrom = vertical ? end - side : (start + end) / 2 - across / 2;
                    int keepTo = vertical ? end : keepFrom + across;
                    for (int k = start; k < end; k++)
                        if (k < keepFrom || k >= keepTo) { var (ky, kx) = at(k); mask[ky, kx] = false; }
                }
                start = -1;
            }
        }
        Runs(h, i => (i, 0), true);
        Runs(h, i => (i, w - 1), true);
        Runs(w, i => (0, i), false);
        Runs(w, i => (h - 1, i), false);
    }

    private void Shuffle(List<int> items)
    {
        for (int i = items.Count - 1; i > 0; i--)
        {
            int k = rng.Next(i + 1);
            (items[i], items[k]) = (items[k], items[i]);
        }
    }

    private void GenerateSection(Section s, char[,] authored, int[,] authCls, bool[,] doorMask, bool[,] forced,
                                 IReadOnlyList<(int X, int Y)> spawns, Door? entrance, GenerationOptions o,
                                 int[,] cls, char[,] tiles, int h, int w, bool chain = false)
    {
        // Doorways of the section: the room's own doorways on real room edges, and the openings of the
        // authored terrain on seams (kept in the seam band, so they are open in the final room too).
        // In a chain (an empty room), a seam opening is where the tile just across the seam is open: the
        // section before it decided that; one not generated yet is all air, so it gets a normal-sized opening.
        var sub = new bool[s.H, s.W];
        var seam = new bool[s.H, s.W];
        for (int ly = 0; ly < s.H; ly++)
            for (int lx = 0; lx < s.W; lx++)
            {
                if (ly != 0 && lx != 0 && ly != s.H - 1 && lx != s.W - 1) continue;
                int gy = s.Y + ly, gx = s.X + lx;
                bool roomEdge = gy == 0 || gx == 0 || gy == h - 1 || gx == w - 1;
                if (roomEdge) { sub[ly, lx] = doorMask[gy, gx]; continue; }
                if (!chain) { sub[ly, lx] = authCls[gy, gx] == Air; continue; }
                bool corner = (ly == 0 || ly == s.H - 1) && (lx == 0 || lx == s.W - 1);
                if (corner) continue;
                int ox = lx == 0 ? gx - 1 : lx == s.W - 1 ? gx + 1 : gx;
                int oy = ox != gx ? gy : ly == 0 ? gy - 1 : gy + 1;
                sub[ly, lx] = cls[oy, ox] == Air;
                seam[ly, lx] = true;
            }
        if (chain) NarrowDoorRuns(sub, seam);
        var subSpawns = spawns.Where(p => p.X >= s.X && p.X < s.X + s.W && p.Y >= s.Y && p.Y < s.Y + s.H)
                              .Select(p => (p.X - s.X, p.Y - s.Y)).ToList();
        var subDoors = FindDoors(sub);
        bool[,] anchors = BuildAnchors(sub, subDoors, subSpawns, s.H, s.W);

        float[] logits = RunModel(sub, anchors, s.H, s.W);
        int[,] scls = Decode(logits, s.H, s.W, o);
        Door? subEntrance = entrance is Door e && s.X == 0 && s.Y == 0 && s.W == w && s.H == h ? e : null;
        PostProcess(scls, sub, subDoors, anchors, subSpawns, subEntrance, o);

        var (primary, secondary) = o.MatchAuthoredTiles ? CommonTiles(authored, s, o) : (o.PrimaryTile, o.SecondaryTile);
        for (int ly = 0; ly < s.H; ly++)
            for (int lx = 0; lx < s.W; lx++)
            {
                int gy = s.Y + ly, gx = s.X + lx;
                if (forced[gy, gx]) continue;
                cls[gy, gx] = scls[ly, lx];
                tiles[gy, gx] = scls[ly, lx] switch { SolidPrimary => primary, SolidSecondary => secondary, _ => '0' };
            }
        if (s.W < w || s.H < h) TidySection(s, forced, cls, tiles, primary, h, w);
    }

    /// <summary>
    /// Removes the litter a model run on one section can leave in open space: small solid islands that touch
    /// no kept terrain, and small air pockets sealed inside new rock. Bigger shapes and anything joined to the
    /// authored terrain around the section stay.
    /// </summary>
    private static void TidySection(Section s, bool[,] forced, int[,] cls, char[,] tiles, char fill, int h, int w)
    {
        const int MinIsland = 12, MinPocket = 6;
        var seen = new bool[s.H, s.W];
        var stack = new Stack<(int X, int Y)>();
        var cells = new List<(int X, int Y)>();
        static bool IsSolid(int c) => c == SolidPrimary || c == SolidSecondary;
        for (int sy = s.Y; sy < s.Y + s.H; sy++)
            for (int sx = s.X; sx < s.X + s.W; sx++)
            {
                if (seen[sy - s.Y, sx - s.X] || forced[sy, sx] || cls[sy, sx] == Hazard) continue;
                bool solid = IsSolid(cls[sy, sx]);
                bool anchored = false;
                cells.Clear();
                stack.Push((sx, sy));
                seen[sy - s.Y, sx - s.X] = true;
                while (stack.Count > 0)
                {
                    var (x, y) = stack.Pop();
                    cells.Add((x, y));
                    foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
                    {
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) { anchored = true; continue; }
                        if (cls[ny, nx] == Hazard || IsSolid(cls[ny, nx]) != solid) continue;
                        // Joined to kept terrain (or to space) outside what this section generated.
                        if (forced[ny, nx] || nx < s.X || ny < s.Y || nx >= s.X + s.W || ny >= s.Y + s.H) { anchored = true; continue; }
                        if (seen[ny - s.Y, nx - s.X]) continue;
                        seen[ny - s.Y, nx - s.X] = true;
                        stack.Push((nx, ny));
                    }
                }
                if (anchored || cells.Count >= (solid ? MinIsland : MinPocket)) continue;
                foreach (var (x, y) in cells)
                {
                    cls[y, x] = solid ? Air : SolidPrimary;
                    tiles[y, x] = solid ? '0' : fill;
                }
            }
    }

    /// <summary>The two most common tileset characters in a section (falling back to the whole room, then the options).</summary>
    private static (char, char) CommonTiles(char[,] authored, Section s, GenerationOptions o)
    {
        var counts = new Dictionary<char, int>();
        void Count(int x0, int y0, int x1, int y1)
        {
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    char c = authored[y, x];
                    if (c != '0' && c != ' ') counts[c] = counts.GetValueOrDefault(c) + 1;
                }
        }
        Count(s.X, s.Y, s.X + s.W, s.Y + s.H);
        if (counts.Count == 0) Count(0, 0, authored.GetLength(1), authored.GetLength(0));
        var top = counts.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).Take(2).ToList();
        if (top.Count == 0) return (o.PrimaryTile, o.SecondaryTile);   // no terrain anywhere
        return (top[0], top.Count > 1 ? top[1] : top[0]);
    }

    private static void Mark(bool[,] m, int x0, int y0, int ww, int hh)
    {
        int h = m.GetLength(0), w = m.GetLength(1);
        for (int y = Math.Max(0, y0); y < Math.Min(h, y0 + hh); y++)
            for (int x = Math.Max(0, x0); x < Math.Min(w, x0 + ww); x++)
                m[y, x] = true;
    }

    private static void Copy<T>(T[,] from, T[,] to, Section s)
    {
        for (int y = s.Y; y < s.Y + s.H; y++)
            for (int x = s.X; x < s.X + s.W; x++)
                to[y, x] = from[y, x];
    }

    private static bool SameTiles(char[,] a, char[,] b)
    {
        for (int y = 0; y < a.GetLength(0); y++)
            for (int x = 0; x < a.GetLength(1); x++)
                if (a[y, x] != b[y, x]) return false;
        return true;
    }

    /// <summary>Movement classes of an authored grid: '0' is air, any other tileset is solid.</summary>
    public static int[,] ClassesOf(char[,] tiles)
    {
        int h = tiles.GetLength(0), w = tiles.GetLength(1);
        var c = new int[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                c[y, x] = tiles[y, x] == '0' || tiles[y, x] == ' ' ? Air : SolidPrimary;
        return c;
    }

    /// <summary>
    /// Room-wide hazard pass that decides what each hazard tile becomes, from the tiles around it:
    /// <list type="bullet">
    /// <item>touching a floor, ceiling or wall: a spike pointing away from it;</item>
    /// <item>floating in open air: spinners, if <paramref name="spinners"/> (the room's tilesets suit them);
    /// otherwise dropped. Floating hazards are taken as connected groups: groups under 3 tiles are stray
    /// model noise and dropped; in the others, spinners go along the group's outline, at least 2 tiles
    /// apart, like vanilla spinner walls and clumps, never as a lattice filling the area. Open tiles next
    /// to a spinner, and the group's inside, become <see cref="Danger"/> for the movement check (a
    /// spinner's hitbox reaches past its own tile).</item>
    /// </list>
    /// No spikes within 3 tiles of the entrance or spawns, and no spinners within 5.
    /// </summary>
    private static void CleanHazards(int[,] cls, IReadOnlyList<(int X, int Y)> spawns, Door? entrance, int h, int w,
                                     GenerationOptions o, bool spinners)
    {
        const int MinGroup = 3;
        var safe = new List<(int X, int Y)>(spawns);
        if (entrance is Door e) safe.Add(DoorCenter(e, h, w));
        bool Near(int x, int y, int r) => safe.Any(p => Math.Abs(p.X - x) <= r && Math.Abs(p.Y - y) <= r);

        // Earlier passes may have left danger marks; they are recomputed here.
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (cls[y, x] == Danger) cls[y, x] = Air;

        var isFloat = new bool[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (cls[y, x] != Hazard) continue;
                if (!o.Hazards || Near(x, y, 3)) { cls[y, x] = Air; continue; }
                if (SpikeDir(cls, x, y) == null) isFloat[y, x] = true;
            }

        // Floating hazards leave the grid first, so spike directions below see only terrain.
        var groups = new List<List<(int X, int Y)>>();
        var seen = new bool[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (!isFloat[y, x] || seen[y, x]) continue;
                var g = new List<(int X, int Y)>();
                var stack = new Stack<(int X, int Y)>();
                stack.Push((x, y)); seen[y, x] = true;
                while (stack.Count > 0)
                {
                    var (cx, cy) = stack.Pop();
                    g.Add((cx, cy));
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = cx + dx, ny = cy + dy;
                            if (nx < 0 || ny < 0 || nx >= w || ny >= h || seen[ny, nx] || !isFloat[ny, nx]) continue;
                            seen[ny, nx] = true;
                            stack.Push((nx, ny));
                        }
                }
                groups.Add(g);
            }
        foreach (var g in groups) foreach (var (x, y) in g) cls[y, x] = Air;
        if (!spinners) return;

        var centres = new List<(int X, int Y)>();
        foreach (var g in groups)
        {
            if (g.Count < MinGroup) continue;
            // Outline first (a tile of the group with a 4-neighbour outside it), in scan order.
            var outline = g.Where(p => new[] { (p.X + 1, p.Y), (p.X - 1, p.Y), (p.X, p.Y + 1), (p.X, p.Y - 1) }
                                       .Any(n => n.Item1 < 0 || n.Item2 < 0 || n.Item1 >= w || n.Item2 >= h || !isFloat[n.Item2, n.Item1]))
                           .OrderBy(p => p.Y).ThenBy(p => p.X).ToList();
            var placed = new List<(int X, int Y)>();
            foreach (var (x, y) in outline)
            {
                if (x == 0 || y == 0 || x == w - 1 || y == h - 1 || Near(x, y, 5)) continue;
                if (placed.Any(c => Math.Abs(c.X - x) <= 1 && Math.Abs(c.Y - y) <= 1)) continue;
                placed.Add((x, y));
            }
            if (placed.Count == 0) continue;
            centres.AddRange(placed);
            // The inside of a spinner ring is no place to stand either.
            foreach (var (x, y) in g)
                if (!placed.Contains((x, y)) && !Near(x, y, 3)) cls[y, x] = Danger;
        }
        foreach (var (x, y) in centres)
        {
            if (SpikeDir(cls, x, y) != null) { cls[y, x] = Air; continue; }   // a solid neighbour: skip
            cls[y, x] = Hazard;
            foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
                if (nx >= 0 && ny >= 0 && nx < w && ny < h && cls[ny, nx] == Air) cls[ny, nx] = Danger;
        }
    }

    /// <summary>
    /// Marks the tiles an entity needs to keep as authored: its box (at least one tile) plus one tile around it at its
    /// position and at every node, and the whole swept area between consecutive points, so a zip mover, moving
    /// block or swap block keeps the space it travels through (not only where it starts and stops).
    /// Positions are room-relative pixels.
    /// </summary>
    /// <summary>Entities that travel from their position through their nodes (so the space between is theirs).
    /// Others use nodes for endpoints only (wires, decorations, targets).</summary>
    /// <summary>A hash of a room name that is the same in every run (string.GetHashCode changes per process), so a
    /// fixed seed gives the same layout every time.</summary>
    public static int StableHash(string s)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return (int)h;
        }
    }

    public static bool MovesAlongNodes(string name)
    {
        foreach (string k in new[] { "zipMover", "swapBlock", "movingPlatform", "sinkingPlatform", "fireBall", "trackSpinner", "TrackSpinner", "seeker", "Zip", "Swap" })
            if (name.Contains(k, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static void KeepEntity(bool[,] keep, string name, float px, float py, float pw, float ph, IReadOnlyList<(float X, float Y)> nodes)
    {
        int h = keep.GetLength(0), w = keep.GetLength(1);
        void Box(float bx, float by, float bw, float bh)
        {
            int x0 = (int)Math.Floor(bx / 8f) - 1, y0 = (int)Math.Floor(by / 8f) - 1;
            int x1 = (int)Math.Ceiling((bx + Math.Max(bw, 8)) / 8f) + 1, y1 = (int)Math.Ceiling((by + Math.Max(bh, 8)) / 8f) + 1;
            for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
                for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
                    keep[y, x] = true;
        }
        Box(px, py, pw, ph);
        // Spikes keep the space they point into (3 tiles): spikes facing a new wall are pointless, and two
        // spike walls facing each other form a corridor that must stay open.
        const float Front = 24;
        if (name.EndsWith("Up", StringComparison.Ordinal) && name.Contains("pikes", StringComparison.Ordinal)) Box(px, py - 8 - Front, pw, Front);
        else if (name.EndsWith("Down", StringComparison.Ordinal) && name.Contains("pikes", StringComparison.Ordinal)) Box(px, py + 8, pw, Front);
        else if (name.EndsWith("Right", StringComparison.Ordinal) && name.Contains("pikes", StringComparison.Ordinal)) Box(px + 8, py, Front, ph);
        else if (name.EndsWith("Left", StringComparison.Ordinal) && name.Contains("pikes", StringComparison.Ordinal)) Box(px - 8 - Front, py, Front, ph);
        if (name.Contains("rotateSpinner", StringComparison.OrdinalIgnoreCase) && nodes.Count > 0)
        {
            // Orbits its node at the distance it starts from: keep the whole circle.
            var (cx, cy) = nodes[0];
            float r = MathF.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy)) + 8;
            Box(cx - r, cy - r, 2 * r, 2 * r);
            return;
        }
        bool moves = MovesAlongNodes(name);
        float lx = px, ly = py;
        foreach (var (nx, ny) in nodes)
        {
            Box(nx, ny, pw, ph);
            if (!moves) continue;
            // The swept area between the previous point and this node.
            Box(Math.Min(lx, nx), Math.Min(ly, ny), Math.Abs(nx - lx) + Math.Max(pw, 8), Math.Abs(ny - ly) + Math.Max(ph, 8));
            lx = nx; ly = ny;
        }
    }

    /// <summary>Doorway mask from an authored grid: air tiles ('0') on the perimeter.</summary>
    public static bool[,] DoorMaskFromTiles(char[,] tiles)
    {
        int h = tiles.GetLength(0), w = tiles.GetLength(1);
        var m = new bool[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if ((y == 0 || x == 0 || y == h - 1 || x == w - 1) && tiles[y, x] == '0')
                    m[y, x] = true;
        return m;
    }

    public static List<Door> FindDoors(bool[,] doorMask)
    {
        int h = doorMask.GetLength(0), w = doorMask.GetLength(1);
        var doors = new List<Door>();
        void Scan(DoorSide side, int length, Func<int, bool> open)
        {
            int start = -1;
            for (int i = 0; i <= length; i++)
            {
                bool o = i < length && open(i);
                if (o && start < 0) start = i;
                else if (!o && start >= 0) { doors.Add(new Door(side, start, i)); start = -1; }
            }
        }
        // Side doors skip the corner rows, which belong to the top/bottom edges.
        Scan(DoorSide.Left, h, y => y > 0 && y < h - 1 && doorMask[y, 0]);
        Scan(DoorSide.Right, h, y => y > 0 && y < h - 1 && doorMask[y, w - 1]);
        Scan(DoorSide.Top, w, x => doorMask[0, x]);
        Scan(DoorSide.Bottom, w, x => doorMask[h - 1, x]);
        return doors;
    }

    // ----------------------------------------------------------------------------------
    // Conditioning and inference
    // ----------------------------------------------------------------------------------

    /// <summary>Same rule as dataset.anchor_mask: floors under side doors and under spawns.</summary>
    public static bool[,] BuildAnchors(bool[,] doorMask, List<Door> doors, IReadOnlyList<(int X, int Y)> spawns, int h, int w)
    {
        var a = new bool[h, w];
        foreach (var d in doors)
        {
            if (d.Side is not (DoorSide.Left or DoorSide.Right)) continue;
            int row = d.End;
            if (row >= h) continue;
            for (int i = 0; i < AnchorDepth; i++)
                a[row, d.Side == DoorSide.Left ? i : w - 1 - i] = true;
        }
        foreach (var (x, y) in spawns)
            if (y >= 0 && y < h && x >= 0 && x < w) a[y, x] = true;
        return a;
    }

    private float[] RunModel(bool[,] doors, bool[,] anchors, int h, int w)
    {
        int plane = h * w, sample = inputChannels * plane;
        bool styled = currentStyle >= 0 && 3 + currentStyle < inputChannels;
        // With guidance, one batch of two: [0] with the style planes, [1] the same input without them.
        bool guided = styled && Math.Abs(currentGuidance - 1f) > 1e-3f;
        int batch = guided ? 2 : 1;
        var input = new DenseTensor<float>(new[] { batch, inputChannels, h, w });
        Span<float> buf = input.Buffer.Span;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                buf[i] = doors[y, x] ? 1f : 0f;
                buf[plane + i] = anchors[y, x] ? 1f : 0f;
                buf[2 * plane + i] = Gaussian();
            }
        if (guided) buf.Slice(0, 3 * plane).CopyTo(buf.Slice(sample, 3 * plane));
        // Style planes: one-hot, filled across the room (all zero = no style). The tensor starts zeroed.
        if (styled)
            buf.Slice((3 + currentStyle) * plane, plane).Fill(1f);

        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, input) }, new[] { outputName });
        Tensor<float> output = results[0].AsTensor<float>();
        int n = NumClasses * plane;
        var all = new float[batch * n];
        if (output is DenseTensor<float> dense)
            dense.Buffer.Span.Slice(0, all.Length).CopyTo(all);
        else
            for (int b = 0; b < batch; b++)
                for (int c = 0; c < NumClasses; c++)
                    for (int y = 0; y < h; y++)
                        for (int x = 0; x < w; x++)
                            all[b * n + c * plane + y * w + x] = output[b, c, y, x];
        if (!guided) return all;
        var logits = new float[n];
        float g = currentGuidance;
        for (int i = 0; i < n; i++) logits[i] = all[n + i] + g * (all[i] - all[n + i]);
        return logits;
    }

    /// <summary>
    /// Argmax over the logits plus a smooth random field per class. A cross-entropy model
    /// largely learns to ignore its noise input, so this field is what makes re-rolls differ;
    /// it is coarse (VariationScale tiles) so changes come as whole platforms, not speckles.
    /// </summary>
    private int[,] Decode(float[] logits, int h, int w, GenerationOptions o)
    {
        int plane = h * w, s = Math.Max(1, o.VariationScale);
        int gh = h / s + 2, gw = w / s + 2;
        var field = new float[NumClasses, gh, gw];
        if (o.Variation > 0)
            for (int c = 0; c < NumClasses; c++)
                for (int y = 0; y < gh; y++)
                    for (int x = 0; x < gw; x++)
                        field[c, y, x] = Gaussian() * o.Variation;

        var cls = new int[h, w];
        for (int y = 0; y < h; y++)
        {
            float fy = (float)y / s; int y0 = (int)fy; float ty = fy - y0;
            for (int x = 0; x < w; x++)
            {
                float fx = (float)x / s; int x0 = (int)fx; float tx = fx - x0;
                int best = 0; float bestV = float.NegativeInfinity;
                for (int c = 0; c < NumClasses; c++)
                {
                    float n = 0;
                    if (o.Variation > 0)
                    {
                        float top = field[c, y0, x0] * (1 - tx) + field[c, y0, x0 + 1] * tx;
                        float bot = field[c, y0 + 1, x0] * (1 - tx) + field[c, y0 + 1, x0 + 1] * tx;
                        n = top * (1 - ty) + bot * ty;
                    }
                    float v = logits[c * plane + y * w + x] + n;
                    if (v > bestV) { bestV = v; best = c; }
                }
                cls[y, x] = best;
            }
        }
        return cls;
    }

    // ----------------------------------------------------------------------------------
    // Post-processing
    // ----------------------------------------------------------------------------------

    private static bool IsSolid(int c) => c == SolidPrimary || c == SolidSecondary;

    private static void PostProcess(int[,] cls, bool[,] doorMask, List<Door> doors, bool[,] anchors,
                                    IReadOnlyList<(int X, int Y)> spawns, Door? entrance, GenerationOptions o)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);

        // 1. Clean speckles: lone solid tiles become air, air pinholes walled in become solid.
        var copy = (int[,])cls.Clone();
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int n = (IsSolid(copy[y - 1, x]) ? 1 : 0) + (IsSolid(copy[y + 1, x]) ? 1 : 0)
                      + (IsSolid(copy[y, x - 1]) ? 1 : 0) + (IsSolid(copy[y, x + 1]) ? 1 : 0);
                if (IsSolid(copy[y, x]) && n == 0) cls[y, x] = Air;
                else if (copy[y, x] == Air && n == 4) cls[y, x] = DominantSolid(copy, y, x);
            }

        // 2. Seal the perimeter: walls everywhere except doorway openings.
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (y != 0 && x != 0 && y != h - 1 && x != w - 1) continue;
                if (doorMask[y, x]) cls[y, x] = Air;
                else if (!IsSolid(cls[y, x])) cls[y, x] = SolidPrimary;
            }

        // 3. Doorway throats stay open so the player can always step through.
        foreach (var d in doors)
            for (int i = d.Start; i < d.End; i++)
                for (int k = 1; k <= ThroatDepth; k++)
                {
                    var (y, x) = d.Side switch
                    {
                        DoorSide.Left => (i, k),
                        DoorSide.Right => (i, w - 1 - k),
                        DoorSide.Top => (k, i),
                        _ => (h - 1 - k, i),
                    };
                    if (y > 0 && y < h - 1 && x > 0 && x < w - 1) cls[y, x] = Air;
                }

        // 4. Anchors are solid floors; spawns get standing room (feet + head) above them.
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (anchors[y, x] && !doorMask[y, x] && !IsSolid(cls[y, x])) cls[y, x] = SolidPrimary;
        foreach (var (sx, sy) in spawns)
            for (int dy = 1; dy <= 2; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int y = sy - dy, x = sx + dx;
                    if (y > 0 && y < h - 1 && x > 0 && x < w - 1) cls[y, x] = Air;
                }

        // 5. Hazards: none near the entrance or spawns. Without spinners, every hazard needs a surface (a spike);
        //    with them, floating hazards stay for CleanHazards to turn into spinners.
        var safe = new List<(int X, int Y)>(spawns);
        if (entrance is Door e) safe.Add(DoorCenter(e, h, w));
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (cls[y, x] != Hazard) continue;
                bool nearSafe = false;
                foreach (var (px, py) in safe)
                    if (Math.Abs(px - x) <= 3 && Math.Abs(py - y) <= 3) { nearSafe = true; break; }
                if (!o.Hazards || nearSafe) cls[y, x] = Air;   // spikes or spinners: CleanHazards decides
            }
    }

    private static int DominantSolid(int[,] cls, int y, int x)
    {
        int p = 0, s = 0;
        foreach (var (dy, dx) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) })
        {
            if (cls[y + dy, x + dx] == SolidPrimary) p++;
            else if (cls[y + dy, x + dx] == SolidSecondary) s++;
        }
        return s > p ? SolidSecondary : SolidPrimary;
    }

    private static (int X, int Y) DoorCenter(Door d, int h, int w)
    {
        int mid = (d.Start + d.End - 1) / 2;
        return d.Side switch
        {
            DoorSide.Left => (0, d.End - 1),
            DoorSide.Right => (w - 1, d.End - 1),
            DoorSide.Top => (mid, 0),
            _ => (mid, h - 1),
        };
    }

    private static SpikeDirection? SpikeDir(int[,] cls, int x, int y)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        bool S(int yy, int xx) => yy >= 0 && yy < h && xx >= 0 && xx < w && IsSolid(cls[yy, xx]);
        if (S(y + 1, x)) return SpikeDirection.Up;      // on a floor, pointing up
        if (S(y - 1, x)) return SpikeDirection.Down;    // under a ceiling
        if (S(y, x - 1)) return SpikeDirection.Right;   // on a wall to the left
        if (S(y, x + 1)) return SpikeDirection.Left;    // on a wall to the right
        return null;
    }

    private static List<Spike> ToSpikes(int[,] cls)
    {
        var list = new List<Spike>();
        for (int y = 0; y < cls.GetLength(0); y++)
            for (int x = 0; x < cls.GetLength(1); x++)
                if (cls[y, x] == Hazard && SpikeDir(cls, x, y) is SpikeDirection d)
                    list.Add(new Spike(x, y, d));
        return list;
    }

    private static List<Spinner> ToSpinners(int[,] cls)
    {
        var list = new List<Spinner>();
        for (int y = 0; y < cls.GetLength(0); y++)
            for (int x = 0; x < cls.GetLength(1); x++)
                if (cls[y, x] == Hazard && SpikeDir(cls, x, y) == null)
                    list.Add(new Spinner(x, y));
        return list;
    }

    // ----------------------------------------------------------------------------------
    // Reachability: A* over a tile-level jump/dash movement model
    // ----------------------------------------------------------------------------------

    /// <summary>Tile-scale movement: a full jump rises ~3 tiles, a dash covers ~4 tiles in one
    /// of 8 directions, wall jumps are limited per airtime (stamina). The player is 1x2 tiles.</summary>
    public const int JumpRise = 3, DashLength = 4, MaxWallJumps = 3;

    private readonly record struct State(int X, int Y, int Rise, int Dash, int WallJumps);

    public static Door? PickEntrance(List<Door> doors, IReadOnlyList<(int X, int Y)> spawns, int h, int w)
    {
        if (doors.Count == 0) return null;
        if (spawns.Count > 0)
        {
            var (sx, sy) = spawns[0];
            Door best = doors[0]; int bestD = int.MaxValue;
            foreach (var d in doors)
            {
                var (cx, cy) = DoorCenter(d, h, w);
                int dist = Math.Abs(cx - sx) + Math.Abs(cy - sy);
                if (dist < bestD) { bestD = dist; best = d; }
            }
            return best;
        }
        foreach (var side in new[] { DoorSide.Left, DoorSide.Bottom, DoorSide.Top, DoorSide.Right })
            foreach (var d in doors)
                if (d.Side == side) return d;
        return doors[0];
    }

    public static bool CheckReachable(int[,] cls, List<Door> doors, Door? entrance,
                                      IReadOnlyList<(int X, int Y)> spawns, bool requireAll)
    {
        if (entrance is null) return true;   // no doors: nothing to connect
        int exits = doors.Count - 1;
        int reached = CountReachable(cls, doors, entrance, spawns);
        return exits == 0 || (requireAll ? reached == exits : reached > 0);
    }

    /// <summary>
    /// Number of exits (doors other than the entrance) reachable from the entrance and the spawns.
    /// One exit is an A* search toward it; several share one flood fill of the movement states,
    /// which costs the same as a single exhaustive search however many doors the room has.
    /// </summary>
    public static int CountReachable(int[,] cls, List<Door> doors, Door? entrance, IReadOnlyList<(int X, int Y)> spawns)
    {
        if (entrance is not Door start) return 0;
        int h = cls.GetLength(0), w = cls.GetLength(1);
        var starts = StartStates(cls, start, h, w);
        foreach (var (x, y) in spawns)
            if (Clear(cls, x, y - 1) && Clear(cls, x, y - 2)) starts.Add(new State(x, y - 1, 0, 1, 0));
        if (starts.Count == 0) return 0;

        var exits = doors.Where(d => d != start).ToList();
        if (exits.Count == 0) return 0;
        if (exits.Count == 1) return AStar(cls, starts, exits[0], h, w) ? 1 : 0;

        bool[] reachedCell = FloodFill(cls, starts, h, w);
        int reached = 0;
        foreach (var d in exits)
            for (int i = d.Start; i < d.End; i++)
            {
                var (x, y) = d.Side switch
                {
                    DoorSide.Left => (0, i), DoorSide.Right => (w - 1, i), DoorSide.Top => (i, 0), _ => (i, h - 1),
                };
                if (reachedCell[y * w + x]) { reached++; break; }
            }
        return reached;
    }

    /// <summary>
    /// Whether the player standing at a spawn can reach any doorway (the entrance included). The search stops
    /// at the first doorway tile, so a spawn in open space costs little and a sealed one only its pocket.
    /// </summary>
    public static bool SpawnEscapes(int[,] cls, List<Door> doors, (int X, int Y) spawn)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        var (sx, sy) = spawn;
        if (!Clear(cls, sx, sy - 1) || !Clear(cls, sx, sy - 2)) return false;
        var target = new bool[h * w];
        foreach (var d in doors)
            for (int i = d.Start; i < d.End; i++)
            {
                var (x, y) = d.Side switch
                {
                    DoorSide.Left => (0, i), DoorSide.Right => (w - 1, i), DoorSide.Top => (i, 0), _ => (i, h - 1),
                };
                target[y * w + x] = true;
            }
        const int rises = JumpRise + 1, dashes = 2, wjs = MaxWallJumps + 1;
        int Index(State s) => (((s.Y * w + s.X) * rises + s.Rise) * dashes + s.Dash) * wjs + s.WallJumps;
        var seen = new bool[h * w * rises * dashes * wjs];
        var queue = new Queue<State>();
        var start = new State(sx, sy - 1, 0, 1, 0);
        seen[Index(start)] = true;
        queue.Enqueue(start);
        var next = new List<State>(32);
        while (queue.Count > 0)
        {
            State cur = queue.Dequeue();
            if (target[cur.Y * w + cur.X] || (cur.Y > 0 && target[(cur.Y - 1) * w + cur.X])) return true;
            next.Clear();
            Expand(cls, cur, next);
            foreach (var n in next)
            {
                int i = Index(n);
                if (seen[i]) continue;
                seen[i] = true;
                queue.Enqueue(n);
            }
        }
        return false;
    }

    /// <summary>
    /// Fills small open pockets sealed inside rock (often lined with spikes) that the generator made: a pocket
    /// of air and hazards, fully walled in, with no kept tile and no spawn in it, becomes rock of the
    /// surrounding tileset. Nothing can be reached there, so it is only clutter.
    /// </summary>
    private static void FillSealedPockets(int[,] cls, char[,] tiles, bool[,] forced, IReadOnlyList<(int X, int Y)> spawns, int h, int w)
    {
        const int MaxPocket = 24;
        var seen = new bool[h, w];
        var cells = new List<(int X, int Y)>();
        var stack = new Stack<(int X, int Y)>();
        var spawnCells = new HashSet<(int, int)>();
        foreach (var (sx, sy) in spawns) { spawnCells.Add((sx, sy - 1)); spawnCells.Add((sx, sy - 2)); }
        for (int y0 = 1; y0 < h - 1; y0++)
            for (int x0 = 1; x0 < w - 1; x0++)
            {
                if (seen[y0, x0] || IsSolid(cls[y0, x0])) continue;
                bool open = false;
                cells.Clear();
                stack.Push((x0, y0));
                seen[y0, x0] = true;
                while (stack.Count > 0)
                {
                    var (x, y) = stack.Pop();
                    cells.Add((x, y));
                    if (x == 0 || y == 0 || x == w - 1 || y == h - 1 || forced[y, x] || spawnCells.Contains((x, y))) open = true;
                    foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
                    {
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h || seen[ny, nx] || IsSolid(cls[ny, nx])) continue;
                        seen[ny, nx] = true;
                        stack.Push((nx, ny));
                    }
                }
                if (open || cells.Count > MaxPocket) continue;
                // Fill with the most common tileset character around the pocket.
                var around = new Dictionary<char, int>();
                foreach (var (x, y) in cells)
                    foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
                        if (IsSolid(cls[ny, nx]) && tiles[ny, nx] != '0')
                            around[tiles[ny, nx]] = around.GetValueOrDefault(tiles[ny, nx]) + 1;
                if (around.Count == 0) continue;
                char fill = around.OrderByDescending(kv => kv.Value).First().Key;
                foreach (var (x, y) in cells)
                {
                    cls[y, x] = SolidPrimary;
                    tiles[y, x] = fill;
                }
            }
    }

    /// <summary>Every tile the player's body (feet or head) can occupy from the start states.</summary>
    private static bool[] FloodFill(int[,] cls, List<State> starts, int h, int w)
    {
        const int rises = JumpRise + 1, dashes = 2, wjs = MaxWallJumps + 1;
        int Index(State s) => (((s.Y * w + s.X) * rises + s.Rise) * dashes + s.Dash) * wjs + s.WallJumps;
        var seen = new bool[h * w * rises * dashes * wjs];
        var cells = new bool[h * w];
        var queue = new Queue<State>();
        foreach (var s in starts)
            if (!seen[Index(s)]) { seen[Index(s)] = true; queue.Enqueue(s); }
        var next = new List<State>(32);
        while (queue.Count > 0)
        {
            State cur = queue.Dequeue();
            cells[cur.Y * w + cur.X] = true;
            if (cur.Y > 0) cells[(cur.Y - 1) * w + cur.X] = true;
            next.Clear();
            Expand(cls, cur, next);
            foreach (var n in next)
            {
                int i = Index(n);
                if (seen[i]) continue;
                seen[i] = true;
                queue.Enqueue(n);
            }
        }
        return cells;
    }

    private static List<State> StartStates(int[,] cls, Door d, int h, int w)
    {
        var s = new List<State>();
        void Add(int x, int y, int rise) { if (Clear(cls, x, y) && Clear(cls, x, y - 1)) s.Add(new State(x, y, rise, 1, 0)); }
        switch (d.Side)
        {
            case DoorSide.Left: for (int y = d.Start; y < d.End; y++) Add(0, y, 0); break;
            case DoorSide.Right: for (int y = d.Start; y < d.End; y++) Add(w - 1, y, 0); break;
            case DoorSide.Top: for (int x = d.Start; x < d.End; x++) Add(x, 1, 0); break;      // dropping in
            case DoorSide.Bottom: for (int x = d.Start; x < d.End; x++) Add(x, h - 1, JumpRise); break; // upward transition boost
        }
        return s;
    }

    private static bool InDoor(Door d, int x, int y, int h, int w) => d.Side switch
    {
        DoorSide.Left => x == 0 && y >= d.Start && y < d.End,
        DoorSide.Right => x == w - 1 && y >= d.Start && y < d.End,
        DoorSide.Top => y == 0 && x >= d.Start && x < d.End,
        _ => y == h - 1 && x >= d.Start && x < d.End,
    };

    private static bool Clear(int[,] cls, int x, int y)
        => y >= 0 && y < cls.GetLength(0) && x >= 0 && x < cls.GetLength(1) && cls[y, x] == Air;

    /// <summary>Out of bounds counts as wall on the left, right and top; below the room is a pit.</summary>
    private static bool Wall(int[,] cls, int x, int y)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        if (y >= h) return false;
        if (y < 0 || x < 0 || x >= w) return true;
        return IsSolid(cls[y, x]);
    }

    private static bool Fits(int[,] cls, int x, int y) => Clear(cls, x, y) && (y - 1 < 0 ? Clear(cls, x, 0) : Clear(cls, x, y - 1));

    private static bool AStar(int[,] cls, List<State> starts, Door goal, int h, int w)
    {
        var (gx, gy) = DoorCenter(goal, h, w);
        int Heuristic(State s) => (Math.Max(Math.Abs(s.X - gx), Math.Abs(s.Y - gy)) + DashLength - 1) / DashLength;

        var open = new PriorityQueue<State, int>();
        var cost = new Dictionary<State, int>();
        foreach (var s in starts) { cost[s] = 0; open.Enqueue(s, Heuristic(s)); }

        var next = new List<State>(32);
        while (open.TryDequeue(out State cur, out _))
        {
            int g = cost[cur];
            if (InDoor(goal, cur.X, cur.Y, h, w) || InDoor(goal, cur.X, cur.Y - 1, h, w)) return true;
            next.Clear();
            Expand(cls, cur, next);
            foreach (var n in next)
            {
                if (cost.TryGetValue(n, out int old) && old <= g + 1) continue;
                cost[n] = g + 1;
                open.Enqueue(n, g + 1 + Heuristic(n));
            }
        }
        return false;
    }

    private static void Expand(int[,] cls, State s, List<State> next)
    {
        int x = s.X, y = s.Y;
        bool grounded = Wall(cls, x, y + 1);
        int dash = grounded ? 1 : s.Dash;
        int wj = grounded ? 0 : s.WallJumps;
        int rise = grounded ? 0 : s.Rise;

        void Try(int nx, int ny, int nRise, int nDash, int nWj)
        {
            if (Fits(cls, nx, ny)) next.Add(new State(nx, ny, nRise, nDash, nWj));
        }

        if (grounded)
        {
            Try(x - 1, y, 0, 1, 0);
            Try(x + 1, y, 0, 1, 0);
            for (int dx = -1; dx <= 1; dx++) Try(x + dx, y - 1, JumpRise - 1, 1, 0);   // jump
        }
        else if (rise > 0)
        {
            bool moved = false;
            for (int dx = -1; dx <= 1; dx++)
                if (Fits(cls, x + dx, y - 1)) { next.Add(new State(x + dx, y - 1, rise - 1, dash, wj)); moved = true; }
            if (!moved) next.Add(new State(x, y, 0, dash, wj));   // bonked a ceiling: start falling
        }
        else
        {
            for (int dx = -1; dx <= 1; dx++) Try(x + dx, y + 1, 0, dash, wj);       // fall with air control
            Try(x - 1, y, 0, dash, wj);                                              // drift at the apex
            Try(x + 1, y, 0, dash, wj);
        }

        // Wall jump / climb jump off an adjacent wall.
        if (!grounded && wj < MaxWallJumps)
        {
            bool wallL = Wall(cls, x - 1, y) || Wall(cls, x - 1, y - 1);
            bool wallR = Wall(cls, x + 1, y) || Wall(cls, x + 1, y - 1);
            if (wallL || wallR)
                for (int dx = -1; dx <= 1; dx++) Try(x + dx, y - 1, JumpRise - 1, dash, wj + 1);
        }

        // Dash in 8 directions, stopping at walls or hazards.
        if (dash > 0)
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int cx = x, cy = y;
                    for (int k = 0; k < DashLength && Fits(cls, cx + dx, cy + dy); k++) { cx += dx; cy += dy; }
                    if (cx != x || cy != y) next.Add(new State(cx, cy, 0, 0, wj));
                }
    }

    // ----------------------------------------------------------------------------------

    private float Gaussian()
    {
        double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
        return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
    }
}
