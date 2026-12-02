using CELMapViewer.Agent;

namespace CELMapViewer;

/// <summary>
/// Score-driven improvement of generated levels, on top of <see cref="PcgPipeline.Repair"/>. Every room is judged with
/// <see cref="RoomScore"/> in its level context (entries = openings toward earlier rooms of the route, goals = openings
/// toward later ones). Then:
/// 1. mechanics the route can skip are pruned (optional dream blocks become plain solid; optional or unreachable
///    launchers and refills are removed). The scorer's own switch-off test proves the way on survives;
/// 2. too-open rooms get terrain stamps (platforms, pillars, blocks) in empty space, kept only when the player can stand
///    on the stamp, the way on stays reachable, and the room score rises.
/// Each change is re-verified with the movement model; anything that loses the way on or the score is reverted.
/// </summary>
public static class PcgEnrich
{
    public sealed record Context(List<(int X, int Y)>? Starts, HashSet<string>? Goals, HashSet<string>? Entries);

    /// <summary>Level context per room (aligned with <c>res.Rooms</c>).</summary>
    public static List<Context> Contexts(PcgResult res)
    {
        var map = new MapBin { Root = new BinElement("Map") };
        var imported = MapModel.ImportPcg(map, res, "");
        string Bare(BinElement e) { string n = e.Str("name"); return n.StartsWith("lvl_") ? n[4..] : n; }
        var els = res.Rooms.Select(r => imported.First(e => Bare(e) == r.Name)).ToList(); // aligned with res.Rooms
        var g = MapGraph.Analyze(map, detailed: false);
        var byEl = g.Rooms.ToDictionary(r => r.El, r => r);
        int RouteIndex(int i) { int k = res.Route.IndexOf(res.Rooms[i].Name); return k >= 0 ? k : 1000 + i; }
        var orderOf = new Dictionary<Room, int>();
        for (int i = 0; i < els.Count; i++) orderOf[byEl[els[i]]] = RouteIndex(i);
        var list = new List<Context>();
        for (int i = 0; i < els.Count; i++)
        {
            var room = byEl[els[i]];
            var ops = g.Openings.Where(o => o.Room == room && o.Status == "connected" && o.Neighbor != null && orderOf.ContainsKey(o.Neighbor)).ToList();
            var entries = ops.Where(o => orderOf[o.Neighbor!] < orderOf[room]).ToList();
            var goals = ops.Where(o => orderOf[o.Neighbor!] > orderOf[room]).ToList();
            var starts = AnalyzerBench.EntryStarts(room, entries, g.Built[room]);
            list.Add(new Context(starts.Count > 0 ? starts : null,
                goals.Count > 0 ? goals.Select(o => o.Exit.Label).ToHashSet() : null,
                entries.Count > 0 ? entries.Select(o => o.Exit.Label).ToHashSet() : null));
        }
        return list;
    }

    public static RoomScore Score(PcgRoom r, Context c, Tier tier) =>
        RoomScore.Compute(PcgPipeline.TempRoom(r), tier, c.Starts, null, c.Goals, c.Entries);

    /// <summary>Score that counts a room the model can't cross as 0.</summary>
    public static double Effective(RoomScore s) => s.Verified ? s.Score : 0;

    /// <summary>Mean effective room score of a level.</summary>
    public static double Quality(PcgResult res, Tier tier)
    {
        if (res.Rooms.Count == 0) return 0;
        var ctx = Contexts(res);
        return res.Rooms.Select((r, i) => Effective(Score(r, ctx[i], tier))).Average();
    }

    /// <summary>The analyzer's mechanic key for a generated entity (see RoomAnalysis.Build), or null.</summary>
    private static string? KindOf(PcgEntity e)
    {
        string n = e.Name.ToLowerInvariant();
        if (n.Contains("dreamblock")) return "dream";
        if (n.Contains("refill") && !n.Contains("wall")) return "refill";
        if (n.Contains("bumper") || n.Contains("bigspinner")) return "bumper";
        if (n.StartsWith("wallspring")) return n.EndsWith("left") ? "wall spring right" : "wall spring left";
        if (n.Contains("spring")) return "spring";
        if (n.Contains("booster")) return e.Attrs.Any(a => a.Key == "red" && a.Value?.ToString()?.Equals("true", StringComparison.OrdinalIgnoreCase) == true) ? "red booster" : "booster";
        if (n.Contains("infinitestar") || n.Contains("feather")) return "feather";
        if (n.Contains("cloud")) return "cloud";
        return null;
    }

    private static char[][] Cells(PcgRoom r)
    {
        var g = new char[r.HTiles][];
        for (int y = 0; y < r.HTiles; y++)
        {
            g[y] = new char[r.WTiles];
            string row = y < r.Fg.Length ? r.Fg[y] : "";
            for (int x = 0; x < r.WTiles; x++) g[y][x] = x < row.Length ? row[x] : '0';
        }
        return g;
    }

    private static char TileOf(PcgRoom r) =>
        r.Fg.SelectMany(s => s).Where(c => c != '0').GroupBy(c => c).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault('1');

    private sealed record Snapshot(string[] Fg, List<PcgEntity> Entities);
    private static Snapshot Save(PcgRoom r) => new(r.Fg.ToArray(), r.Entities.ToList());
    private static void Restore(PcgRoom r, Snapshot s) { r.Fg = s.Fg; r.Entities = s.Entities; }

    /// <summary>Improves every room of a generated level; returns a log of what changed.</summary>
    public static List<string> Run(PcgResult res, Tier tier, int seed, int stampTries = 30)
    {
        var log = new List<string>();
        if (res.Rooms.Count == 0) return log;
        var ctx = Contexts(res);
        var rng = new Random(seed);
        for (int i = 0; i < res.Rooms.Count; i++)
        {
            var r = res.Rooms[i];
            var c = ctx[i];
            var cur = Score(r, c, tier);
            if (!cur.Verified) continue; // nothing to anchor on: the model can't cross it as generated
            double start = cur.Score;

            // 1. prune what the route never needs
            foreach (var (kind, state) in cur.Mechanics.ToList())
            {
                if (state is not ("optional" or "unused")) continue;
                var snap = Save(r);
                int changed = 0;
                if (kind == "dream")
                {
                    var g = Cells(r);
                    char t = TileOf(r);
                    foreach (var e in r.Entities.Where(e => KindOf(e) == "dream").ToList())
                    {
                        int x0 = e.X / 8, y0 = e.Y / 8, x1 = (e.X + (e.W ?? 8)) / 8, y1 = (e.Y + (e.H ?? 8)) / 8;
                        for (int y = Math.Max(0, y0); y < Math.Min(r.HTiles, y1); y++)
                            for (int x = Math.Max(0, x0); x < Math.Min(r.WTiles, x1); x++) g[y][x] = t;
                        r.Entities.Remove(e);
                        changed++;
                    }
                    r.Fg = g.Select(row => new string(row)).ToArray();
                }
                else if (kind != "ride")
                    changed = r.Entities.RemoveAll(e => KindOf(e) == kind);
                if (changed == 0) continue;
                var next = Score(r, c, tier);
                if (next.Verified && next.Score >= cur.Score - 0.01)
                {
                    log.Add($"{r.Name}: {(kind == "dream" ? "turned" : "removed")} {changed} {state} {kind}{(changed > 1 ? "s" : "")}{(kind == "dream" ? " into solid" : "")} ({cur.Score:0} -> {next.Score:0})");
                    cur = next;
                }
                else Restore(r, snap);
            }

            // 2. dead space: air the player never reaches (2+ tiles from any reached cell) becomes solid, as in vanilla rooms;
            //    it can't change how the room plays, only tightens it
            if (cur.Open > 0.62 && cur.Analysis is { } an0)
            {
                var snap = Save(r);
                var g = Cells(r);
                char tile = TileOf(r);
                var keep = KeepClear(r, an0);
                int filled = 0;
                for (int y = 0; y < r.HTiles; y++)
                    for (int x = 0; x < r.WTiles; x++)
                    {
                        if (g[y][x] != '0' || an0.Grid[x, y] != CellKind.Air || keep.Contains((x, y))) continue;
                        bool near = false;
                        for (int dy = -2; dy <= 2 && !near; dy++)
                            for (int dx = -2; dx <= 2 && !near; dx++)
                                if (an0.ReachedAir(x + dx, y + dy)) near = true;
                        if (!near) { g[y][x] = tile; filled++; }
                    }
                if (filled > 0)
                {
                    r.Fg = g.Select(row => new string(row)).ToArray();
                    var next = Score(r, c, tier);
                    if (next.Verified && next.Score >= cur.Score - 0.01) { log.Add($"{r.Name}: filled {filled} cells of unreachable dead space"); cur = next; }
                    else Restore(r, snap);
                }
            }

            // 3. terrain stamps the route actually uses (a new piece it lands on or grabs, or more real moves)
            int stamps = 0, misses = 0;
            for (int t = 0; t < stampTries && misses < 12 && (cur.RoutePieces < 3 || cur.Meaningful < 5); t++)
            {
                var g = Cells(r);
                var (sx, sy, sw, sh) = PickStamp(rng, r, g, cur);
                if (sw == 0) { misses++; continue; }
                var snap = Save(r);
                char tile = TileOf(r);
                for (int y = sy; y < sy + sh; y++) for (int x = sx; x < sx + sw; x++) g[y][x] = tile;
                r.Fg = g.Select(row => new string(row)).ToArray();
                var next = Score(r, c, tier);
                bool onRoute = next.Route.Any(h => h.X >= sx - 1 && h.X <= sx + sw && h.Y >= sy - 1 && h.Y <= sy + sh);
                bool used = onRoute && (next.RoutePieces > cur.RoutePieces || next.Meaningful > cur.Meaningful);
                if (next.Verified && used && next.Score > cur.Score + 0.5) { cur = next; stamps++; misses = 0; }
                else { Restore(r, snap); misses++; }
            }
            // 4. stray spinners (mid-air, away from terrain, other spinners and the route; vanilla has ~3%, the PCG model ~60%):
            //    move each onto the nearest terrain within 3 tiles, else remove it; keep the change only if the room survives
            int moved = 0, dropped = 0;
            foreach (var (px, py) in cur.StrayAt.ToList())
            {
                var e = r.Entities.FirstOrDefault(q => q.X == (int)px && q.Y == (int)py && q.Name.EndsWith("pinner"));
                if (e == null || cur.Analysis == null) continue;
                var snap = Save(r); // entity objects are shared with the snapshot, so a move is undone by hand
                int ox = e.X, oy = e.Y;
                var spot = AttachSpot(r, cur.Analysis, px, py);
                bool done = false;
                if (spot is { } sp)
                {
                    e.X = sp.X; e.Y = sp.Y;
                    var next = Score(r, c, tier);
                    if (next.Verified && next.Score >= cur.Score - 0.5) { cur = next; moved++; done = true; }
                    else { e.X = ox; e.Y = oy; Restore(r, snap); }
                }
                if (!done)
                {
                    r.Entities.Remove(e);
                    var next = Score(r, c, tier);
                    if (next.Verified && next.Score >= cur.Score - 0.5) { cur = next; dropped++; }
                    else Restore(r, snap);
                }
            }
            if (moved + dropped > 0) log.Add($"{r.Name}: stray spinners: {moved} attached to terrain, {dropped} removed");

            if (stamps > 0) log.Add($"{r.Name}: added {stamps} terrain piece{(stamps > 1 ? "s" : "")} the route uses (route now plays off {cur.RoutePieces} pieces, {cur.Meaningful} real moves)");
            if (cur.Score > start + 0.05) log.Add($"{r.Name}: room score {start:0} -> {cur.Score:0}");
        }
        return log;
    }

    /// <summary>Nearest spinner position (cell centre, room px) within 3 tiles that touches terrain and keeps clear of exits, spawns and other entities.</summary>
    private static (int X, int Y)? AttachSpot(PcgRoom r, RoomAnalysis an, float px, float py)
    {
        var keep = KeepClear(r, an);
        // KeepClear pads every entity, including this spinner; only other entities should block
        int cx0 = (int)Math.Floor(px / 8), cy0 = (int)Math.Floor(py / 8);
        var others = new HashSet<(int, int)>(r.Entities.Where(e => !(e.X == (int)px && e.Y == (int)py)).Select(e => (e.X / 8, e.Y / 8)));
        (int X, int Y)? best = null; double bestD = double.MaxValue;
        for (int dy = -3; dy <= 3; dy++)
            for (int dx = -3; dx <= 3; dx++)
            {
                int x = cx0 + dx, y = cy0 + dy;
                if (x < 1 || y < 1 || x >= an.Cols - 1 || y >= an.Rows - 1 || an.Grid[x, y] != CellKind.Air) continue;
                bool touches = an.Grid[x - 1, y] == CellKind.Solid || an.Grid[x + 1, y] == CellKind.Solid || an.Grid[x, y - 1] == CellKind.Solid || an.Grid[x, y + 1] == CellKind.Solid;
                if (!touches || others.Contains((x, y))) continue;
                bool nearExitOrSpawn = an.Exits.Any(ex => ex.Cells(an.Cols, an.Rows).Any(c => Math.Max(Math.Abs(c.X - x), Math.Abs(c.Y - y)) <= 4))
                    || r.Entities.Any(e => e.Name == "player" && Math.Max(Math.Abs(e.X / 8 - x), Math.Abs((e.Y - 1) / 8 - y)) <= 3);
                if (nearExitOrSpawn) continue;
                double d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; best = (x * 8 + 4, y * 8 + 4); }
            }
        return best;
    }

    /// <summary>Cells to leave open: around entities (spawns widely), exit mouths and the openings themselves.</summary>
    private static HashSet<(int, int)> KeepClear(PcgRoom r, RoomAnalysis an)
    {
        var keep = new HashSet<(int, int)>();
        foreach (var e in r.Entities)
        {
            int ex = e.X / 8, ey = e.Y / 8, ew = Math.Max(1, (e.W ?? 8) / 8), eh = Math.Max(1, (e.H ?? 8) / 8);
            int pad = e.Name == "player" ? 3 : 2;
            for (int y = ey - eh - pad; y <= ey + eh + pad; y++) for (int x = ex - pad; x <= ex + ew + pad; x++) keep.Add((x, y));
        }
        foreach (var ex in an.Exits)
            foreach (var (x, y) in ex.Cells(r.WTiles, r.HTiles))
                for (int dy = -4; dy <= 4; dy++) for (int dx = -4; dx <= 4; dx++) keep.Add((x + dx, y + dy));
        return keep;
    }

    /// <summary>A platform, pillar or block in empty space: clear of solids (one cell around, so it's a new piece), hazards,
    /// entities, spawns and exit mouths, at least 3 cells from the border.</summary>
    private static (int X, int Y, int W, int H) PickStamp(Random rng, PcgRoom r, char[][] g, RoomScore cur)
    {
        int w = r.WTiles, h = r.HTiles;
        var blocked = new HashSet<(int, int)>();
        foreach (var e in r.Entities)
        {
            int ex = e.X / 8, ey = e.Y / 8, ew = Math.Max(1, (e.W ?? 8) / 8), eh = Math.Max(1, (e.H ?? 8) / 8);
            int pad = e.Name == "player" ? 3 : 1;
            for (int y = ey - eh - pad; y <= ey + eh + pad; y++) for (int x = ex - pad; x <= ex + ew + pad; x++) blocked.Add((x, y));
        }
        if (cur.Analysis != null)
            foreach (var ex in cur.Analysis.Exits)
                foreach (var (x, y) in ex.Cells(w, h))
                    for (int dy = -4; dy <= 4; dy++) for (int dx = -4; dx <= 4; dx++) blocked.Add((x + dx, y + dy));
        for (int attempt = 0; attempt < 40; attempt++)
        {
            int kind = rng.Next(3);
            int sw = kind switch { 0 => rng.Next(3, 7), 1 => 2, _ => 3 };
            int sh = kind switch { 0 => rng.Next(1, 3), 1 => rng.Next(3, 7), _ => 3 };
            if (w - sw - 6 <= 0 || h - sh - 6 <= 0) continue;
            int sx = rng.Next(3, w - sw - 3), sy = rng.Next(3, h - sh - 3);
            bool ok = true;
            for (int y = sy - 1; y <= sy + sh && ok; y++)
                for (int x = sx - 1; x <= sx + sw && ok; x++)
                    if (y < 0 || x < 0 || y >= h || x >= w || g[y][x] != '0' || blocked.Contains((x, y))) ok = false;
            // room above it to stand on
            for (int x = sx; x < sx + sw && ok; x++) if (sy - 2 < 0 || g[sy - 2][x] != '0') ok = false;
            if (ok) return (sx, sy, sw, sh);
        }
        return (0, 0, 0, 0);
    }
}
