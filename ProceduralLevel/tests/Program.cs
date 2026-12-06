using System.Diagnostics;
using Celeste.Mod.ProceduralLevel;

// Usage: dotnet run -c Release -- <celeste_room_gen.onnx> [rooms.txt]
//   rooms.txt (from training/export_rooms.py): "# name" lines followed by rows of class digits 0-3.
//   With it, the movement model is checked on the real rooms too.

//        dotnet run -c Release -- --bench <model.onnx> <rooms.json> <tries> <out.json>
//   rooms.json from `export_rooms.py --json`: generates <tries> rooms, sampled evenly across the maps,
//   using each real room's doorways and spawns exactly as the mod does in game.

//        dotnet run -c Release -- --styles <model.onnx> <rooms.json> <rooms> <out.json>
//   Generates the same doorways (whole room, empty start) once per style, to compare the styles' shapes.

if (args.Length >= 5 && args[0] == "--bench") return Bench.Run(args[1], args[2], int.Parse(args[3]), args[4]);
if (args.Length >= 5 && args[0] == "--styles") return Bench.Styles(args[1], args[2], int.Parse(args[3]), args[4]);
if (args.Length < 1) { Console.WriteLine("usage: RoomGenTest <model.onnx> [rooms.txt]"); return 2; }
int failures = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what); if (!ok) failures++; }

using var gen = new RoomGenerator(File.ReadAllBytes(args[0]), seed: 1);

// 1. One-screen room: left door near the floor, right door higher up, spawn by the left door.
{
    Console.WriteLine("23x40, left + right doors:");
    var doors = new bool[23, 40];
    for (int y = 17; y <= 20; y++) doors[y, 0] = true;
    for (int y = 6; y <= 9; y++) doors[y, 39] = true;
    var spawns = new List<(int, int)> { (2, 21) };
    var sw = Stopwatch.StartNew();
    var r = gen.Generate(doors, spawns, new GenerationOptions { Seed = 7 });
    sw.Stop();
    Print(r);
    Check(r.Doors.Count == 2, $"found 2 doors ({r.Doors.Count})");
    Check(r.Reachable, $"reachable after {r.Attempts} attempt(s), {sw.ElapsedMilliseconds} ms");
    Check(Sealed(r.Tiles, doors), "perimeter sealed except doorways");
    Check(r.Tiles[21, 2] != '0' && r.Tiles[20, 2] == '0' && r.Tiles[19, 2] == '0', "spawn has floor and headroom");
}

// 2. Two-screen room (46x80) with a top and a bottom door: dynamic height/width.
{
    Console.WriteLine("46x80, bottom + top + right doors:");
    var doors = new bool[46, 80];
    for (int x = 10; x <= 14; x++) doors[45, x] = true;
    for (int x = 60; x <= 65; x++) doors[0, x] = true;
    for (int y = 30; y <= 33; y++) doors[y, 79] = true;
    var r = gen.Generate(doors, new List<(int, int)>(), new GenerationOptions { Seed = 11 });
    Print(r);
    Check(r.Tiles.GetLength(0) == 46 && r.Tiles.GetLength(1) == 80, "46x80 output");
    Check(r.Doors.Count == 3, $"found 3 doors ({r.Doors.Count})");
    Check(Sealed(r.Tiles, doors), "perimeter sealed except doorways");
    Console.WriteLine($"  reachable: {r.Reachable} after {r.Attempts} attempt(s)");
}

// 3. Success rate and variety over many seeds.
{
    var doors = new bool[23, 40];
    for (int y = 17; y <= 20; y++) doors[y, 0] = true;
    for (int y = 12; y <= 15; y++) doors[y, 39] = true;
    var spawns = new List<(int, int)> { (2, 21) };
    int ok = 0, firstTry = 0, n = 100; long ms = 0;
    var layouts = new HashSet<string>();
    for (int s = 0; s < n; s++)
    {
        var sw = Stopwatch.StartNew();
        var r = gen.Generate(doors, spawns, new GenerationOptions { Seed = 1000 + s });
        ms += sw.ElapsedMilliseconds;
        if (r.Reachable) ok++;
        if (r.Attempts == 1 && r.Reachable) firstTry++;
        layouts.Add(new string(r.Tiles.Cast<char>().ToArray()));
    }
    Console.WriteLine($"{n} seeds: {ok} reachable ({firstTry} on the first try), {layouts.Count} distinct layouts, {ms / (double)n:F1} ms avg");
    Check(ok >= n * 0.8, "at least 80% of seeds produce a reachable room");
    Check(layouts.Count >= n * 0.8, "re-rolls give different layouts");
}

// 4. The movement model against real rooms.
if (args.Length > 1)
{
    int total = 0, pass = 0;
    foreach (var (name, cls) in ReadRooms(args[1]))
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        var mask = new bool[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                mask[y, x] = (y == 0 || x == 0 || y == h - 1 || x == w - 1) && cls[y, x] == RoomGenerator.Air;
        var doors = RoomGenerator.FindDoors(mask);
        if (doors.Count < 2) continue;
        var entrance = RoomGenerator.PickEntrance(doors, new List<(int, int)>(), h, w);
        total++;
        if (RoomGenerator.CheckReachable(cls, doors, entrance, new List<(int, int)>(), requireAll: false)) pass++;
    }
    Console.WriteLine($"movement model on {total} real rooms with 2+ doors: {pass} have an entrance->exit path ({100.0 * pass / Math.Max(total, 1):F0}%)");
}

Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 1;

static bool Sealed(char[,] t, bool[,] doors)
{
    int h = t.GetLength(0), w = t.GetLength(1);
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
            if (y == 0 || x == 0 || y == h - 1 || x == w - 1)
                if (doors[y, x] != (t[y, x] == '0')) return false;
    return true;
}

static void Print(GenerationResult r)
{
    int h = r.Tiles.GetLength(0), w = r.Tiles.GetLength(1);
    var spikes = r.Spikes.ToDictionary(s => (s.X, s.Y), s => s.Direction switch
    {
        SpikeDirection.Up => '^', SpikeDirection.Down => 'v', SpikeDirection.Left => '<', _ => '>'
    });
    for (int y = 0; y < h; y++)
    {
        var line = new char[w];
        for (int x = 0; x < w; x++)
            line[x] = spikes.TryGetValue((x, y), out char c) ? c : r.Tiles[y, x] switch { '0' => ' ', '1' => '#', _ => '=' };
        Console.WriteLine("  |" + new string(line) + "|");
    }
}

static IEnumerable<(string, int[,])> ReadRooms(string path)
{
    string name = "";
    var rows = new List<string>();
    foreach (string raw in File.ReadLines(path).Append("# end"))
    {
        string line = raw.TrimEnd();
        if (line.StartsWith('#'))
        {
            if (rows.Count > 0)
            {
                var g = new int[rows.Count, rows[0].Length];
                for (int y = 0; y < rows.Count; y++)
                    for (int x = 0; x < rows[0].Length; x++) g[y, x] = rows[y][x] - '0';
                yield return (name, g);
            }
            name = line[1..].Trim();
            rows.Clear();
        }
        else if (line.Length > 0) rows.Add(line);
    }
}
