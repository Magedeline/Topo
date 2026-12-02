using System.Text.Json.Nodes;

namespace CELMapViewer.Agent;

/// <summary>Difficulty tier a room is judged against (collab tiers).</summary>
public enum Tier { Beginner, Intermediate, Advanced, Expert, Grandmaster }

/// <summary>
/// "Is this room interesting, or just passable?" On top of <see cref="RoomAnalysis"/> it walks the critical route
/// (spawn or entry to the main goal exit), counts the moves that ask something of the player, checks every placed
/// mechanic is actually required, and measures composition (open space, solid pieces, empty void). The result is a
/// 0-100 score with sub-scores and plain "why it reads as basic" reasons, so a generator can reject a room that only
/// passes the reachability check and keep the best of several variants.
/// </summary>
public sealed class RoomScore
{
    public sealed record Hop(int X, int Y, int FromX, int FromY, string Move, string Kind, bool Meaningful, bool NearHazard);

    public string? GoalExit;
    public readonly List<string> ExitsSeen = new();
    public readonly List<Hop> Route = new();
    public readonly Dictionary<string, string> Mechanics = new(); // mechanic -> required / optional / unused
    public readonly List<string> Reasons = new();
    public readonly Dictionary<string, double> Sub = new();
    public double Score;
    /// <summary>False when the movement model could not reach the room's real exit (refill chains, timing): the score is then unreliable.</summary>
    public bool Verified = true;
    public Tech UsedTech = Tech.Basic;
    /// <summary>The analysis the score was computed from (for previews).</summary>
    public RoomAnalysis? Analysis;
    public Tier Tier;

    public int Meaningful, Kinds, DeadAir, LandingRows, StandRows, SolidPieces, FloatingPieces;
    /// <summary>Solid pieces the critical route actually stands on, takes off from or grabs (terrain that is played, not scenery).</summary>
    public int RoutePieces;
    /// <summary>Static spinners, and those floating in mid-air: no terrain within ~1 tile, no spinner group, nowhere near the route.</summary>
    public int Spinners, StraySpinners;
    public readonly List<(float X, float Y)> StrayAt = new();
    public double Screens, Density, Detour, Open, Void, Danger;

    /// <summary>Sub-score weights (sum 100); see the calibration note in Compute.</summary>
    public static readonly Dictionary<string, double> Weights = new()
    {
        ["open"] = 22, ["pieces"] = 20, ["mechanics"] = 22, ["moves"] = 12, ["pacing"] = 10, ["variety"] = 8, ["heights"] = 6
    };
    public const double BasicBelow = 45, RichFrom = 63;
    public static string Verdict(double score) => score < BasicBelow ? "basic" : score < RichFrom ? "ok" : "rich";

    /// <param name="goal">Side of the goal exit ("left", "right", "top", "bottom"); by default side and top exits win over
    /// bottom ones, because an opening in the floor is usually a death pit.</param>
    /// <param name="goalLabels">Exit labels ("right 3-6") that lead on, from map context (openings into later rooms).</param>
    /// <param name="entryLabels">Exit labels the player comes in through, from map context.</param>
    public static RoomScore Compute(Room room, Tier tier = Tier.Intermediate, IEnumerable<(int X, int Y)>? starts = null, string? goal = null,
        ISet<string>? goalLabels = null, ISet<string>? entryLabels = null)
    {
        var startList = starts?.ToList();
        var s = new RoomScore { Tier = tier };
        var full = RoomAnalysis.Analyze(room, Tech.Basic, startList);
        var startCells = startList ?? (full.Spawn is { } sp ? new List<(int, int)> { sp } : new List<(int, int)>());
        int Dist(RoomExit e) => startCells.Count == 0 ? int.MaxValue
            : e.Cells(full.Cols, full.Rows).Min(c => startCells.Min(st => Math.Max(Math.Abs(c.X - st.Item1), Math.Abs(c.Y - st.Item2))));
        // without map context the entry is the opening nearest the start (and anything within 4 tiles of it)
        int nearest = full.Exits.Count > 0 ? full.Exits.Min(Dist) : int.MaxValue;
        bool IsEntry(RoomExit e) => entryLabels != null ? entryLabels.Contains(e.Label) : Dist(e) <= Math.Max(4, nearest);
        string? side = string.IsNullOrWhiteSpace(goal) ? null : goal.Trim().ToLowerInvariant();
        List<RoomExit> Candidates(RoomAnalysis an)
        {
            if (goalLabels is { Count: > 0 }) return an.Exits.Where(e => goalLabels.Contains(e.Label)).ToList();
            if (side != null) return an.Exits.Where(e => e.Side == side).ToList();
            var away = an.Exits.Where(e => !IsEntry(e)).ToList();
            var up = away.Where(e => e.Side != "bottom").ToList();
            return up.Count > 0 ? up : away; // a room whose only other openings are in the floor is a drop-down room
        }
        bool Complete(RoomAnalysis an) => Candidates(an).Any(e => e.Reached);
        if (!Complete(full))
        {
            var adv = RoomAnalysis.Analyze(room, Tech.Advanced, startList);
            if (Complete(adv)) { full = adv; s.UsedTech = Tech.Advanced; }
            else s.Verified = false;
        }

        s.Analysis = full;
        // ---- goal exits ----
        var reached = full.Exits.Where(e => e.Reached).ToList();
        foreach (var e in full.Exits) s.ExitsSeen.Add($"{e.Label}{(IsEntry(e) ? " (entry)" : "")}{(e.Reached ? "" : " (unreached)")}");
        var goals = Candidates(full).Where(e => e.Reached).ToList();
        if (goals.Count == 0)
        {
            goals = reached.Where(e => !IsEntry(e)).ToList();
            if (side != null) s.Reasons.Add($"No reached exit on the {side} side.");
        }
        if (goals.Count == 0) goals = reached;

        // ---- the critical route: the goal exit with the longest route counts as the room's main path ----
        List<(int X, int Y, string Move, int FromX, int FromY)>? best = null;
        foreach (var g in goals)
        {
            var c = g.Cells(full.Cols, full.Rows).First(c => full.ReachedAir(c.X, c.Y));
            var hops = full.HopsTo(c.X, c.Y);
            if (best == null || PathLen(hops) > PathLen(best)) { best = hops; s.GoalExit = g.Label; }
        }

        var hazard = new bool[full.Cols, full.Rows];
        for (int y = 0; y < full.Rows; y++) for (int x = 0; x < full.Cols; x++) hazard[x, y] = full.Grid[x, y] == CellKind.Hazard;
        bool NearHazard(int x0, int y0, int x1, int y1)
        {
            int n = Math.Max(1, Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0)));
            for (int i = 0; i <= n; i++)
            {
                int px = x0 + (x1 - x0) * i / n, py = y0 + (y1 - y0) * i / n;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int hx = px + dx, hy = py + dy;
                        if (hx >= 0 && hy >= 0 && hx < full.Cols && hy < full.Rows && hazard[hx, hy]) return true;
                    }
            }
            return false;
        }

        if (best != null)
            foreach (var h in best)
            {
                string kind = Classify(h.Move, h.X - h.FromX, h.Y - h.FromY, out bool meaningful);
                if (kind == "jump" && meaningful && h.Y - h.FromY > -3 && !CrossesGap(full, h.FromX, h.FromY, h.X, h.Y)) { kind = "walk"; meaningful = false; }
                s.Route.Add(new Hop(h.X, h.Y, h.FromX, h.FromY, h.Move, kind, meaningful, NearHazard(h.FromX, h.FromY, h.X, h.Y)));
            }

        // ---- route metrics ----
        s.Screens = Math.Max(0.5, full.Cols * full.Rows / (40.0 * 23.0));
        s.Meaningful = s.Route.Count(h => h.Meaningful);
        s.Density = s.Meaningful / s.Screens;
        s.Kinds = s.Route.Where(h => h.Meaningful).Select(h => h.Kind).Distinct().Count();
        int run = 0;
        foreach (var h in s.Route)
        {
            if (h.Meaningful) { run = 0; continue; }
            run += Math.Max(Math.Abs(h.X - h.FromX), Math.Abs(h.Y - h.FromY));
            s.DeadAir = Math.Max(s.DeadAir, run);
        }
        s.LandingRows = s.Route.Select(h => h.Y).Distinct().Count();
        if (s.Route.Count > 0)
        {
            var first = s.Route[0]; var last = s.Route[^1];
            double direct = Math.Max(1, Math.Max(Math.Abs(last.X - first.FromX), Math.Abs(last.Y - first.FromY)));
            s.Detour = s.Route.Sum(h => Math.Max(Math.Abs(h.X - h.FromX), Math.Abs(h.Y - h.FromY))) / direct;
        }
        var meaningfulHops = s.Route.Where(h => h.Meaningful).ToList();
        s.Danger = meaningfulHops.Count > 0 ? meaningfulHops.Count(h => h.NearHazard) / (double)meaningfulHops.Count : 0;

        var standRows = new HashSet<int>();
        for (int y = 0; y < full.Rows; y++) for (int x = 0; x < full.Cols; x++) if (full.ReachedGround(x, y)) standRows.Add(y);
        s.StandRows = standRows.Count;

        // ---- mechanics: switch each one off and see whether a goal exit is lost ----
        var goalSet = goals.Select(g => g.Label).ToHashSet();
        var mech = new List<(string Key, bool Used)>();
        foreach (var kind in full.Launchers.Select(l => l.Kind).Distinct())
            mech.Add((kind, full.Launchers.Select((l, i) => (l, i)).Any(t => t.l.Kind == kind && full.LauncherUsed(t.i))));
        if (full.Rides.Count > 0) mech.Add(("ride", Enumerable.Range(0, full.Rides.Count).Any(full.RideUsed)));
        if (full.Gliders.Count > 0) mech.Add(("glider", Enumerable.Range(0, full.Gliders.Count).Any(full.GliderUsed)));
        bool hasDream = false, dreamTouched = false;
        for (int y = 0; y < full.Rows; y++)
            for (int x = 0; x < full.Cols; x++)
                if (full.Grid[x, y] == CellKind.Dream) { hasDream = true; if (full.ReachedAir(x, y)) dreamTouched = true; }
        if (hasDream) mech.Add(("dream", dreamTouched));
        foreach (var (key, touched) in mech)
        {
            if (!touched) { s.Mechanics[key] = "unused"; continue; }
            var off = RoomAnalysis.Analyze(room, s.UsedTech, startList, new HashSet<string> { key });
            bool lost = off.Exits.Any(e => goalSet.Contains(e.Label) && !e.Reached);
            s.Mechanics[key] = lost ? "required" : "optional";
        }
        bool dashNeeded = RoomAnalysis.Analyze(room, Tech.NoDash, startList).Exits.Any(e => goalSet.Contains(e.Label) && !e.Reached);

        // ---- composition ----
        int total = full.Cols * full.Rows, open = 0;
        for (int y = 0; y < full.Rows; y++) for (int x = 0; x < full.Cols; x++) if (full.Grid[x, y] is CellKind.Air or CellKind.Water) open++;
        s.Open = open / (double)total;
        int[,] label;
        (s.SolidPieces, s.FloatingPieces, label) = SolidComponents(full);
        var used = new HashSet<int>();
        void Touch(int x, int y) { if (x >= 0 && y >= 0 && x < full.Cols && y < full.Rows && label[x, y] > 0) used.Add(label[x, y]); }
        foreach (var h in s.Route)
        {
            Touch(h.X, h.Y + 1); Touch(h.FromX, h.FromY + 1);
            if (h.Kind is "climb" or "wall-jump") { Touch(h.X - 1, h.Y); Touch(h.X + 1, h.Y); Touch(h.FromX - 1, h.FromY); Touch(h.FromX + 1, h.FromY); }
        }
        s.RoutePieces = used.Count;
        foreach (var spn in FindSpinners(room, full, s.Route)) { s.Spinners++; if (spn.Stray) { s.StraySpinners++; s.StrayAt.Add((spn.X, spn.Y)); } }
        s.Void = VoidFraction(full);

        // ---- sub-scores (0..1) and the weighted total ----
        // Pieces count only terrain the critical route lands on, takes off from or grabs (2026-11-27 fix: score-driven
        // generation gamed the plain piece count with scenery blocks); held-out AUC 0.80 with it, thresholds re-derived.
        // Calibrated 2026-11-27 on 309 vanilla A-side rooms vs 133 AI/PCG rooms (Topo --gen-sample + hand-made AI maps):
        // logistic fit, held-out AUC 0.82 (the first hand-tuned version was 0.54). Open share, separate solid pieces and
        // required (not optional) mechanics separate them best; variety and heights are kept with small weights by design.
        // Danger and moves-per-screen were dropped: generators spam hazards and short hops, so both rewarded the wrong rooms.
        double Clamp01(double v) => Math.Clamp(v, 0, 1);
        s.Sub["open"] = s.Open is >= 0.45 and <= 0.70 ? 1 : s.Open < 0.45 ? Clamp01(s.Open / 0.45) : Clamp01(1 - (s.Open - 0.70) / 0.20);
        s.Sub["pieces"] = Clamp01((s.RoutePieces - 1) / 2.0); // pieces the route plays off, so scenery can't raise it
        int req = s.Mechanics.Values.Count(v => v == "required"), opt = s.Mechanics.Values.Count(v => v == "optional");
        s.Sub["mechanics"] = req + opt == 0 ? 0.5 : Clamp01((req - opt) / (double)(req + opt) * 0.5 + 0.5);
        s.Sub["moves"] = Clamp01(s.Meaningful / 6.0);
        s.Sub["pacing"] = Clamp01(1 - (s.DeadAir - 6) / 14.0);
        s.Sub["variety"] = Clamp01((s.Kinds - 1) / 2.0);
        s.Sub["heights"] = Clamp01((s.LandingRows - 1) / 4.0);
        s.Score = goals.Count == 0 ? 0 : Math.Round(Weights.Sum(w => w.Value * s.Sub[w.Key]), 1);

        // ---- reasons a room reads as basic ----
        if (reached.Count == 0) s.Reasons.Add("No exit is reachable: fix reachability (analyze_room) before scoring.");
        else if (!s.Verified) s.Reasons.Insert(0, "UNVERIFIED: the movement model could not reach the room's way on (it does not model wind, Core modes or block timing), so this score rates a partial route. Check the room with analyze_room / in game.");
        else if (s.UsedTech == Tech.Advanced) s.Reasons.Add("The model only completes this room with advanced tech (hypers, long climbs): fine for expert+, too hard below.");
        if (s.Open > 0.75) s.Reasons.Add($"Too open ({s.Open:P0} empty; vanilla rooms are ~60%): little terrain to play off. Add platforms, pillars or overhangs.");
        if (s.RoutePieces <= 1) s.Reasons.Add($"The route plays off {(s.RoutePieces == 0 ? "no terrain piece" : "a single terrain piece")} (vanilla routes use 2-3): put the platforms and walls it needs on the route, not beside it.");
        foreach (var (k, v) in s.Mechanics)
            if (v == "optional") s.Reasons.Add($"The {k} is optional: the goal exit is reachable without it. Make the route need it, or remove it.");
            else if (v == "unused") s.Reasons.Add($"The {k} is never reached from the start.");
        if (s.Meaningful < 3) s.Reasons.Add($"Few real moves: {s.Meaningful} on the critical route. Most of it is walking or small hops.");
        if (s.DeadAir > 12) s.Reasons.Add($"Dead air: {s.DeadAir} tiles of the route with nothing to do. Cut it or put a beat in it.");
        if (s.Kinds <= 1) s.Reasons.Add("One kind of move only (" + (s.Route.FirstOrDefault(h => h.Meaningful)?.Kind ?? "walking") + "): mix in a climb, wall-jump, dash or mechanic.");
        if (s.LandingRows <= 2) s.Reasons.Add("Flat route: the player lands on only " + s.LandingRows + " height(s). Use height changes.");
        if (s.StraySpinners > 0) s.Reasons.Add($"{s.StraySpinners} spinner{(s.StraySpinners > 1 ? "s float" : " floats")} in mid-air, away from terrain, other spinners and the route: attach {(s.StraySpinners > 1 ? "them" : "it")} to terrain or put {(s.StraySpinners > 1 ? "them" : "it")} where the route has to dodge.");
        if (s.Void > 0.35) s.Reasons.Add($"{s.Void:P0} of the open space is empty void (more than 4 tiles from anything). Fill it or shrink the room.");
        if (tier >= Tier.Advanced && s.Danger == 0) s.Reasons.Add($"No hazard near any move on the route: light for {tier}.");
        return s;
    }

    /// <summary>Does a hop pass over a column with no reached floor between its two heights? If not, the player could have walked it.</summary>
    private static bool CrossesGap(RoomAnalysis a, int x0, int y0, int x1, int y1)
    {
        int lo = Math.Min(y0, y1), hi = Math.Max(y0, y1), dir = Math.Sign(x1 - x0);
        if (dir == 0) return false;
        for (int x = x0 + dir; x != x1; x += dir)
        {
            bool floor = false;
            for (int y = lo; y <= hi && !floor; y++) if (a.ReachedGround(x, y)) floor = true;
            if (!floor) return true;
        }
        return false;
    }

    private static int PathLen(List<(int X, int Y, string Move, int FromX, int FromY)> hops) =>
        hops.Sum(h => Math.Max(Math.Abs(h.X - h.FromX), Math.Abs(h.Y - h.FromY)));

    /// <summary>Kind of a route hop from the analyzer's move label, and whether it asks anything of the player.</summary>
    private static string Classify(string move, int dx, int dy, out bool meaningful)
    {
        string m = move.ToLowerInvariant();
        foreach (string l in new[] { "red booster", "booster", "spring", "bumper", "feather", "cloud", "refill", "dream", "glide" })
            if (m.StartsWith(l)) { meaningful = true; return l; }
        if (m.StartsWith("ride") || m.StartsWith("fling")) { meaningful = true; return "ride"; }
        if (m.StartsWith("wall-jump")) { meaningful = true; return "wall-jump"; }
        if (m.Contains("(dash)")) { meaningful = true; return "dash"; }
        if (m.StartsWith("climb") || m.Contains("grab wall"))
        {
            meaningful = Math.Abs(dy) >= 3;
            return "climb";
        }
        if (m.StartsWith("swim")) { meaningful = false; return "swim"; }
        if (m.StartsWith("jump"))
        {
            meaningful = Math.Abs(dx) >= 4 || dy <= -2;
            return "jump";
        }
        meaningful = false;
        return m.StartsWith("drop") ? "drop" : "walk";
    }

    /// <summary>Static spinners (room-local px centre) and whether each is stray: no solid within 10px of its centre, fewer than
    /// two other spinners within 20px, and more than 20px from every move of the critical route.</summary>
    public static List<(float X, float Y, bool Stray)> FindSpinners(Room room, RoomAnalysis a, IReadOnlyList<Hop> route)
    {
        var pts = new List<(float X, float Y)>();
        foreach (var e in room.EntitiesEl.Children)
        {
            string n = e.Name; int sl = n.LastIndexOf('/'); n = (sl >= 0 ? n[(sl + 1)..] : n).ToLowerInvariant();
            if ((n.EndsWith("spinner") || n.Contains("dustspinner") || n.Contains("staticspinner")) && !n.Contains("track") && !n.Contains("rotate") && !n.Contains("big"))
                pts.Add((e.Num("x"), e.Num("y")));
        }
        bool SolidNear(float px, float py)
        {
            int x0 = (int)Math.Floor((px - 10) / 8), x1 = (int)Math.Floor((px + 10) / 8), y0 = (int)Math.Floor((py - 10) / 8), y1 = (int)Math.Floor((py + 10) / 8);
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    if (x < 0 || y < 0 || x >= a.Cols || y >= a.Rows) return true; // the room edge counts as terrain
                    if (a.Grid[x, y] is not (CellKind.Solid or CellKind.Dream or CellKind.Breakable or CellKind.Phase or CellKind.Platform)) continue;
                    float dx = Math.Max(Math.Max(x * 8 - px, 0), px - (x * 8 + 8)), dy = Math.Max(Math.Max(y * 8 - py, 0), py - (y * 8 + 8));
                    if (dx * dx + dy * dy <= 100) return true;
                }
            return false;
        }
        static float SegDist(float px, float py, float ax, float ay, float bx, float by)
        {
            float vx = bx - ax, vy = by - ay, len = vx * vx + vy * vy;
            float t = len == 0 ? 0 : Math.Clamp(((px - ax) * vx + (py - ay) * vy) / len, 0, 1);
            float qx = ax + t * vx - px, qy = ay + t * vy - py;
            return MathF.Sqrt(qx * qx + qy * qy);
        }
        var res = new List<(float, float, bool)>();
        foreach (var (px, py) in pts)
        {
            bool attached = SolidNear(px, py);
            int group = pts.Count(q => (q.X != px || q.Y != py) && (q.X - px) * (q.X - px) + (q.Y - py) * (q.Y - py) <= 400);
            bool nearRoute = route.Any(h => SegDist(px, py, h.FromX * 8 + 4, h.FromY * 8 + 4, h.X * 8 + 4, h.Y * 8 + 4) <= 20);
            res.Add((px, py, !attached && group < 2 && !nearRoute));
        }
        return res;
    }

    /// <summary>4-connected solid pieces of 3+ cells, and how many of them don't touch the room border.</summary>
    private static (int All, int Floating, int[,] Label) SolidComponents(RoomAnalysis a)
    {
        var seen = new bool[a.Cols, a.Rows];
        var label = new int[a.Cols, a.Rows];
        var members = new List<(int, int)>();
        int all = 0, floating = 0;
        var q = new Queue<(int, int)>();
        for (int y = 0; y < a.Rows; y++)
            for (int x = 0; x < a.Cols; x++)
            {
                if (seen[x, y] || a.Grid[x, y] != CellKind.Solid) continue;
                int size = 0; bool border = false;
                members.Clear();
                seen[x, y] = true; q.Enqueue((x, y));
                while (q.Count > 0)
                {
                    var (cx, cy) = q.Dequeue(); size++; members.Add((cx, cy));
                    if (cx == 0 || cy == 0 || cx == a.Cols - 1 || cy == a.Rows - 1) border = true;
                    foreach (var (nx, ny) in new[] { (cx + 1, cy), (cx - 1, cy), (cx, cy + 1), (cx, cy - 1) })
                        if (nx >= 0 && ny >= 0 && nx < a.Cols && ny < a.Rows && !seen[nx, ny] && a.Grid[nx, ny] == CellKind.Solid)
                        { seen[nx, ny] = true; q.Enqueue((nx, ny)); }
                }
                if (size < 3) continue;
                all++;
                if (!border) floating++;
                foreach (var (mx, my) in members) label[mx, my] = all;
            }
        return (all, floating, label);
    }

    /// <summary>Share of open cells more than 4 tiles (Chebyshev) from any solid, platform, hazard or dream cell.</summary>
    private static double VoidFraction(RoomAnalysis a)
    {
        var dist = new int[a.Cols, a.Rows];
        var q = new Queue<(int, int)>();
        int open = 0;
        for (int y = 0; y < a.Rows; y++)
            for (int x = 0; x < a.Cols; x++)
            {
                bool isOpen = a.Grid[x, y] is CellKind.Air or CellKind.Water;
                if (isOpen) { open++; dist[x, y] = int.MaxValue; }
                else { dist[x, y] = 0; q.Enqueue((x, y)); }
            }
        if (open == 0) return 0;
        while (q.Count > 0)
        {
            var (x, y) = q.Dequeue();
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= a.Cols || ny >= a.Rows || dist[nx, ny] <= dist[x, y] + 1) continue;
                    dist[nx, ny] = dist[x, y] + 1; q.Enqueue((nx, ny));
                }
        }
        int far = 0;
        for (int y = 0; y < a.Rows; y++) for (int x = 0; x < a.Cols; x++) if (dist[x, y] > 4 && dist[x, y] != int.MaxValue) far++;
        return far / (double)open;
    }

    /// <summary>Tile rows ('#' solid, '.' air, '^' hazard, '-' platform, '~' water, 'd' dream) and reach rows ('g' stood on, 'a' airborne).</summary>
    public JsonObject GridJson()
    {
        var a = Analysis!;
        var tiles = new JsonArray(); var reach = new JsonArray();
        for (int y = 0; y < a.Rows; y++)
        {
            var t = new System.Text.StringBuilder(a.Cols); var r = new System.Text.StringBuilder(a.Cols);
            for (int x = 0; x < a.Cols; x++)
            {
                t.Append(a.Grid[x, y] switch { CellKind.Solid => '#', CellKind.Hazard => '^', CellKind.Platform => '-', CellKind.Water => '~', CellKind.Dream => 'd', CellKind.Breakable => 'b', CellKind.Phase => 'c', _ => '.' });
                r.Append(a.ReachedGround(x, y) ? 'g' : a.ReachedAir(x, y) ? 'a' : ' ');
            }
            tiles.Add(t.ToString()); reach.Add(r.ToString());
        }
        return new JsonObject
        {
            ["cols"] = a.Cols, ["rows"] = a.Rows, ["tiles"] = tiles, ["reach"] = reach,
            ["spawn"] = a.Spawn is { } sp ? new JsonArray(sp.X, sp.Y) : null,
            ["launchers"] = new JsonArray(a.Launchers.Select(l => (JsonNode)new JsonObject { ["x"] = l.X, ["y"] = l.Y, ["kind"] = l.Kind }).ToArray()),
            ["hops"] = new JsonArray(Route.Select(h => (JsonNode)new JsonObject { ["fx"] = h.FromX, ["fy"] = h.FromY, ["x"] = h.X, ["y"] = h.Y, ["kind"] = h.Kind, ["m"] = h.Meaningful, ["hz"] = h.NearHazard }).ToArray()),
        };
    }

    public JsonObject ToJson(bool includeRoute = false)
    {
        string verdict = Verdict(Score);
        var o = new JsonObject
        {
            ["score"] = Score,
            ["verdict"] = Verified ? verdict : "unverified",
            ["verified"] = Verified,
            ["tech"] = UsedTech.ToString().ToLowerInvariant(),
            ["tier"] = Tier.ToString().ToLowerInvariant(),
            ["goal_exit"] = GoalExit,
            ["exits"] = new JsonArray(ExitsSeen.Select(x => (JsonNode)x).ToArray()),
            ["sub_scores"] = new JsonObject(Sub.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)Math.Round(kv.Value, 2)))),
            ["metrics"] = new JsonObject
            {
                ["route_hops"] = Route.Count, ["meaningful_moves"] = Meaningful, ["moves_per_screen"] = Math.Round(Density, 2),
                ["move_kinds"] = new JsonArray(Route.Where(h => h.Meaningful).Select(h => h.Kind).Distinct().Select(k => (JsonNode)k).ToArray()),
                ["dead_air_tiles"] = DeadAir, ["landing_heights"] = LandingRows, ["standing_heights"] = StandRows,
                ["detour"] = Math.Round(Detour, 2), ["danger"] = Math.Round(Danger, 2),
                ["open"] = Math.Round(Open, 2), ["solid_pieces"] = SolidPieces, ["route_pieces"] = RoutePieces, ["spinners"] = Spinners, ["stray_spinners"] = StraySpinners, ["floating_pieces"] = FloatingPieces, ["void"] = Math.Round(Void, 2),
                ["screens"] = Math.Round(Screens, 2)
            },
            ["mechanics"] = new JsonObject(Mechanics.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
            ["reasons"] = new JsonArray(Reasons.Select(r => (JsonNode)r).ToArray()),
        };
        if (includeRoute)
            o["route"] = new JsonArray(Route.Select(h => (JsonNode)$"{h.Kind}{(h.Meaningful ? "*" : "")}{(h.NearHazard ? "!" : "")} ({h.FromX},{h.FromY})->({h.X},{h.Y}) {h.Move}").ToArray());
        return o;
    }

    /// <summary>
    /// Scores every room of a map with map context: openings into earlier rooms (in the map's room order) are entries,
    /// openings into later rooms are the way on, and the player starts at the spawn the game would use for that entry.
    /// </summary>
    public static List<(Room Room, RoomScore Score)> ScoreMap(MapBin map, Tier tier, string filter = "")
    {
        var g = MapGraph.Analyze(map, detailed: false);
        var order = g.Rooms.Select((r, i) => (r, i)).ToDictionary(t => t.r, t => t.i);
        var res = new List<(Room, RoomScore)>();
        foreach (var room in g.Rooms)
        {
            if (filter.Length > 0 && !room.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            var ops = g.Openings.Where(o => o.Room == room && o.Status == "connected" && o.Neighbor != null).ToList();
            var entries = ops.Where(o => order[o.Neighbor!] < order[room]).ToList();
            var goals = ops.Where(o => order[o.Neighbor!] > order[room]).ToList();
            var starts = AnalyzerBench.EntryStarts(room, entries, g.Built[room]);
            var sc = Compute(room, tier, starts.Count > 0 ? starts : null, null,
                goals.Count > 0 ? goals.Select(o => o.Exit.Label).ToHashSet() : null,
                entries.Count > 0 ? entries.Select(o => o.Exit.Label).ToHashSet() : null);
            res.Add((room, sc));
        }
        return res;
    }

    public static Tier ParseTier(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "intermediate" or "i" => Tier.Intermediate,
        "beginner" or "b" => Tier.Beginner,
        "advanced" or "a" => Tier.Advanced,
        "expert" or "e" => Tier.Expert,
        "grandmaster" or "gm" or "g" => Tier.Grandmaster,
        _ => throw new ToolException("tier must be beginner, intermediate, advanced, expert or grandmaster.")
    };
}
