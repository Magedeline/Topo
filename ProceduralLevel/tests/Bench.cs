using System.Diagnostics;
using System.Text.Json;
using Celeste.Mod.ProceduralLevel;

/// <summary>
/// Regenerates real map rooms the way the mod does in game (authored terrain, entity keep-mask, sections)
/// and writes every result as JSON.
/// </summary>
static class Bench
{
    sealed record InRoom(string map, string name, string[] grid, int[][] spawns, float[][]? entities, int style = -1,
                         Dictionary<string, int>? chars = null)
    {
        /// <summary>The mod's spinner choice for this room, from its real tileset characters.</summary>
        public bool Spinners => RoomGenerator.SpinnersSuit((chars ?? new()).ToDictionary(kv => kv.Key[0], kv => kv.Value)) ?? false;
    }

    public static int Run(string modelPath, string roomsPath, int tries, string outPath)
    {
        var rooms = JsonSerializer.Deserialize<List<InRoom>>(File.ReadAllText(roomsPath))!;
        var usable = rooms.Where(r => r.grid.Length >= 4 && r.grid[0].Length >= 4)
                          .Select(r => (room: r, cls: ToClasses(r.grid)))
                          .Where(x => RoomGenerator.FindDoors(DoorMask(x.cls)).Count > 0)
                          .Where(x => x.cls.Length >= (int.TryParse(Environment.GetEnvironmentVariable("BENCH_MIN_TILES"), out int mt) ? mt : 0))
                          .ToList();

        // Even share per map, rooms picked at random (fixed seed) without repeats while they last.
        var rng = new Random(20261205);
        var maps = usable.Select(x => x.room.map).Distinct().OrderBy(m => m).ToList();
        var picks = new List<(InRoom room, int[,] cls)>();
        for (int i = 0; i < maps.Count; i++)
        {
            int share = tries / maps.Count + (i < tries % maps.Count ? 1 : 0);
            var pool = usable.Where(x => x.room.map == maps[i]).OrderBy(_ => rng.Next()).ToList();
            for (int k = 0; k < share; k++) picks.Add(pool[k % pool.Count]);
        }

        using var gen = new RoomGenerator(File.ReadAllBytes(modelPath));
        var results = new List<Dictionary<string, object?>>();
        var total = Stopwatch.StartNew();
        int seed = 1;
        foreach (var (room, cls) in picks)
        {
            int h = cls.GetLength(0), w = cls.GetLength(1);
            bool[,] mask = DoorMask(cls);
            var doors = RoomGenerator.FindDoors(mask);
            var spawns = room.spawns.Select(s => (s[0], s[1])).ToList();
            var entrance = RoomGenerator.PickEntrance(doors, spawns, h, w);
            bool originalAll = RoomGenerator.CheckReachable(cls, doors, entrance, spawns, requireAll: true);
            bool originalAny = RoomGenerator.CheckReachable(cls, doors, entrance, spawns, requireAll: false);

            // Authored tiles as the game sees them: hazards are entities, so their cells are air.
            var authored = new char[h, w];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    authored[y, x] = cls[y, x] switch { RoomGenerator.SolidPrimary => '1', RoomGenerator.SolidSecondary => '3', _ => '0' };
            bool[,] keep = KeepMask(room.entities ?? Array.Empty<float[]>(), w, h);

            var sw = Stopwatch.StartNew();
            // The class grid has lost the tileset characters, so the room's style comes from the exporter
            // (the same rule the mod applies to the real tiles).
            var opts = new GenerationOptions { MaxAttempts = int.TryParse(Environment.GetEnvironmentVariable("BENCH_ATTEMPTS"), out int ma) ? ma : 10, TimeBudgetMs = int.TryParse(Environment.GetEnvironmentVariable("BENCH_BUDGET_MS"), out int tb) ? tb : 300, Seed = seed++, Style = room.style >= 0 ? (TerrainStyle)room.style : null, Spinners = room.Spinners, SurfaceOnly = Environment.GetEnvironmentVariable("BENCH_SURFACE") == "1" };
            var r = gen.Generate(authored, mask, spawns, opts, keep);
            sw.Stop();

            var outGrid = new string[h];
            int changed = 0;
            for (int y = 0; y < h; y++)
            {
                var row = new char[w];
                for (int x = 0; x < w; x++)
                {
                    row[x] = r.Tiles[y, x] switch { '1' => '1', '3' => '2', _ => '0' };
                    if (r.Tiles[y, x] != authored[y, x]) changed++;
                }
                outGrid[y] = new string(row);
            }
            foreach (var s in r.Spikes)
            {
                var row = outGrid[s.Y].ToCharArray();
                row[s.X] = "UDLR"[(int)s.Direction];
                outGrid[s.Y] = new string(row);
            }
            foreach (var s in r.Spinners)
            {
                var row = outGrid[s.Y].ToCharArray();
                row[s.X] = 'S';
                outGrid[s.Y] = new string(row);
            }
            int keptTiles = 0;
            foreach (bool k in keep) if (k) keptTiles++;
            // Spawns that get out of the authored room but are sealed in by the generated one.
            var outCls = new int[h, w];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    outCls[y, x] = r.Tiles[y, x] == '0' ? RoomGenerator.Air : RoomGenerator.SolidPrimary;
            foreach (var s in r.Spikes) outCls[s.Y, s.X] = RoomGenerator.Hazard;
            foreach (var s in r.Spinners) outCls[s.Y, s.X] = RoomGenerator.Hazard;
            int trapped = doors.Count == 0 ? 0 : spawns.Distinct().Count(p =>
                RoomGenerator.SpawnEscapes(cls, doors, p) && !RoomGenerator.SpawnEscapes(outCls, doors, p));
            int pockets = SealedPockets(outCls, 24, keep, cls);
            int floating = FloatingBlocks(outCls, cls);
            results.Add(new Dictionary<string, object?>
            {
                ["map"] = room.map, ["name"] = room.name, ["w"] = w, ["h"] = h,
                ["style"] = r.Style?.ToString().ToLowerInvariant(),
                ["doors"] = doors.Select(d => new { side = d.Side.ToString(), start = d.Start, end = d.End }).ToList(),
                ["entrance"] = entrance is Door e ? new { side = e.Side.ToString(), start = e.Start, end = e.End } : null,
                ["spawns"] = room.spawns,
                ["reachable"] = r.Reachable, ["changed"] = r.Changed, ["attempts"] = r.Attempts, ["outOfTime"] = r.OutOfTime,
                ["ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                ["spikes"] = r.Spikes.Count, ["spinners"] = r.Spinners.Count,
                ["changedTiles"] = changed, ["keptTiles"] = keptTiles,
                ["trappedSpawns"] = trapped, ["newPockets"] = pockets, ["floatingBlocks"] = floating,
                ["sections"] = r.Sections.Select(s => new { x = s.X, y = s.Y, w = s.W, h = s.H, regenerated = s.Regenerated }).ToList(),
                ["revertedSections"] = r.RevertedSections,
                ["exits"] = r.Exits, ["exitsReached"] = r.ExitsReached, ["authoredExitsReached"] = r.AuthoredExitsReached,
                ["originalReachableAll"] = originalAll, ["originalReachableAny"] = originalAny,
                ["original"] = room.grid, ["generated"] = outGrid,
            });
            Console.Write(!r.Reachable ? "x" : !r.Changed ? "-" : r.Sections.Count > 1 ? "s" : ".");
        }
        total.Stop();
        Console.WriteLine();
        File.WriteAllText(outPath, JsonSerializer.Serialize(new { model = Path.GetFileName(modelPath), tries = picks.Count, totalSeconds = total.Elapsed.TotalSeconds, results }));

        int ok = results.Count(o => (bool)o["reachable"]! && (bool)o["changed"]!);
        int untouched = results.Count(o => (bool)o["reachable"]! && !(bool)o["changed"]!);
        int failed = results.Count(o => !(bool)o["reachable"]!);
        int sectioned = results.Count(o => ((System.Collections.ICollection)o["sections"]!).Count > 1);
        double maxMs = results.Max(o => (double)o["ms"]!);
        Console.WriteLine($"{picks.Count} tries: {ok} regenerated, {untouched} left authored on purpose, {failed} failed (authored kept), "
            + $"{sectioned} sectioned, slowest {maxMs} ms, {total.Elapsed.TotalSeconds:F1} s total -> {outPath}");
        Console.WriteLine($"trapped spawns: {results.Sum(o => (int)o["trappedSpawns"]!)} in {results.Count(o => (int)o["trappedSpawns"]! > 0)} rooms; "
            + $"new sealed pockets (<=24 tiles): {results.Sum(o => Math.Max(0, (int)o["newPockets"]!))}; "
            + $"new floating blocks: {results.Sum(o => (int)o["floatingBlocks"]!)} in {results.Count(o => (int)o["floatingBlocks"]! > 0)} rooms; "
            + $"hazards added: {results.Sum(o => (int)o["spikes"]! + (int)o["spinners"]!)}; "
            + $"tiles changed: {100.0 * results.Sum(o => (int)o["changedTiles"]!) / results.Sum(o => (int)o["w"]! * (int)o["h"]!):F2}%");
        return 0;
    }

    /// <summary>Solid shapes (4-connected) in the result that touch no authored solid tile and no room edge:
    /// blocks floating in what was open air.</summary>
    static int FloatingBlocks(int[,] outCls, int[,] authored)
    {
        int h = outCls.GetLength(0), w = outCls.GetLength(1), count = 0;
        static bool Solid(int c) => c == RoomGenerator.SolidPrimary || c == RoomGenerator.SolidSecondary;
        var seen = new bool[h, w];
        var stack = new Stack<(int X, int Y)>();
        for (int y0 = 0; y0 < h; y0++)
            for (int x0 = 0; x0 < w; x0++)
            {
                if (seen[y0, x0] || !Solid(outCls[y0, x0])) continue;
                bool anchored = false;
                seen[y0, x0] = true; stack.Push((x0, y0));
                while (stack.Count > 0)
                {
                    var (x, y) = stack.Pop();
                    if (Solid(authored[y, x]) || x == 0 || y == 0 || x == w - 1 || y == h - 1) anchored = true;
                    foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
                        if (nx >= 0 && ny >= 0 && nx < w && ny < h && !seen[ny, nx] && Solid(outCls[ny, nx])) { seen[ny, nx] = true; stack.Push((nx, ny)); }
                }
                if (!anchored) count++;
            }
        return count;
    }

    /// <summary>
    /// Open pockets (air or hazards, 4-connected) of at most maxSize tiles that touch no room edge, hold no
    /// kept (entity) tile and differ from the authored room: clutter the generator made.
    /// </summary>
    private static int SealedPockets(int[,] cls, int maxSize, bool[,] keep, int[,] authored)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1), count = 0;
        var seen = new bool[h, w];
        var stack = new Stack<(int X, int Y)>();
        bool Open(int c) => c != RoomGenerator.SolidPrimary && c != RoomGenerator.SolidSecondary;
        for (int y0 = 0; y0 < h; y0++)
            for (int x0 = 0; x0 < w; x0++)
            {
                if (seen[y0, x0] || !Open(cls[y0, x0])) continue;
                int size = 0;
                bool edge = false, kept = false, made = false;
                stack.Push((x0, y0));
                seen[y0, x0] = true;
                while (stack.Count > 0)
                {
                    var (x, y) = stack.Pop();
                    size++;
                    if (x == 0 || y == 0 || x == w - 1 || y == h - 1) edge = true;
                    if (keep[y, x]) kept = true;
                    if (Open(authored[y, x]) != Open(cls[y, x])) made = true;
                    foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
                        if (nx >= 0 && ny >= 0 && nx < w && ny < h && !seen[ny, nx] && Open(cls[ny, nx]))
                        {
                            seen[ny, nx] = true;
                            stack.Push((nx, ny));
                        }
                }
                if (!edge && !kept && made && size <= maxSize) count++;
            }
        return count;
    }

    /// <summary>
    /// Same doorways and spawns, empty room, one generation per style (and none): shows what the style input does.
    /// Rooms of 1-4 screens, picked evenly across the maps.
    /// </summary>
    public static int Styles(string modelPath, string roomsPath, int count, string outPath)
    {
        var rooms = JsonSerializer.Deserialize<List<InRoom>>(File.ReadAllText(roomsPath))!
            .Where(r => r.grid.Length >= 20 && r.grid.Length * r.grid[0].Length <= 4 * GenerationOptions.ScreenTiles)
            .Select(r => (room: r, cls: ToClasses(r.grid)))
            .Where(x => RoomGenerator.FindDoors(DoorMask(x.cls)).Count >= 2)
            .ToList();
        var rng = new Random(7);
        var maps = rooms.Select(x => x.room.map).Distinct().OrderBy(m => m).ToList();
        var picks = new List<(InRoom room, int[,] cls)>();
        for (int i = 0; picks.Count < count && i < count * 4; i++)
        {
            var pool = rooms.Where(x => x.room.map == maps[i % maps.Count]).ToList();
            var p = pool[rng.Next(pool.Count)];
            if (!picks.Any(q => q.room.name == p.room.name && q.room.map == p.room.map)) picks.Add(p);
        }

        using var gen = new RoomGenerator(File.ReadAllBytes(modelPath));
        if (!gen.SupportsStyle) Console.WriteLine("note: this model has no style input; every style gives the same room");
        var styles = new TerrainStyle?[] { null, TerrainStyle.Indoor, TerrainStyle.Outdoor, TerrainStyle.Summit };
        var results = new List<object>();
        var stats = styles.ToDictionary(s => s?.ToString() ?? "None", _ => (solid: 0.0, reach: 0, n: 0));
        int seed = 100;
        foreach (var (room, cls) in picks)
        {
            int h = cls.GetLength(0), w = cls.GetLength(1);
            bool[,] mask = DoorMask(cls);
            var spawns = room.spawns.Select(s => (s[0], s[1])).ToList();
            var outs = new Dictionary<string, object>();
            int s0 = seed++;
            foreach (var st in styles)
            {
                var r = gen.Generate(mask, spawns, new GenerationOptions { Seed = s0, Style = st, Spinners = room.Spinners });
                var grid = new string[h];
                int solid = 0;
                for (int y = 0; y < h; y++)
                {
                    var row = new char[w];
                    for (int x = 0; x < w; x++)
                    {
                        row[x] = r.Tiles[y, x] == '0' ? '0' : r.Tiles[y, x] == '3' ? '2' : '1';
                        if (row[x] != '0') solid++;
                    }
                    grid[y] = new string(row);
                }
                foreach (var sp in r.Spikes)
                {
                    var row = grid[sp.Y].ToCharArray();
                    row[sp.X] = "UDLR"[(int)sp.Direction];
                    grid[sp.Y] = new string(row);
                }
                foreach (var sp in r.Spinners)
                {
                    var row = grid[sp.Y].ToCharArray();
                    row[sp.X] = 'S';
                    grid[sp.Y] = new string(row);
                }
                string key = st?.ToString() ?? "None";
                var a = stats[key];
                stats[key] = (a.solid + (double)solid / (w * h), a.reach + (r.Reachable ? 1 : 0), a.n + 1);
                outs[key.ToLowerInvariant()] = new { grid, reachable = r.Reachable, attempts = r.Attempts };
            }
            results.Add(new { map = room.map, name = room.name, w, h, roomStyle = room.style, original = room.grid, styles = outs });
        }
        File.WriteAllText(outPath, JsonSerializer.Serialize(new { model = Path.GetFileName(modelPath), results }));
        foreach (var (k, v) in stats)
            Console.WriteLine($"{k,-8} solid {100 * v.solid / Math.Max(1, v.n):F1}%  reachable {v.reach}/{v.n}");
        return 0;
    }

    /// <summary>The same keep-mask the mod builds from a room's entities (ProceduralLevelModule.EntityKeepMask).</summary>
    static bool[,] KeepMask(float[][] boxes, int w, int h)
    {
        var keep = new bool[h, w];
        foreach (var b in boxes)
        {
            int x0 = (int)Math.Floor(b[0] / 8f) - 1, y0 = (int)Math.Floor(b[1] / 8f) - 1;
            int x1 = (int)Math.Ceiling((b[0] + Math.Max(b[2], 8)) / 8f) + 1, y1 = (int)Math.Ceiling((b[1] + Math.Max(b[3], 8)) / 8f) + 1;
            for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
                for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
                    keep[y, x] = true;
        }
        return keep;
    }

    static int[,] ToClasses(string[] grid)
    {
        int h = grid.Length, w = grid.Max(r => r.Length);
        var g = new int[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < grid[y].Length; x++) g[y, x] = grid[y][x] - '0';
        return g;
    }

    static bool[,] DoorMask(int[,] cls)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        var m = new bool[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                m[y, x] = (y == 0 || x == 0 || y == h - 1 || x == w - 1) && cls[y, x] == RoomGenerator.Air;
        return m;
    }
}
