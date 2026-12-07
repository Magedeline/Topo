#if TOPO_AI
using PL = Celeste.Mod.ProceduralLevel;

namespace CELMapViewer;

/// <summary>
/// Room terrain from the trained model of the ProceduralLevel mod (PyTorch model exported to ONNX, run on the CPU).
/// Same inputs as <see cref="RoomTerrain"/>: the room's doorways, from the walls it shares with other rooms, and its
/// player spawns. The model draws the ground, platforms and hazards; spikes and spinners become entities marked
/// <see cref="RoomTerrain.Mark"/>, so regenerating replaces only them. AI edition only.
/// </summary>
public static class MlTerrain
{
    private static PL.RoomGenerator? _gen;

    private static PL.RoomGenerator Generator()
    {
        if (_gen != null) return _gen;
        using var s = typeof(MlTerrain).Assembly.GetManifestResourceStream("celeste_room_gen.onnx")
                      ?? throw new InvalidOperationException("The terrain model is not embedded in this build.");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return _gen = new PL.RoomGenerator(ms.ToArray());
    }

    /// <summary>Generates terrain for <paramref name="levels"/>; returns how many rooms the model solved (every exit reachable).</summary>
    public static string StyleName(int style) => style switch { 0 => "indoor", 1 => "outdoor", 2 => "open space", _ => "style from the tileset" };

    private static PL.TerrainStyle? StyleOf(int style) => style is >= 0 and <= 2 ? (PL.TerrainStyle)style : null;

    /// <summary>Door mask (rows, columns) of a room: its doorways open on the perimeter.</summary>
    private static bool[,] DoorMask(int w, int h, IEnumerable<RoomTerrain.Door> doors)
    {
        var mask = new bool[h, w];
        foreach (var d in doors)
            for (int i = d.A; i <= d.B; i++)
                switch (d.Side)
                {
                    case 'L' when i >= 0 && i < h: mask[i, 0] = true; break;
                    case 'R' when i >= 0 && i < h: mask[i, w - 1] = true; break;
                    case 'T' when i >= 0 && i < w: mask[0, i] = true; break;
                    case 'B' when i >= 0 && i < w: mask[h - 1, i] = true; break;
                }
        return mask;
    }

    /// <param name="style">-1 = from the tileset, 0 = indoor (City, Old Site, Resort, Temple, Core), 1 = outdoor (Prologue, Cliffside, Reflection), 2 = open space (Summit, Farewell).</param>
    public static (int Rooms, int Reachable) Fill(MapBin map, IReadOnlyList<BinElement> levels, int seed, Func<BinElement, char> tileFor, char bg, int style = -1)
    {
        var gen = Generator();
        var all = MapModel.Levels(map).Children;
        var doors = RoomTerrain.Doors(all);
        var rng = new WorldLayout.Rng(seed);
        int id = MapModel.NextId(map), reachable = 0;
        foreach (var l in levels)
        {
            var room = new Room(l);
            int w = room.Cols, h = room.Rows;
            var mask = DoorMask(w, h, doors[l]);
            var spawns = room.EntitiesEl.Children.Where(MapModel.IsSpawn).Select(e => (e.Int("x") / 8, e.Int("y") / 8 - 1)).ToList();
            char tile = tileFor(l);
            var o = new PL.GenerationOptions
            {
                PrimaryTile = tile, SecondaryTile = tile, Seed = rng.Next(int.MaxValue),
                Style = StyleOf(style) ?? PL.RoomGenerator.StyleOfChar(tile), FallbackStyle = PL.TerrainStyle.Outdoor,
            };
            var r = gen.Generate(mask, spawns, o);
            if (r.Reachable) reachable++;

            var fg = room.Grid(true);
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) fg[x, y] = r.Tiles[y, x];
            room.CommitGrid(true);
            if (bg != '0')
            {
                var g = room.Grid(false);
                for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) g[x, y] = bg;
                room.CommitGrid(false);
            }
            var ents = room.EntitiesEl.Children;
            ents.RemoveAll(e => e.Find(RoomTerrain.Mark) != null);
            void Add(BinElement e) { e.Set("id", id++); e.Set(RoomTerrain.Mark, true); ents.Add(e); }
            foreach (var s in r.Spikes)
            {
                bool vertical = s.Direction is PL.SpikeDirection.Left or PL.SpikeDirection.Right;
                var e = new BinElement("spikes" + s.Direction);
                e.Set("x", s.X * 8); e.Set("y", s.Y * 8);
                e.Set(vertical ? "height" : "width", 8);
                e.Set("type", "default");
                Add(e);
            }
            foreach (var s in r.Spinners)
            {
                var e = new BinElement("spinner");
                e.Set("x", s.X * 8 + 4); e.Set("y", s.Y * 8 + 4);
                e.Set("attachToSolid", false);
                Add(e);
            }
        }
        return (levels.Count, reachable);
    }

    /// <summary>One room's outcome in <see cref="RegenerateMap"/>.</summary>
    public sealed record RoomOutcome(string Room, int Cols, int Rows, string Status, string Detail);

    /// <summary>Vanilla chapters' fixed style from the map file name (as ProceduralLevel's VanillaChapterStyle and dataset.py).</summary>
    public static PL.TerrainStyle? VanillaStyle(string mapPath)
    {
        string stem = Path.GetFileNameWithoutExtension(mapPath);
        if (stem == "LostLevels") return PL.TerrainStyle.Summit;
        return stem.Split('-')[0].TrimEnd('H', 'X') switch
        {
            "1" or "2" or "3" or "5" or "9" => PL.TerrainStyle.Indoor,
            "0" or "4" or "6" => PL.TerrainStyle.Outdoor,
            "7" => PL.TerrainStyle.Summit,
            _ => null,
        };
    }

    /// <summary>
    /// Regenerates the terrain of every room of an existing map with the trained model, the way the ProceduralLevel
    /// mod does in game: from the authored room, keeping the ground under entities and around spawns, big rooms in
    /// screen-sized sections, and only accepting a layout that reaches at least as many exits as the authored room.
    /// A room with no accepted layout keeps its authored terrain and is reported as failed.
    /// <paramref name="surfaceOnly"/> (default) keeps the room's shape: only a 1-tile band on thick wall faces may change,
    /// the player's space and everything around entities stay as authored, no hazards are added, and changed tiles keep
    /// the authored tilesets. Every roll must still reach every exit, item, ride and launcher the authored room reaches.
    /// </summary>
    public static List<RoomOutcome> RegenerateMap(MapBin map, PL.TerrainStyle? style, int seed, int maxAttempts = 20, Action<RoomOutcome>? onRoom = null, int rerolls = 8, bool surfaceOnly = true, IReadOnlyCollection<BinElement>? only = null)
    {
        var gen = Generator();
        var all = MapModel.Levels(map).Children;
        var doorsOf = RoomTerrain.Doors(all);
        int id = MapModel.NextId(map);
        var mapTiles = new Dictionary<char, int>();
        foreach (var l in all)
            foreach (char c in l.Child("solids")?.Str("innerText") ?? "")
                if (c is not ('0' or ' ' or '\n' or '\r')) mapTiles[c] = mapTiles.GetValueOrDefault(c) + 1;
        var mapStyle = PL.RoomGenerator.DetectStyle(mapTiles);
        bool mapSpinners = PL.RoomGenerator.SpinnersSuit(mapTiles) ?? false;
        var outcomes = new List<RoomOutcome>();
        void Report(RoomOutcome r) { outcomes.Add(r); onRoom?.Invoke(r); }
        foreach (var l in all.ToList())
        {
            if (only != null && !only.Contains(l)) continue;
            var room = new Room(l);
            string name = room.Name;
            int w = room.Cols, h = room.Rows;
            try
            {
                var fg = room.Grid(true);
                var tiles = new char[h, w];
                bool any = false;
                for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { tiles[y, x] = fg[x, y]; any |= fg[x, y] is not ('0' or ' '); }
                bool[,] doors = any ? PL.RoomGenerator.DoorMaskFromTiles(tiles) : DoorMask(w, h, doorsOf[l]);
                if (!any)
                    for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
                        if ((y == 0 || x == 0 || y == h - 1 || x == w - 1) && !doors[y, x]) tiles[y, x] = '1';
                var ents = room.EntitiesEl.Children;
                var spawns = ents.Where(MapModel.IsSpawn).Select(e => (e.Int("x") / 8, e.Int("y") / 8)).ToList();
                var keep = new bool[h, w];
                foreach (var e in ents.Where(e => !MapModel.IsSpawn(e)))
                    PL.RoomGenerator.KeepEntity(keep, e.Name, e.Int("x"), e.Int("y"), e.Int("width"), e.Int("height"),
                        e.Children.Where(n => n.Name == "node").Select(n => ((float)n.Int("x"), (float)n.Int("y"))).ToList());

                // What the player reaches in the authored room (Topo's movement model): every exit, item, ride and
                // launcher reached there must still be reached in the new room, or the roll is rejected.
                var orig = new char[w, h];
                for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) orig[x, y] = fg[x, y];
                var before = Agent.RoomAnalysis.Analyze(room, Agent.Tech.Basic);
                // The player's space stays the player's: air the player moves through in the authored room
                // (reached with advanced tech, so nothing a player uses is missed) keeps its authored value. New terrain
                // only reshapes the authored walls and air nobody reaches; it never fills the route.
                var reach = Agent.RoomAnalysis.Analyze(room, Agent.Tech.Advanced);
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        if (orig[x, y] is '0' or ' ' && reach.ReachedAir(x, y)) keep[y, x] = true;
                // Surface detail only: the room keeps its shape. The only tiles that may change are a 1-tile band on
                // wall faces (a solid tile next to air, with at least 2 more solid tiles behind it, so floors,
                // platforms and thin walls never get holes) and air nobody reaches next to a wall. Room borders stay.
                if (surfaceOnly)
                {
                    bool Solid(int x, int y) => x >= 0 && y >= 0 && x < w && y < h && orig[x, y] is not ('0' or ' ');
                    var dirs = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) };
                    for (int y = 0; y < h; y++)
                        for (int x = 0; x < w; x++)
                        {
                            if (keep[y, x]) continue;
                            bool band = false;
                            if (x > 0 && y > 0 && x < w - 1 && y < h - 1)
                            {
                                if (Solid(x, y))
                                    foreach (var (dx, dy) in dirs)
                                        band |= !Solid(x + dx, y + dy) && Solid(x - dx, y - dy) && Solid(x - 2 * dx, y - 2 * dy);
                                else
                                    foreach (var (dx, dy) in dirs) band |= Solid(x + dx, y + dy);
                            }
                            if (!band) keep[y, x] = true;
                        }
                }
                int entCount = ents.Count;
                string lost = "", exits = "";
                PL.GenerationResult? r = null;
                bool ok = false;
                int roll = 0;
                for (; roll < rerolls && !ok; roll++)
                {
                    var o = new PL.GenerationOptions
                    {
                        Style = style, FallbackStyle = mapStyle, FallbackSpinners = mapSpinners,
                        MaxAttempts = maxAttempts, TimeBudgetMs = 0, Hazards = !surfaceOnly,
                        Seed = seed ^ name.GetHashCode(StringComparison.Ordinal) ^ (roll * 7919),
                    };
                    r = gen.Generate((char[,])tiles.Clone(), doors, spawns, o, keep);
                    exits = $"exits {r.ExitsReached}/{r.Exits} (authored {r.AuthoredExitsReached}/{r.Exits})";
                    if (!r.Reachable || !r.Changed) break;
                    Apply(r);
                    lost = Lost(before, Agent.RoomAnalysis.Analyze(room, Agent.Tech.Basic));
                    if (lost.Length == 0) ok = true;
                    else Revert();
                }
                if (r == null || !r.Reachable)
                {
                    Report(new(name, w, h, "failed", $"no layout passed the reachability check in {r?.Attempts} attempts (every exit the authored room reaches, and every spawn able to leave the room); best layout: {exits}; authored terrain kept"));
                    continue;
                }
                if (!r.Changed)
                {
                    string why = r.Sections.Count == 0 ? "nothing to regenerate"
                        : r.RevertedSections > 0 ? "the movement model can't solve the authored room (it relies on entities), left as authored"
                        : "no section qualified (entities, open sky or solid rock cover it)";
                    Report(new(name, w, h, "kept", why));
                    continue;
                }
                if (!ok)
                {
                    Report(new(name, w, h, "failed", $"every one of {rerolls} layouts cut the player off from something the authored room reaches (last: {lost}); authored terrain kept"));
                    continue;
                }
                int regen = r.Sections.Count(x => x.Regenerated);
                Report(new(name, w, h, "regenerated",
                    $"{r.Style?.ToString() ?? "no style"}, {(r.Sections.Count > 1 ? $"{regen}/{r.Sections.Count} sections" : "whole room")}, {r.Spikes.Count} spikes, {r.Spinners.Count} spinners, {exits}, roll {roll}, attempt {r.Attempts}"));

                void Revert()
                {
                    for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) fg[x, y] = orig[x, y];
                    room.CommitGrid(true);
                    ents.RemoveRange(entCount, ents.Count - entCount);
                }
                void Apply(PL.GenerationResult res)
                {
                    for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
                    {
                        char c = res.Tiles[y, x];
                        // A tile that stays solid keeps its authored tileset; a new solid tile takes the tileset of
                        // the authored wall it grows from (most common solid neighbour), so City stays stone, not snow.
                        if (c is not ('0' or ' '))
                        {
                            if (orig[x, y] is not ('0' or ' ')) c = orig[x, y];
                            else if (NeighbourTile(orig, x, y, w, h) is char n) c = n;
                        }
                        fg[x, y] = c;
                    }
                    room.CommitGrid(true);
                    void Add(BinElement e) { e.Set("id", id++); ents.Add(e); }
                    foreach (var sp in res.Spikes)
                    {
                        var (en, px, py) = sp.Direction switch
                        {
                            PL.SpikeDirection.Up => ("spikesUp", sp.X * 8, (sp.Y + 1) * 8),
                            PL.SpikeDirection.Down => ("spikesDown", sp.X * 8, sp.Y * 8),
                            PL.SpikeDirection.Right => ("spikesRight", sp.X * 8, sp.Y * 8),
                            _ => ("spikesLeft", (sp.X + 1) * 8, sp.Y * 8),
                        };
                        var e = new BinElement(en);
                        e.Set("x", px); e.Set("y", py);
                        e.Set(sp.Direction is PL.SpikeDirection.Left or PL.SpikeDirection.Right ? "height" : "width", 8);
                        e.Set("type", "default");
                        Add(e);
                    }
                    foreach (var sp in res.Spinners)
                    {
                        var e = new BinElement("spinner");
                        e.Set("x", sp.X * 8 + 4); e.Set("y", sp.Y * 8 + 4);
                        e.Set("attachToSolid", false);
                        Add(e);
                    }
                }
            }
            catch (Exception ex)
            {
                Report(new(name, w, h, "failed", $"error: {ex.GetType().Name}: {ex.Message}; authored terrain kept"));
            }
        }
        return outcomes;
    }

    /// <summary>What the authored analysis reaches that the new one doesn't: exits (matched by side and overlap, since
    /// a regenerated wall may shift an opening's ends), items, rides and launchers. Empty when nothing was lost.</summary>
    private static string Lost(Agent.RoomAnalysis before, Agent.RoomAnalysis after)
    {
        var lost = new List<string>();
        foreach (var e in before.Exits.Where(e => e.Reached))
            if (!after.Exits.Any(x => x.Reached && x.Side == e.Side && x.From <= e.To && e.From <= x.To)) lost.Add($"exit {e.Label}");
        foreach (var it in before.Items.Where(i => i.Reachable))
            if (!after.Items.Any(x => x.Reachable && x.Name == it.Name && x.Id == it.Id)) lost.Add($"{it.Name} at {it.X},{it.Y}");
        for (int i = 0; i < before.Rides.Count; i++)
            if (before.RideUsed(i) && !(i < after.Rides.Count && after.RideUsed(i))) lost.Add($"ride {before.Rides[i].Name}");
        for (int i = 0; i < before.Launchers.Count; i++)
            if (before.LauncherUsed(i) && !(i < after.Launchers.Count && after.LauncherUsed(i))) lost.Add($"{before.Launchers[i].Kind} at {before.Launchers[i].X},{before.Launchers[i].Y}");
        return string.Join(", ", lost);
    }

    /// <summary>Most common authored solid tile around (x, y) (8 neighbours, then 2 tiles out), or null.</summary>
    private static char? NeighbourTile(char[,] orig, int x, int y, int w, int h)
    {
        for (int r = 1; r <= 2; r++)
        {
            var counts = new Dictionary<char, int>();
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    char c = orig[nx, ny];
                    if (c is not ('0' or ' ')) counts[c] = counts.GetValueOrDefault(c) + 1;
                }
            if (counts.Count > 0) return counts.MaxBy(kv => kv.Value).Key;
        }
        return null;
    }
}
#endif
