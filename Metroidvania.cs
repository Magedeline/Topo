using MPewsey.Common.Collections;
using MPewsey.Common.Mathematics;
using MPewsey.Common.Random;
using MPewsey.ManiaMap.Graphs;
using MM = MPewsey.ManiaMap;
using CELMapViewer.Agent;

namespace CELMapViewer;

/// <summary>
/// Metroidvania worlds: first a plan (areas, locks and the abilities and keys that open them, bosses, treasure, shortcuts,
/// challenge paths), then a layout that gives every planned door a shared wall, then the progression tags that describe it.
///
/// The plan follows the ingredients ProMeLaGen (loganames.itch.io/promelagen) shows on its maps; it is Topo's own
/// implementation, as that tool has no published source. The layout comes from ManiaMap (BSD-3-Clause, Matt Pewsey).
/// A plan can always be finished: what opens a lock is placed in a part of the world that is reached before the lock.
/// </summary>
public static class Metroidvania
{
    public enum Role { Start, Gate, Path, Hub, Ability, Boss, Treasure, Loot, Goal }

    /// <summary>What a door between two rooms is for; everything but <see cref="Open"/> is a lock or a one-way.</summary>
    public enum LinkKind { Open, Area, Navigation, Boss, Challenge, Shortcut, Goal }

    public const int MinRooms = 8, MaxRooms = 100, MinPerArea = 5;
    public const string BossToken = "boss seal";
    public static readonly string[] DefaultAbilities = { "double dash", "dream dash", "grapple", "glide", "super jump", "phase" };

    public sealed class Options
    {
        public int Rooms = 40;
        /// <summary>0 = from the room count.</summary>
        public int Areas;
        /// <summary>One per area, in the order they are found; missing ones are named "ability N".</summary>
        public IReadOnlyList<string> Abilities = DefaultAbilities;
        public bool Shortcuts = true, Challenges = true;
        public IReadOnlyList<WorldLayout.Chip> Chips = WorldLayout.AllChips.ToList();
        public int Seed;
    }

    public sealed class PlanRoom
    {
        public required int Area;
        public required Role Role;
        /// <summary>What the player gets here (a progression token), or null.</summary>
        public string? Item;
        public string? Note;
        /// <summary>Part of a loop, which closes far more easily with short rooms.</summary>
        public bool InLoop;
        /// <summary>Holds a strawberry.</summary>
        public bool Berry;
    }

    /// <summary>A door. <see cref="OneWay"/>: only from A to B.</summary>
    public sealed record PlanLink(int A, int B, LinkKind Kind, string? Needs = null, bool OneWay = false, string? Note = null);

    public sealed class Plan
    {
        public readonly List<PlanRoom> Rooms = new();
        public readonly List<PlanLink> Links = new();
        public int Areas;
        /// <summary>Shortcuts and challenge exits left out because no layout with them was found.</summary>
        public int DroppedLoops;
        public int Goal => Rooms.FindIndex(r => r.Role == Role.Goal);
        public int Degree(int room) => Links.Count(l => l.A == room || l.B == room);
        public IEnumerable<string> Items => Rooms.Select(r => r.Item).OfType<string>().Distinct();
    }

    // ---- plan ----

    /// <summary>Ability names safe to use as progression tokens (no commas, | or >=), without repeats.</summary>
    public static List<string> ParseAbilities(string? text) =>
        (text ?? "").Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(CleanToken).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string CleanToken(string s) => new string(s.Where(c => c is not ('|' or ',' or '>' or '=')).ToArray()).Trim();

    public static int AreaCount(int rooms, int areas) =>
        Math.Clamp(areas <= 0 ? rooms / 12 : areas, 1, Math.Min(6, (rooms - 1) / MinPerArea));

    public static Plan MakePlan(Options o)
    {
        if (o.Rooms is < MinRooms or > MaxRooms) throw new ArgumentException($"A metroidvania needs {MinRooms} to {MaxRooms} rooms.");
        var rng = new WorldLayout.Rng(o.Seed);
        var plan = new Plan { Areas = AreaCount(o.Rooms, o.Areas) };
        int n = plan.Areas;

        var abilities = new List<string>();
        foreach (var a in o.Abilities.Select(CleanToken))
            if (a.Length > 0 && !IsReserved(a) && !abilities.Contains(a, StringComparer.OrdinalIgnoreCase)) abilities.Add(a);
        for (int i = abilities.Count + 1; abilities.Count < n; i++)
            if (!abilities.Contains($"ability {i}", StringComparer.OrdinalIgnoreCase)) abilities.Add($"ability {i}");

        int Room(int area, Role role, string? item = null, string? note = null, bool berry = false)
        {
            plan.Rooms.Add(new PlanRoom { Area = area, Role = role, Item = item, Note = note, Berry = berry });
            return plan.Rooms.Count - 1;
        }
        void Link(int a, int b, LinkKind kind = LinkKind.Open, string? needs = null, bool oneWay = false, string? note = null) =>
            plan.Links.Add(new PlanLink(a, b, kind, needs, oneWay, note));
        // a room of the list to branch from, preferring ones with few doors
        int Pick(IReadOnlyList<int> from)
        {
            int a = from[rng.Next(from.Count)], b = from[rng.Next(from.Count)];
            return plan.Degree(b) < plan.Degree(a) ? b : a;
        }

        var branchable = new List<int>[n]; // rooms of each area reached without using that area's own ability
        string? keyForNext = null;
        int lastBoss = -1;
        for (int i = 0; i < n; i++)
        {
            int total = o.Rooms - 1, budget = total / n + (i < total % n ? 1 : 0);
            string ability = abilities[i];
            int extra = budget - (i == 0 ? 4 : 5); // entry, ability, boss and treasure rooms, and the gate room between areas
            int challenge = o.Challenges && extra >= 5 ? (extra >= 10 ? 3 : 2) : 0;
            extra -= challenge;
            int main = (int)Math.Ceiling(extra * 0.4), approach = (int)Math.Round(extra * 0.3);
            approach = Math.Min(approach, extra - main);
            int side = extra - main - approach;

            // The way in: locked with the last area's ability, or with the key its boss guarded. The gate room is needed for
            // more than looks: ManiaMap loses a door that joins two loops directly.
            int entry = Room(i, i == 0 ? Role.Start : Role.Path);
            if (i > 0)
            {
                int fromArea = i == 1 || rng.Next(10) < 7 ? i - 1 : rng.Next(i - 1);
                string needs = keyForNext ?? abilities[i - 1];
                int gate = Room(i, Role.Gate);
                Link(Pick(branchable[fromArea]), gate, LinkKind.Area, needs, note: $"way into area {i + 1}");
                Link(gate, entry);
            }

            // main path to the area's ability
            var path = new List<int> { entry };
            int prev = entry, navigation = i > 0 && main > 1 ? rng.Next(main) : -1;
            for (int k = 0; k < main; k++)
            {
                int r = Room(i, Role.Path);
                if (k == navigation) Link(prev, r, LinkKind.Navigation, abilities[i - 1], note: $"area {i + 1} is built around {abilities[i - 1]}");
                else Link(prev, r);
                path.Add(prev = r);
            }
            branchable[i] = path;
            int abilityRoom = Room(i, Role.Ability, ability, $"major treasure of area {i + 1}");
            Link(prev, abilityRoom);
            if (o.Shortcuts && main >= 2)
            {
                foreach (int r in path.Append(abilityRoom)) plan.Rooms[r].InLoop = true;
                Link(abilityRoom, entry, LinkKind.Shortcut, oneWay: true, note: $"shortcut back to the start of area {i + 1}");
            }

            // the boss, behind the ability just found, and what it guards
            prev = Pick(path);
            for (int k = 0; k < approach; k++)
            {
                int r = Room(i, Role.Path);
                if (k == 0) Link(prev, r, LinkKind.Boss, ability, note: $"way to the boss of area {i + 1}");
                else Link(prev, r);
                prev = r;
            }
            int boss = Room(i, Role.Boss, BossToken, $"boss of area {i + 1}");
            if (approach == 0) Link(prev, boss, LinkKind.Boss, ability, note: $"way to the boss of area {i + 1}");
            else Link(prev, boss);
            lastBoss = boss;
            keyForNext = i + 1 < n && rng.Next(2) == 0 ? $"area {i + 2} key" : null;
            int treasure = Room(i, Role.Treasure, keyForNext, $"treasure behind the boss of area {i + 1}", berry: keyForNext == null);
            Link(boss, treasure);

            // An optional loop with loot that needs this or a later ability and drops back, one way, into the room it left.
            // Loops may share a room but never a door: ManiaMap can't order the rooms of a graph whose loops overlap.
            if (challenge > 0)
            {
                string needs = abilities[i + rng.Next(n - i)];
                int from = Pick(path);
                prev = from;
                for (int k = 0; k < challenge; k++)
                {
                    int r = Room(i, k == challenge - 1 ? Role.Loot : Role.Path, berry: k == challenge - 1);
                    plan.Rooms[r].InLoop = true;
                    if (k == 0) Link(prev, r, LinkKind.Challenge, needs, note: "challenge path");
                    else Link(prev, r);
                    prev = r;
                }
                Link(prev, from, LinkKind.Challenge, oneWay: true, note: "way out of the challenge path");
            }

            // dead ends worth a look
            int tail = -1;
            for (int k = 0; k < side; k++)
            {
                int r = Room(i, Role.Path);
                Link(tail >= 0 && rng.Next(2) == 0 ? tail : Pick(path), r);
                tail = r;
            }
        }
        int goal = Room(n - 1, Role.Goal, note: "end of the map");
        Link(lastBoss, goal, LinkKind.Goal, n == 1 ? BossToken : $"{BossToken}>={n}", note: n == 1 ? "opens when the boss is beaten" : $"opens when all {n} bosses are beaten");

        for (int r = 0; r < plan.Rooms.Count; r++)
        {
            var room = plan.Rooms[r];
            if (room.Role != Role.Path) continue;
            int degree = plan.Degree(r);
            if (degree >= 4) room.Role = Role.Hub;
            else if (degree == 1) { room.Role = Role.Loot; room.Berry = true; }
        }
        return plan;
    }

    private static bool IsReserved(string token) => token.Equals(BossToken, StringComparison.OrdinalIgnoreCase) || token.Equals("never", StringComparison.OrdinalIgnoreCase);

    // ---- layout ----

    /// <summary>Plans and lays out a world. The same options give the same world on every run.</summary>
    public static WorldLayout.World Generate(Options o, CancellationToken cancel = default)
    {
        if (o.Chips.Count == 0) throw new ArgumentException("Pick at least one chip.");
        var plan = MakePlan(o);
        var rng = new WorldLayout.Rng(o.Seed ^ 0x5bd1e995);
        var templates = new Templates(o.Chips, plan, rng);

        // Loops are what makes a graph hard to fold into a plane: when no layout is found, leave out the last loop and go on.
        while (true)
        {
            MM.Layout? best = null;
            double bestScore = double.MaxValue;
            for (int attempt = 0, found = 0; attempt < 20 && found < (plan.Rooms.Count <= 50 ? 3 : 1); attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                if (TryLayout(plan, templates, rng.Next(int.MaxValue), cancel) is not { } layout) continue;
                found++;
                double score = Shape(layout);
                if (score < bestScore) (best, bestScore) = (layout, score);
            }
            if (best != null) return ToWorld(best, plan, o.Seed);
            int loop = plan.Links.FindLastIndex(l => l.OneWay);
            if (loop < 0) throw new InvalidOperationException("No layout found with these rooms and chips. Try another seed, or allow more chips.");
            plan.Links.RemoveAt(loop);
            plan.DroppedLoops++;
        }
    }

    /// <summary>Low is good: wider than tall (Celeste plays sideways), and no sprawl.</summary>
    private static double Shape(MM.Layout layout)
    {
        var b = Bounds(layout);
        double cells = layout.Rooms.Values.Sum(r => (double)(r.Template.Cells.Rows * r.Template.Cells.Columns));
        double aspect = b.Width * (double)WorldLayout.ScreenW / (b.Height * WorldLayout.ScreenH);
        return Math.Abs(Math.Log(aspect / 2.2)) + 0.25 * b.Width * b.Height / cells;
    }

    private static Rectangle CellsOf(MM.Room r) => new(r.Position.Y, r.Position.X, r.Template.Cells.Columns, r.Template.Cells.Rows);
    private static Rectangle Bounds(MM.Layout l) => l.Rooms.Values.Select(CellsOf).Aggregate(Rectangle.Union);

    private static MM.Layout? TryLayout(Plan plan, Templates templates, int seed, CancellationToken cancel)
    {
        var graph = new LayoutGraph(1, "topo");
        for (int i = 0; i < plan.Rooms.Count; i++) graph.AddNode(i).SetTemplateGroup(templates.GroupOf[i]);
        foreach (var l in plan.Links) graph.AddEdge(l.A, l.B);

        // a bound on the search that does not depend on the clock, so a seed gives the same world on a slow PC
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        int steps = 0, limit = 4 * plan.Rooms.Count;
        var random = new RandomSeed(Math.Max(1, seed));
        var layout = new MM.Generators.LayoutGenerator(maxRebases: 30, rebaseDecayRate: 0.25f, maxBranchLength: 6)
            .Generate(1, graph, templates.Groups, random, _ => { if (++steps > limit) stop.Cancel(); }, stop.Token);
        cancel.ThrowIfCancellationRequested();
        if (layout == null) return null;

        // extra strawberries along the way, spread out and away from doors
        int berries = Math.Min(plan.Rooms.Count / 10, plan.Rooms.Count(r => r.Role is Role.Path or Role.Hub));
        if (berries > 0)
        {
            var groups = new MM.CollectableGroups();
            groups.Add(Templates.BerrySpot, Enumerable.Range(1, berries));
            new MM.Generators.CollectableGenerator().Generate(layout, groups, random);
        }
        return layout;
    }

    private static WorldLayout.World ToWorld(MM.Layout layout, Plan plan, int seed)
    {
        var world = new WorldLayout.World { Seed = seed, Plan = plan, Links = new HashSet<(int, int)>() };
        var rng = new WorldLayout.Rng(seed);
        var colours = Enumerable.Range(1, WorldLayout.RegionColors.Length - 1).ToArray();
        rng.Shuffle(colours);
        var numbers = new Dictionary<string, int>();
        for (int i = 0; i < plan.Rooms.Count; i++)
        {
            var planned = plan.Rooms[i];
            var room = layout.Rooms[new MM.Uid(i)];
            if (room.Collectables.Count > 0) planned.Berry = true;
            string kind = planned.Role is Role.Path ? "" : planned.Role.ToString().ToLowerInvariant();
            string key = $"a{planned.Area + 1}-{kind}";
            int number = numbers[key] = numbers.GetValueOrDefault(key) + 1;
            string label = kind == "" ? $"a{planned.Area + 1}-{number:00}" : number == 1 ? key : key + number;
            world.Rooms.Add(new WorldLayout.GenRoom(CellsOf(room), colours[planned.Area], label));
        }
        foreach (var l in plan.Links) world.Links.Add((Math.Min(l.A, l.B), Math.Max(l.A, l.B)));
        return world;
    }

    /// <summary>The chips as ManiaMap room templates: a door on every outer cell edge, grouped by what a room is for.</summary>
    private sealed class Templates
    {
        public const string BerrySpot = "berry";
        public readonly MM.TemplateGroups Groups = new();
        public readonly string[] GroupOf;

        public Templates(IReadOnlyList<WorldLayout.Chip> allowed, Plan plan, WorldLayout.Rng rng)
        {
            var chips = allowed.Distinct().OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
            GroupOf = plan.Rooms.Select(r => r.Role switch
            {
                Role.Hub => "hub",
                Role.Boss or Role.Goal => "arena",
                Role.Path when r.InLoop => "loop",
                Role.Path => rng.Next(20) switch { < 10 => "corridor", < 14 => "shaft", _ => "screen" },
                _ => "small",
            }).ToArray();
            int id = 1;
            foreach (var name in GroupOf.Distinct())
            {
                Func<WorldLayout.Chip, bool> fits = name switch
                {
                    "hub" => c => c.W * c.H >= 4 && c.W >= 2,
                    "arena" => c => c.W is >= 2 and <= 4 && c.H <= 2,
                    "corridor" => c => c.H == 1 && c.W >= 2,
                    "shaft" => c => c.W == 1 && c.H >= 2,
                    "loop" => c => c.W * c.H <= 3,
                    "screen" => c => c.W <= 3 && c.H <= 3 && !(c.W == 1 ^ c.H == 1),
                    _ => c => c.W * c.H <= 2,
                };
                var group = chips.Where(fits).ToList();
                foreach (var c in group.Count > 0 ? group : chips)
                {
                    var template = new MM.RoomTemplate(id++, $"{name} {c.Id}", Cells(c));
                    if (name is "hub" or "corridor" or "shaft" or "screen" or "loop") template.AddCollectableSpot(1, new Vector2DInt(c.H / 2, c.W / 2), BerrySpot);
                    Groups.Add(name, template);
                }
            }
        }

        private static Array2D<MM.Cell> Cells(WorldLayout.Chip c)
        {
            var cells = new Array2D<MM.Cell>(c.H, c.W);
            for (int y = 0; y < c.H; y++)
                for (int x = 0; x < c.W; x++)
                {
                    string sides = (y == 0 ? "N" : "") + (y == c.H - 1 ? "S" : "") + (x == 0 ? "W" : "") + (x == c.W - 1 ? "E" : "");
                    var cell = MM.Cell.New;
                    cells[y, x] = sides.Length > 0 ? cell.SetDoors(sides, MM.Door.TwoWay) : cell;
                }
            return cells;
        }
    }

    // ---- into the map ----

    /// <summary>
    /// Progression tags for a world whose rooms were added as <paramref name="levels"/>: an item per ability, key and boss, a
    /// gate per lock and one-way door, and the goal. They are added to <paramref name="existing"/>, whose item names stay
    /// separate (a second world's "grapple" becomes "grapple (prefix)").
    /// </summary>
    public static ProgressionSpec Tags(WorldLayout.World world, IReadOnlyList<BinElement> levels, string prefix, ProgressionSpec? existing = null)
    {
        var plan = world.Plan ?? throw new ArgumentException("This world has no metroidvania plan.");
        var spec = ProgressionSpec.FromJson(existing?.ToJson());
        var taken = spec.Items.Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan.Items)
        {
            string name = item;
            for (int i = 1; !taken.Add(name); i++) name = $"{item} ({CleanToken(prefix)}{(i > 1 ? " " + i : "")})";
            names[item] = name;
        }
        string Token(string needs)
        {
            int at = needs.IndexOf(">=", StringComparison.Ordinal);
            return at < 0 ? names[needs] : names[needs[..at]] + needs[at..];
        }
        string NameOf(int i) => levels[i].Str("name") is var s && s.StartsWith("lvl_") ? s[4..] : levels[i].Str("name");

        for (int i = 0; i < plan.Rooms.Count; i++)
            if (plan.Rooms[i].Item is { } item) spec.Items.Add(new ProgressionSpec.Item(names[item], NameOf(i), plan.Rooms[i].Note));
        foreach (var l in plan.Links.Where(l => l.Needs != null || l.OneWay))
        {
            // the gate sits on the far room's side of the door
            var (side, at) = DoorOf(world, l.B, l.A);
            if (l.Needs != null) spec.Gates.Add(new ProgressionSpec.Gate(NameOf(l.B), side, at, new List<string> { Token(l.Needs) }, "both", l.Note));
            if (l.OneWay) spec.Gates.Add(new ProgressionSpec.Gate(NameOf(l.B), side, at, new List<string> { "never" }, "out", l.Note));
        }
        spec.Goals.Add(NameOf(plan.Goal));
        return spec;
    }

    /// <summary>
    /// Writes the world's tags to the map's progression file. <paramref name="replace"/>: the map's rooms were replaced, so its
    /// old tags go too (a copy stays in <c>.progression.json.bak</c>).
    /// </summary>
    public static ProgressionSpec SaveTags(string? mapPath, WorldLayout.World world, IReadOnlyList<BinElement> levels, string prefix, bool replace)
    {
        var old = ProgressionStore.Load(mapPath);
        if (replace && ProgressionStore.PathFor(mapPath) is { } file && File.Exists(file)) File.Copy(file, file + ".bak", overwrite: true);
        var spec = Tags(world, levels, prefix, replace ? null : old);
        ProgressionStore.Save(mapPath, spec);
        return spec;
    }

    /// <summary>
    /// Checks the generated world by itself, apart from the rest of the map: "ok" or what is wrong. Needs terrain.
    /// </summary>
    public static string Check(WorldLayout.World world, IReadOnlyList<BinElement> levels, bool movement)
    {
        var map = ProjectManager.NewMap("check/check/check");
        MapModel.Levels(map).Children.Clear();
        MapModel.Levels(map).Children.AddRange(levels);
        var res = Progression.Analyze(map, Tags(world, levels, ""), movement: movement);
        var wrong = res.Issues.Concat(res.Stranded).Concat(res.Unreachable.Select(u => $"{u.Item} in {u.Room}: {u.Why}")).ToList();
        if (res.GoalReached && res.RoomSphere.Count == levels.Count && wrong.Count == 0) return "ok";
        return $"{res.RoomSphere.Count}/{levels.Count} rooms reached, goal {(res.GoalReached ? "reachable" : "not reachable")}" + (wrong.Count > 0 ? ": " + string.Join(" ", wrong.Take(5)) : "");
    }

    /// <summary>Side and border cell of <paramref name="room"/>'s door to <paramref name="other"/>; inside the opening every terrain mode makes.</summary>
    private static (string Side, int At) DoorOf(WorldLayout.World world, int room, int other)
    {
        Rectangle r = world.Pixels(room, Point.Empty), o = world.Pixels(other, Point.Empty);
        var p = WorldLayout.Contact(r, o) ?? throw new InvalidOperationException($"Rooms {room} and {other} are planned to connect but don't touch.");
        if (!p.Vertical) return (p.Gap.X == r.Left ? "left" : "right", (p.Gap.Bottom - r.Y) / 8 - RoomTerrain.Wall - 1);
        return (p.Gap.Y == r.Top ? "top" : "bottom", ((p.Gap.Left + p.Gap.Right) / 2 - r.X) / 8);
    }

    /// <summary>Puts a strawberry in every loot room and a crystal heart in the goal room, where the player can stand. Needs terrain. Returns how many.</summary>
    public static int PlaceCollectibles(MapBin map, WorldLayout.World world, IReadOnlyList<BinElement> levels)
    {
        if (world.Plan is not { } plan) return 0;
        int id = MapModel.NextId(map), placed = 0;
        for (int i = 0; i < plan.Rooms.Count; i++)
        {
            bool goal = plan.Rooms[i].Role == Role.Goal;
            if (!goal && !plan.Rooms[i].Berry) continue;
            var room = new Room(levels[i]);
            if (Spot(room) is not { } at) continue;
            var e = new BinElement(goal ? "blackGem" : "strawberry");
            e.Set("id", id++);
            e.Set("x", at.X * 8 + 4);
            e.Set("y", at.Y * 8 - 8);
            if (goal) e.Set("fake", false);
            else { e.Set("winged", false); e.Set("checkpointID", -1); e.Set("order", -1); }
            room.EntitiesEl.Children.Add(e);
            placed++;
        }
        return placed;
    }

    /// <summary>The standing cell farthest from the room's doors and spawns with three clear rows above, by the movement model.</summary>
    private static (int X, int Y)? Spot(Room room)
    {
        var spawns = room.EntitiesEl.Children.Where(MapModel.IsSpawn).Select(e => (X: e.Int("x") / 8, Y: (e.Int("y") - 1) / 8)).ToList();
        foreach (var tech in new[] { Tech.NoDash, Tech.Basic })
        {
            var an = RoomAnalysis.Analyze(room, tech, spawns);
            var avoid = an.Exits.SelectMany(e => e.Cells(an.Cols, an.Rows)).Concat(spawns).ToList();
            (int X, int Y)? best = null;
            int bestDistance = -1;
            for (int y = 4; y < an.Rows - 1; y++)
                for (int x = 2; x < an.Cols - 2; x++)
                {
                    if (!an.ReachedGround(x, y) || !Clear(an, x, y)) continue;
                    int d = avoid.Count == 0 ? 0 : avoid.Min(a => Math.Abs(a.X - x) + Math.Abs(a.Y - y));
                    if (d > bestDistance) (best, bestDistance) = ((x, y), d);
                }
            if (best != null) return best;
        }
        return null;

        static bool Clear(RoomAnalysis an, int x, int y)
        {
            for (int dy = 0; dy <= 3; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (an.Grid[x + dx, y - dy] != CellKind.Air) return false;
            return true;
        }
    }

    /// <summary>The plan in words, for the log and the command line.</summary>
    public static List<string> Describe(Plan plan)
    {
        var lines = new List<string>();
        for (int a = 0; a < plan.Areas; a++)
        {
            var rooms = plan.Rooms.Where(r => r.Area == a).ToList();
            string ability = rooms.First(r => r.Role == Role.Ability).Item!;
            string way = a == 0 ? "start" : "opens with " + plan.Links.First(l => l.Kind == LinkKind.Area && plan.Rooms[l.B].Area == a).Needs;
            string key = rooms.First(r => r.Role == Role.Treasure).Item is { } k ? $", boss guards the {k}" : "";
            lines.Add($"Area {a + 1} ({way}): {rooms.Count} rooms, gives {ability}{key}");
        }
        if (plan.DroppedLoops > 0) lines.Add($"{plan.DroppedLoops} shortcut(s) or challenge exit(s) left out: they did not fit this layout");
        return lines;
    }
}
