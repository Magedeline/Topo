using System.Text;

namespace CELMapViewer.Agent;

/// <summary>
/// Ground truth for the movement model: every room of a shipped map can be crossed. Rooms are stored in play order,
/// so an opening into an earlier room is an entry and one into a later room is the way on. For each room the model
/// starts where the game would put the player (the spawn nearest an entry, as Celeste respawns at the closest spawn)
/// and must reach a forward opening. <c>Topo --bench &lt;map.bin|dir&gt;</c> prints the misses grouped by the entities in them.
/// </summary>
public static class AnalyzerBench
{
    public sealed record Case(string Map, Room Room, List<(int X, int Y)> Starts, List<MapGraph.Opening> Entries, List<MapGraph.Opening> Goals);

    /// <summary>Rooms of a map with at least one forward exit, with their entry starts and goal openings.</summary>
    public static List<Case> Cases(string mapName, MapBin map)
    {
        var g = MapGraph.Analyze(map, detailed: false);
        var order = g.Rooms.Select((r, i) => (r, i)).ToDictionary(t => t.r, t => t.i);
        var cases = new List<Case>();
        foreach (var room in g.Rooms)
        {
            var ops = g.Openings.Where(o => o.Room == room && o.Status == "connected" && o.Neighbor != null).ToList();
            var goals = ops.Where(o => order[o.Neighbor!] > order[room]).ToList();
            var entries = ops.Where(o => order[o.Neighbor!] < order[room]).ToList();
            if (goals.Count == 0) continue;
            var starts = EntryStarts(room, entries, g.Built[room]);
            if (starts.Count == 0) continue;
            cases.Add(new Case(mapName, room, starts, entries, goals));
        }
        return cases;
    }

    /// <summary>Spawn cells the game would use for these entries (nearest spawn to each), or the room's first spawn when it has no entry.</summary>
    public static List<(int X, int Y)> EntryStarts(Room room, List<MapGraph.Opening> entries, RoomAnalysis built)
    {
        var spawns = room.EntitiesEl.Children.Where(MapModel.IsSpawn)
            .Select(e => (X: Math.Clamp((int)Math.Floor(e.Num("x") / 8f), 0, room.Cols - 1), Y: Math.Clamp((int)Math.Floor((e.Num("y") - 1) / 8f), 0, room.Rows - 1)))
            .ToList();
        if (entries.Count == 0) return spawns.Take(1).ToList();
        var starts = new HashSet<(int, int)>();
        foreach (var en in entries)
        {
            var cells = en.Cells.ToList();
            if (spawns.Count > 0)
            {
                var best = spawns.OrderBy(s => cells.Min(c => Math.Max(Math.Abs(c.X - s.X), Math.Abs(c.Y - s.Y)))).First();
                starts.Add(best);
            }
            else if (en.Exit.Side != "bottom") foreach (var c in cells) starts.Add(c);
        }
        return starts.ToList();
    }

    public static bool Passes(RoomAnalysis an, Case c) =>
        c.Goals.Any(o => an.Exits.Any(e => e.Side == o.Exit.Side && e.From == o.Exit.From && e.Reached));

    private static string Short(string name) { int s = name.LastIndexOf('/'); return (s >= 0 ? name[(s + 1)..] : name).ToLowerInvariant(); }

    public static int Run(string[] a)
    {
        if (a.Length == 0) { Console.Error.WriteLine("usage: Topo --bench <map.bin|dir> [filter] [list]"); return 2; }
        string filter = a.Length > 1 ? a[1] : "";
        bool list = a.Length > 2 && a[2] == "list";
        var files = Directory.Exists(a[0]) ? Directory.EnumerateFiles(a[0], "*.bin").OrderBy(f => f).ToList() : new List<string> { a[0] };
        int total = 0, basic = 0, adv = 0;
        var missTags = new Dictionary<string, int>();
        var perMap = new StringBuilder();
        var misses = new StringBuilder();
        foreach (var file in files)
        {
            string mapName = Path.GetFileNameWithoutExtension(file);
            if (filter.Length > 0 && !mapName.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            MapBin map;
            try { map = MapBin.Load(file); } catch (Exception ex) { Console.Error.WriteLine($"{file}: {ex.Message}"); continue; }
            int mt = 0, mb = 0, ma = 0;
            foreach (var c in Cases(mapName, map))
            {
                mt++;
                bool okB = Passes(RoomAnalysis.Analyze(c.Room, Tech.Basic, c.Starts), c);
                bool okA = okB || Passes(RoomAnalysis.Analyze(c.Room, Tech.Advanced, c.Starts), c);
                if (okB) mb++;
                if (okA) ma++;
                if (okA) continue;
                var tags = c.Room.EntitiesEl.Children.Select(e => Short(e.Name)).Where(n => n != "player").Distinct().OrderBy(n => n).ToList();
                foreach (var t in tags) missTags[t] = missTags.GetValueOrDefault(t) + 1;
                if (tags.Count == 0) missTags["(tiles only)"] = missTags.GetValueOrDefault("(tiles only)") + 1;
                if (list) misses.AppendLine($"MISS {mapName} {c.Room.Name} entries[{string.Join(",", c.Entries.Select(e => e.Exit.Label))}] goals[{string.Join(",", c.Goals.Select(e => e.Exit.Label))}] starts[{string.Join(" ", c.Starts.Select(s => $"{s.X},{s.Y}"))}] :: {string.Join(" ", tags)}");
            }
            total += mt; basic += mb; adv += ma;
            perMap.AppendLine($"{mapName,-22} rooms {mt,4}  basic {Pct(mb, mt),5}  +adv {Pct(ma, mt),5}");
        }
        Console.Write(perMap);
        Console.WriteLine($"TOTAL {total} rooms: basic {Pct(basic, total)}, with advanced {Pct(adv, total)}, misses {total - adv}");
        int synthBad = RunSynthetic();
        Console.WriteLine($"synthetic disagreements: {synthBad}");
        Console.WriteLine("entities in missed rooms (rooms containing each):");
        foreach (var (k, v) in missTags.OrderByDescending(kv => kv.Value).Take(40)) Console.WriteLine($"  {v,4}  {k}");
        Console.Write(misses);
        return 0;
    }

    /// <summary><c>Topo --bench-room &lt;map.bin&gt; &lt;room&gt; [adv]</c>: ASCII view of one bench case (S start, E goal, G stood on, : airborne, L launcher).</summary>
    public static int DumpRoom(string[] a)
    {
        var map = MapBin.Load(a[0]);
        var c = Cases(Path.GetFileNameWithoutExtension(a[0]), map).FirstOrDefault(x => x.Room.Name == a[1]);
        if (c == null) { Console.Error.WriteLine("no bench case for that room"); return 1; }
        var tech = a.Length > 2 && a[2] == "adv" ? Tech.Advanced : Tech.Basic;
        var an = RoomAnalysis.Analyze(c.Room, tech, c.Starts);
        var goal = new HashSet<(int, int)>(c.Goals.SelectMany(o => o.Cells));
        Console.WriteLine($"{c.Map} {c.Room.Name} {an.Cols}x{an.Rows} tech {tech} pass {Passes(an, c)} entries[{string.Join(",", c.Entries.Select(e => e.Exit.Label))}] goals[{string.Join(",", c.Goals.Select(e => e.Exit.Label))}]");
        Console.WriteLine("entities: " + string.Join(", ", c.Room.EntitiesEl.Children.Select(e => Short(e.Name)).GroupBy(n => n).Select(g2 => g2.Count() > 1 ? $"{g2.Key} x{g2.Count()}" : g2.Key)));
        foreach (var e in c.Room.EntitiesEl.Children.Where(e => e.Num("width") > 0 && !Short(e.Name).StartsWith("spikes")))
            Console.WriteLine($"  {Short(e.Name)} cell ({(int)(e.Num("x") / 8)},{(int)(e.Num("y") / 8)}) size {(int)(e.Num("width") / 8)}x{(int)(e.Num("height") / 8)} " + string.Join(" ", e.Attrs.Where(kv => kv.Key is not ("id" or "x" or "y" or "width" or "height" or "originX" or "originY")).Select(kv => $"{kv.Key}={kv.Value}")) + (e.Children.Count > 0 ? " nodes " + string.Join(" ", e.Children.Select(n => $"({(int)(n.Num("x") / 8)},{(int)(n.Num("y") / 8)})")) : ""));
        foreach (var t in c.Room.TriggersEl.Children)
            Console.WriteLine("trigger " + t.Name + " " + string.Join(" ", t.Attrs.Where(kv => kv.Key is not ("id" or "originX" or "originY")).Select(kv => $"{kv.Key}={kv.Value}")));
        for (int i = 0; i < an.Rides.Count; i++)
            Console.WriteLine($"  ride {Short(an.Rides[i].Name)} from {string.Join(" ", an.Rides[i].From.Take(6).Select(p => $"({p.X},{p.Y})"))}.. to {string.Join(" ", an.Rides[i].To.Take(6).Select(p => $"({p.X},{p.Y})"))}.. used={an.RideUsed(i)}");
        var sb = new StringBuilder();
        sb.Append("    "); for (int x = 0; x < an.Cols; x++) sb.Append(x % 10 == 0 ? (char)('0' + x / 10 % 10) : ' '); sb.AppendLine();
        for (int y = 0; y < an.Rows; y++)
        {
            sb.Append($"{y,3} ");
            for (int x = 0; x < an.Cols; x++)
            {
                char ch = an.Grid[x, y] switch { CellKind.Solid => '#', CellKind.Hazard => '^', CellKind.Platform => '-', CellKind.Water => '~', CellKind.Dream => 'd', CellKind.Breakable => 'b', CellKind.Phase => 'c', _ => '.' };
                if (ch is '.' or '~' or '-')
                {
                    if (an.ReachedGround(x, y)) ch = 'G'; else if (an.ReachedAir(x, y)) ch = ':';
                }
                if (an.Launchers.Any(l => l.X == x && l.Y == y)) ch = 'L';
                if (goal.Contains((x, y))) ch = an.ReachedAir(x, y) ? 'e' : 'E';
                if (c.Starts.Contains((x, y))) ch = 'S';
                sb.Append(ch);
            }
            sb.AppendLine();
        }
        Console.Write(sb);
        return 0;
    }

    // ---- synthetic cases: what must stay impossible (and a few that must work) ----

    /// <summary>Rooms drawn in ASCII ('#' solid, 'P' spawn, 'R' refill, '^' spikes up, 'B' crumble block, 'S' spring); the goal is the right-side opening.</summary>
    private static readonly (string Name, bool Basic, bool Adv, string[] Rows)[] Synthetic =
    {
        ("17-tile spiked pit", false, false, Pit(17, spikes: true)),
        ("18-tile bottomless pit (drift must not cross)", false, false, Pit(18, spikes: false)),
        ("10-tile pit needs a dash", true, true, Pit(10, spikes: true)),
        ("refill out of reach mid 34-tile pit", false, false, RefillPit(34)),
        ("refill mid 20-tile pit (jump, refill, dash)", true, true, RefillPit(20)),
        ("16-tall smooth wall", false, false, Wall(16, crumbleTop: false)),
        ("crumble block in a solid wall", false, false, Wall(16, crumbleTop: true)),
        ("spring under a 30-tall shaft", false, false, Shaft()),
        ("8-tall ledge, no wall (jump + up-dash)", true, true, Ledge(8)),
        ("11-tall ledge, no wall", false, false, Ledge(11)),
        ("4-tall ledge without a dash needs one", true, true, Ledge(4)),
    };

    private static string[] Frame(int w, int h)
    {
        var g = new char[h][];
        for (int y = 0; y < h; y++) { g[y] = new string('.', w).ToCharArray(); g[y][0] = '#'; g[y][w - 1] = '#'; }
        for (int x = 0; x < w; x++) { g[0][x] = '#'; }
        return g.Select(r => new string(r)).ToArray();
    }

    private static string[] Pit(int gap, bool spikes)
    {
        int w = 12 + gap + 12, h = 23;
        var g = Frame(w, h).Select(r => r.ToCharArray()).ToArray();
        for (int y = 15; y < h; y++)
            for (int x = 0; x < w; x++)
                if (x < 12 || x >= 12 + gap) g[y][x] = '#';
        if (spikes) for (int x = 12; x < 12 + gap; x++) { g[21][x] = '^'; g[22][x] = '#'; }
        g[14][3] = 'P';
        for (int y = 11; y <= 14; y++) g[y][w - 1] = '.';
        return g.Select(r => new string(r)).ToArray();
    }

    private static string[] RefillPit(int gap)
    {
        var g = Pit(gap, spikes: true).Select(r => r.ToCharArray()).ToArray();
        g[13][12 + gap / 2] = 'R';
        return g.Select(r => new string(r)).ToArray();
    }

    private static string[] Wall(int height, bool crumbleTop)
    {
        int w = 30, h = 30;
        var g = Frame(w, h).Select(r => r.ToCharArray()).ToArray();
        for (int x = 0; x < w; x++) for (int y = 26; y < h; y++) g[y][x] = '#';
        for (int y = 26 - height; y < 26; y++) for (int x = 14; x < w; x++) g[y][x] = '#';
        for (int y = 1; y < 26 - height; y++) for (int x = 14; x < 16; x++) g[y][x] = '#'; // the wall goes to the ceiling...
        if (crumbleTop) g[26 - height - 2][14] = 'B';                                          // ...except one crumble block in it
        g[25][3] = 'P';
        for (int y = 2; y <= 4; y++) g[y][w - 1] = '.';
        for (int y = 2; y <= 4; y++) for (int x = 16; x < w - 1; x++) g[y][x] = '.';
        return g.Select(r => new string(r)).ToArray();
    }

    /// <summary>Flat floor, then a ledge <paramref name="h"/> rows higher whose face is spiked (no climbing it); exit on the ledge's far side.</summary>
    private static string[] Ledge(int h)
    {
        int w = 30, rows = 30;
        var g = Frame(w, rows).Select(r => r.ToCharArray()).ToArray();
        for (int x = 0; x < w; x++) for (int y = 26; y < rows; y++) g[y][x] = '#';
        for (int y = 26 - h; y < 26; y++) { for (int x = 16; x < w; x++) g[y][x] = '#'; g[y][15] = 'K'; }
        g[25][3] = 'P';
        int top = 26 - h - 1;
        for (int y = top - 2; y <= top; y++) g[y][w - 1] = '.';
        return g.Select(r => new string(r)).ToArray();
    }

    private static string[] Shaft()
    {
        int w = 20, h = 40;
        var g = Frame(w, h).Select(r => r.ToCharArray()).ToArray();
        for (int x = 0; x < w; x++) for (int y = 36; y < h; y++) g[y][x] = '#';
        for (int y = 5; y < 36; y++) for (int x = 12; x < w; x++) g[y][x] = '#';
        g[35][4] = 'S'; g[35][2] = 'P';
        for (int y = 2; y <= 4; y++) { g[y][w - 1] = '.'; for (int x = 12; x < w - 1; x++) g[y][x] = '.'; }
        return g.Select(r => new string(r)).ToArray();
    }

    private static Room BuildSynthetic(string name, string[] rows)
    {
        int w = rows[0].Length, h = rows.Length;
        string solids = string.Join('\n', rows.Select(r => new string(r.Select(ch => ch == '#' ? '1' : '0').ToArray())));
        var level = MapModel.NewLevel(name, 0, 0, w * 8, h * 8, solids);
        var room = new Room(level);
        int id = 1;
        void Add(string type, float x, float y, int width = 0)
        {
            var e = new BinElement(type); e.Set("id", id++); MapCanvas.SetNum(e, "x", x); MapCanvas.SetNum(e, "y", y);
            if (width > 0) e.Set("width", width);
            room.EntitiesEl.Children.Add(e);
        }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                switch (rows[y][x])
                {
                    case 'P': Add("player", x * 8 + 4, (y + 1) * 8); break;
                    case 'R': Add("refill", x * 8 + 4, y * 8 + 4); break;
                    case '^': Add("spikesUp", x * 8, (y + 1) * 8, 8); break;
                    case 'B': Add("crumbleBlock", x * 8, y * 8, 8); break;
                    case 'S': Add("spring", x * 8 + 4, (y + 1) * 8); break;
                    case 'K': { var e = new BinElement("spikesLeft"); e.Set("id", id++); MapCanvas.SetNum(e, "x", (x + 1) * 8); MapCanvas.SetNum(e, "y", y * 8); e.Set("height", 8); room.EntitiesEl.Children.Add(e); break; }
                }
        return room;
    }

    /// <summary>Runs the synthetic cases; returns the number that disagree with their expectation.</summary>
    public static int RunSynthetic()
    {
        int bad = 0;
        Console.WriteLine("synthetic cases (expected basic/advanced -> got):");
        foreach (var (name, eb, ea, rows) in Synthetic)
        {
            var room = BuildSynthetic(name, rows);
            bool Reach(Tech t) => RoomAnalysis.Analyze(room, t).Exits.Any(e => e.Side == "right" && e.Reached);
            bool gb = Reach(Tech.Basic), ga = Reach(Tech.Advanced);
            bool ok = gb == eb && ga == ea;
            if (!ok) bad++;
            Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {name}: expected {Yn(eb)}/{Yn(ea)} got {Yn(gb)}/{Yn(ga)}");
        }
        return bad;
    }

    private static string Yn(bool b) => b ? "yes" : "no";

    private static string Pct(int a, int b) => b == 0 ? "-" : $"{100.0 * a / b:0}%";
}
