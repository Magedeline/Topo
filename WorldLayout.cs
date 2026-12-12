namespace CELMapViewer;

/// <summary>
/// World-scale layout: room "chips" measured in Celeste screens, region colours (the room colour index),
/// passages between rooms that share a wall, edge snapping, and a seeded generator for connected room layouts.
/// The generator follows Metroidvania Studio's minimap generator (MIT, Barimi), with one cell = one screen.
/// </summary>
public static class WorldLayout
{
    /// <summary>One chip unit: a Celeste screen, 40 × 23 tiles.</summary>
    public const int ScreenW = 320, ScreenH = 184;

    /// <summary>Shortest shared wall (pixels) that counts as a passage; a corner contact is not one.</summary>
    public const int MinPassage = 24;

    public readonly record struct Chip(int W, int H)
    {
        public string Id => $"{W}x{H}";
        public Size Pixels => new(W * ScreenW, H * ScreenH);
        public override string ToString() => $"{W}×{H}";
    }

    public static readonly (string Label, Chip[] Chips)[] ChipGroups =
    {
        ("Screens", new Chip[] { new(1, 1), new(2, 2), new(3, 2), new(2, 3), new(3, 3) }),
        ("Corridors", new Chip[] { new(2, 1), new(3, 1), new(4, 1), new(6, 1) }),
        ("Shafts", new Chip[] { new(1, 2), new(1, 3), new(1, 4), new(1, 6) }),
    };

    public static IEnumerable<Chip> AllChips => ChipGroups.SelectMany(g => g.Chips);

    public static Chip? ParseChip(string id)
    {
        var p = id.ToLowerInvariant().Split('x');
        return p.Length == 2 && int.TryParse(p[0], out int w) && int.TryParse(p[1], out int h) && w is >= 1 and <= 16 && h is >= 1 and <= 16
            ? new Chip(w, h) : null;
    }

    // ---- regions ----

    /// <summary>Region colour per room colour index ("c"). 0 is "no region".</summary>
    public static readonly Color[] RegionColors =
    {
        Color.FromArgb(0x8a, 0x8f, 0x98), Color.FromArgb(0x34, 0x89, 0x9f), Color.FromArgb(0xbc, 0x78, 0x42),
        Color.FromArgb(0x75, 0x66, 0xac), Color.FromArgb(0x97, 0x56, 0x78), Color.FromArgb(0x43, 0x8c, 0x66),
        Color.FromArgb(0xc6, 0xa2, 0x47),
    };

    public static readonly string[] RegionNames = { "None", "Teal", "Copper", "Violet", "Plum", "Moss", "Gold" };

    /// <summary>The room's region colour: its custom "color" when set, else the colour index.</summary>
    public static Color RegionOf(BinElement level)
    {
        if (ParseHex(level.Str("color")) is { } custom) return custom;
        return RegionColors[Math.Clamp(level.Int("c"), 0, RegionColors.Length - 1)];
    }

    public static Color? ParseHex(string s)
    {
        s = s.Trim().TrimStart('#');
        if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out int v)) return null;
        return Color.FromArgb((v >> 16) & 255, (v >> 8) & 255, v & 255);
    }

    public static string Hex(Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    /// <summary>The closest region colour index (1–6) to a colour.</summary>
    public static int NearestRegion(Color c)
    {
        int best = 1, bestD = int.MaxValue;
        for (int i = 1; i < RegionColors.Length; i++)
        {
            var r = RegionColors[i];
            int d = (r.R - c.R) * (r.R - c.R) + (r.G - c.G) * (r.G - c.G) + (r.B - c.B) * (r.B - c.B);
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    // ---- passages and snapping ----

    /// <summary>Two rooms sharing a wall. <c>Gap</c> is the shared segment in world pixels (zero width or height).</summary>
    public readonly record struct Passage(int A, int B, Rectangle Gap)
    {
        public bool Vertical => Gap.Height == 0;   // A is above B
    }

    public static List<Passage> Passages(IReadOnlyList<Rectangle> rooms, int min = MinPassage)
    {
        var list = new List<Passage>();
        for (int i = 0; i < rooms.Count; i++)
            for (int j = i + 1; j < rooms.Count; j++)
                if (Contact(rooms[i], rooms[j], min) is { } p) list.Add(p with { A = p.A == 0 ? i : j, B = p.A == 0 ? j : i });
        return list;
    }

    /// <summary>Room attribute listing the neighbours (by name, comma separated) a room shares a wall with but has no doorway to.</summary>
    public const string SealedAttr = "topoSealed";

    /// <summary>Passages between map rooms, without the walls a generated world keeps closed (<see cref="SealedAttr"/> on either room).</summary>
    public static List<Passage> Passages(IReadOnlyList<BinElement> levels)
    {
        var list = Passages(levels.Select(l => new Rectangle(l.Int("x"), l.Int("y"), l.Int("width"), l.Int("height"))).ToList());
        if (levels.Any(l => l.Find(SealedAttr) != null)) list.RemoveAll(p => IsSealed(levels[p.A], levels[p.B]));
        return list;
    }

    private static string BareName(BinElement level) => level.Str("name") is var n && n.StartsWith("lvl_") ? n[4..] : n;
    private static string[] SealedOf(BinElement level) => level.Find(SealedAttr) == null ? Array.Empty<string>() : level.Str(SealedAttr).Split(',', StringSplitOptions.RemoveEmptyEntries);

    public static bool IsSealed(BinElement a, BinElement b) => SealedOf(a).Contains(BareName(b)) || SealedOf(b).Contains(BareName(a));

    /// <summary>Keeps the closed walls of a room when it is renamed.</summary>
    public static void RenameSealed(MapBin map, string from, string to)
    {
        foreach (var l in MapModel.Levels(map).Children)
            if (SealedOf(l) is { Length: > 0 } names && names.Contains(from)) l.Set(SealedAttr, string.Join(",", names.Select(n => n == from ? to : n)));
    }

    /// <summary>Lets <paramref name="a"/> and <paramref name="b"/> connect again. Returns whether the wall between them was sealed.</summary>
    public static bool Unseal(BinElement a, BinElement b)
    {
        if (!IsSealed(a, b)) return false;
        foreach (var (l, other) in new[] { (a, BareName(b)), (b, BareName(a)) })
        {
            var left = SealedOf(l).Where(n => n != other).ToList();
            if (left.Count == 0) l.Remove(SealedAttr); else l.Set(SealedAttr, string.Join(",", left));
        }
        return true;
    }

    /// <summary>The passage between two rooms (A = 0 means <paramref name="a"/> is left of / above <paramref name="b"/>), or null.</summary>
    public static Passage? Contact(Rectangle a, Rectangle b, int min = MinPassage)
    {
        if (a.Right == b.Left || b.Right == a.Left)
        {
            int top = Math.Max(a.Top, b.Top), bottom = Math.Min(a.Bottom, b.Bottom);
            if (bottom - top < min) return null;
            bool aLeft = a.Right == b.Left;
            return new Passage(aLeft ? 0 : 1, aLeft ? 1 : 0, new Rectangle(aLeft ? a.Right : a.Left, top, 0, bottom - top));
        }
        if (a.Bottom == b.Top || b.Bottom == a.Top)
        {
            int left = Math.Max(a.Left, b.Left), right = Math.Min(a.Right, b.Right);
            if (right - left < min) return null;
            bool aAbove = a.Bottom == b.Top;
            return new Passage(aAbove ? 0 : 1, aAbove ? 1 : 0, new Rectangle(left, aAbove ? a.Bottom : a.Top, right - left, 0));
        }
        return null;
    }

    /// <summary>
    /// Moves <paramref name="r"/> by at most <paramref name="threshold"/> pixels per axis so one of its edges meets
    /// an edge of a nearby room (flush against it or aligned with it). Returns the snapped location.
    /// </summary>
    public static Point SnapToEdges(Rectangle r, IEnumerable<Rectangle> others, int threshold)
    {
        int bestX = threshold + 1, bestY = threshold + 1, dx = 0, dy = 0;
        foreach (var o in others)
        {
            bool nearY = r.Bottom >= o.Top - threshold && r.Top <= o.Bottom + threshold;
            bool nearX = r.Right >= o.Left - threshold && r.Left <= o.Right + threshold;
            if (nearY)
                foreach (int target in new[] { o.Left - r.Width, o.Right, o.Left, o.Right - r.Width })
                {
                    int d = target - r.X;
                    if (Math.Abs(d) < bestX) { bestX = Math.Abs(d); dx = d; }
                }
            if (nearX)
                foreach (int target in new[] { o.Top - r.Height, o.Bottom, o.Top, o.Bottom - r.Height })
                {
                    int d = target - r.Y;
                    if (Math.Abs(d) < bestY) { bestY = Math.Abs(d); dy = d; }
                }
        }
        return new Point(r.X + dx, r.Y + dy);
    }

    public static bool Overlaps(Rectangle r, IEnumerable<Rectangle> others) => others.Any(o => o.IntersectsWith(r));

    // ---- generator ----

    /// <param name="Label">Name of the room after the prefix; null = its number.</param>
    public sealed record GenRoom(Rectangle Cells, int Region, string? Label = null);

    public sealed class World
    {
        public readonly List<GenRoom> Rooms = new();
        public int Seed;
        /// <summary>The rooms that connect (lower index first); null = every two rooms that share a wall.</summary>
        public HashSet<(int A, int B)>? Links;
        /// <summary>What the rooms and doors are for, when this is a <see cref="Metroidvania"/> world.</summary>
        public Metroidvania.Plan? Plan;

        /// <summary>The doorways of the world, in pixels from its origin.</summary>
        public List<Passage> Doorways()
        {
            var all = Passages(Enumerable.Range(0, Rooms.Count).Select(i => Pixels(i, Point.Empty)).ToList());
            if (Links != null) all.RemoveAll(p => !Links.Contains((Math.Min(p.A, p.B), Math.Max(p.A, p.B))));
            return all;
        }

        public Rectangle Pixels(int i, Point origin)
        {
            var c = Rooms[i].Cells;
            return new Rectangle(origin.X + c.X * ScreenW, origin.Y + c.Y * ScreenH, c.Width * ScreenW, c.Height * ScreenH);
        }
    }

    /// <summary>SplitMix64, so a saved seed gives the same layout on every runtime.</summary>
    internal sealed class Rng
    {
        private ulong _state;
        public Rng(int seed) { _state = unchecked((uint)seed); }

        public int Next(int limit)
        {
            unchecked
            {
                ulong v = _state += 0x9E3779B97F4A7C15UL;
                v = (v ^ (v >> 30)) * 0xBF58476D1CE4E5B9UL;
                v = (v ^ (v >> 27)) * 0x94D049BB133111EBUL;
                return (int)((v ^ (v >> 31)) % (uint)limit);
            }
        }

        public void Shuffle<T>(T[] items)
        {
            for (int i = items.Length - 1; i > 0; i--)
            {
                int j = Next(i + 1);
                (items[i], items[j]) = (items[j], items[i]);
            }
        }
    }

    public const int MaxRooms = 512;

    /// <summary>
    /// A connected layout of <paramref name="count"/> rooms. Routes alternate between corridors, stairways, switchbacks
    /// and branch clusters; now and then a chip that bridges two rooms far apart on the route becomes a shortcut.
    /// <paramref name="regions"/> = 0 picks a region count from the room count; regions are grown from spread-out centres.
    /// </summary>
    public static World Generate(int count, IReadOnlyList<Chip> chipList, int regions, int seed)
    {
        if (count < 1 || count > MaxRooms) throw new ArgumentException($"Room count must be 1–{MaxRooms}.");
        if (chipList.Count == 0) throw new ArgumentException("Pick at least one chip.");
        var chips = chipList.Distinct().OrderBy(c => c.Id, StringComparer.Ordinal).ToArray();
        var rng = new Rng(seed);
        var colours = Enumerable.Range(1, RegionColors.Length - 1).ToArray();
        rng.Shuffle(colours);
        int n = regions <= 0 ? Math.Clamp((int)Math.Ceiling(Math.Sqrt(count) / 2), 1, 6) : Math.Min(regions, 6);
        n = Math.Min(n, count);

        var neighbors = new List<int>[count];
        var cells = Grow(chips, rng, neighbors);

        var centres = RegionCentres(neighbors, n, rng);
        var region = Enumerable.Repeat(-1, count).ToArray();
        var queue = new Queue<int>();
        for (int i = 0; i < n; i++) { region[centres[i]] = i; queue.Enqueue(centres[i]); }
        while (queue.TryDequeue(out int room))
            foreach (int next in neighbors[room])
                if (region[next] == -1) { region[next] = region[room]; queue.Enqueue(next); }

        var world = new World { Seed = seed };
        for (int i = 0; i < count; i++) world.Rooms.Add(new GenRoom(cells[i], colours[Math.Max(0, region[i])]));
        return world;
    }

    private static int[] RegionCentres(List<int>[] neighbors, int count, Rng rng)
    {
        var candidates = Enumerable.Range(0, neighbors.Length).ToArray();
        rng.Shuffle(candidates);
        var centres = new int[count];
        var nearest = Enumerable.Repeat(int.MaxValue, neighbors.Length).ToArray();
        for (int i = 0; i < count; i++)
        {
            int centre = candidates.MaxBy(r => nearest[r]);
            centres[i] = centre;
            if (i + 1 == count) break;
            var d = Distances(neighbors, centre);
            foreach (int r in candidates) if (d[r] >= 0) nearest[r] = Math.Min(nearest[r], d[r]);
        }
        return centres;
    }

    private readonly record struct Attachment(int Parent, int Side, int X, int Y);
    private enum RouteForm { Corridor, Stairway, Switchback, Branches }

    private static List<Rectangle> Grow(Chip[] chips, Rng rng, List<int>[] neighbors)
    {
        var rooms = new List<Rectangle>(neighbors.Length);
        var occupied = new Dictionary<(int X, int Y), int>();
        var passages = new List<int>[neighbors.Length];
        var form = RouteForm.Corridor;
        int heading = rng.Next(4), remaining = 0, branchRoot = 0, branchHeading = heading, step = 0;
        int nextShortcut = 8, extra = 0;
        var contacts = new List<int>();
        for (int i = 0; i < neighbors.Length; i++)
        {
            var chip = chips[rng.Next(chips.Length)];
            int x = 0, y = 0;
            neighbors[i] = new List<int>();
            passages[i] = new List<int>();
            if (i > 0)
            {
                int parent = i - 1;
                if (remaining == 0)
                {
                    // start a new route from an uncrowded room, with its own rhythm
                    parent = rng.Next(i);
                    int other = rng.Next(i);
                    if (neighbors[other].Count < neighbors[parent].Count) parent = other;
                    heading = rng.Next(4);
                    branchRoot = parent; branchHeading = heading; step = 0;
                    form = (RouteForm)rng.Next(4);
                    remaining = form switch
                    {
                        RouteForm.Corridor => 6 + rng.Next(6),
                        RouteForm.Switchback => 7 + rng.Next(5),
                        _ => 4 + rng.Next(5),
                    };
                }
                else
                {
                    int cross = (branchHeading < 2 ? 2 : 0) + (branchHeading & 1);
                    switch (form)
                    {
                        case RouteForm.Corridor: heading = branchHeading; break;
                        case RouteForm.Stairway: heading = step % 2 == 0 ? branchHeading : cross; break;
                        case RouteForm.Switchback: heading = step % 4 == 3 ? cross : (step / 4 % 2 == 0 ? branchHeading : branchHeading ^ 1); break;
                        case RouteForm.Branches:
                            if (step % 2 == 0 && passages[branchRoot].Count < 4) { parent = branchRoot; heading = (branchHeading + step / 2) % 4; }
                            break;
                    }
                }
                Attachment? shortcut = null;
                if (i >= nextShortcut)
                {
                    shortcut = FindShortcut(rooms, occupied, chip, passages, rng, contacts);
                    if (shortcut == null && chips.Length > 1)
                    {
                        var alt = chips[rng.Next(chips.Length)];
                        if (alt != chip && FindShortcut(rooms, occupied, alt, passages, rng, contacts) is { } s) { shortcut = s; chip = alt; }
                    }
                    nextShortcut = i + (shortcut.HasValue ? 6 + rng.Next(5) : 2);
                }
                var next = shortcut ?? FindAttachment(rooms, occupied, chip.W, chip.H, parent, heading, extra > i / 4, rng);
                neighbors[i].Add(next.Parent);
                neighbors[next.Parent].Add(i);
                (x, y, heading) = (next.X, next.Y, next.Side);
                remaining--;
                step++;
            }
            Contacts(occupied, x, y, chip.W, chip.H, passages[i]);
            foreach (int other in passages[i]) passages[other].Add(i);
            if (i > 0) extra += passages[i].Count - 1;
            rooms.Add(new Rectangle(x, y, chip.W, chip.H));
            for (int dx = 0; dx < chip.W; dx++)
                for (int dy = 0; dy < chip.H; dy++) occupied.Add((x + dx, y + dy), i);
        }
        return rooms;
    }

    private static Attachment FindAttachment(List<Rectangle> rooms, Dictionary<(int, int), int> occupied,
        int w, int h, int preferred, int heading, bool avoidExtra, Rng rng)
    {
        int start = rng.Next(rooms.Count), bestCost = int.MaxValue;
        Attachment best = default;
        for (int attempt = 0; attempt <= rooms.Count; attempt++)
        {
            int parent = attempt == 0 ? preferred : (start + attempt - 1) % rooms.Count;
            if (attempt > 0 && parent == preferred) continue;
            foreach (var c in Candidates(rooms[parent], parent, w, h, 4, rng))
            {
                int cost = c.Side == heading ? 0 : c.Side == (heading ^ 1) ? 14 : 5;
                cost += rng.Next(6);
                if (cost >= bestCost || !Fits(occupied, c, w, h)) continue;
                cost += Clearance(c.X, c.Y, parent);
                if (cost >= bestCost) continue;
                bestCost = cost; best = c;
            }
            if (bestCost <= 14 || (attempt >= (avoidExtra ? 8 : 3) && bestCost < int.MaxValue)) return best;
        }
        if (bestCost < int.MaxValue) return best;
        throw new InvalidOperationException("No free room edge found.");

        int Clearance(int x, int y, int parent)
        {
            int cost = 0;
            for (int d = 1; d <= 2; d++)
            {
                int weight = d == 2 ? 1 : avoidExtra ? 24 : 3;
                for (int dx = 0; dx < w; dx++)
                {
                    if (Other(x + dx, y - d)) cost += weight;
                    if (Other(x + dx, y + h - 1 + d)) cost += weight;
                }
                for (int dy = 0; dy < h; dy++)
                {
                    if (Other(x - d, y + dy)) cost += weight;
                    if (Other(x + w - 1 + d, y + dy)) cost += weight;
                }
            }
            return cost;
            bool Other(int cx, int cy) => occupied.TryGetValue((cx, cy), out int owner) && owner != parent;
        }
    }

    private static Attachment? FindShortcut(List<Rectangle> rooms, Dictionary<(int, int), int> occupied, Chip chip,
        List<int>[] passages, Rng rng, List<int> contacts)
    {
        int start = rng.Next(rooms.Count), anchors = Math.Min(24, rooms.Count), longest = 4;
        Attachment? best = null;
        for (int i = 0; i < anchors; i++)
        {
            int parent = (start + i * rooms.Count / anchors) % rooms.Count;
            int[]? dist = null;
            foreach (var c in Candidates(rooms[parent], parent, chip.W, chip.H, int.MaxValue, rng))
            {
                if (!Fits(occupied, c, chip.W, chip.H)) continue;
                Contacts(occupied, c.X, c.Y, chip.W, chip.H, contacts);
                if (contacts.Count != 2) continue;
                int other = contacts[0] == parent ? contacts[1] : contacts[0];
                dist ??= Distances(passages, parent, rooms.Count);
                int detour = dist[other];
                // only worth it when it replaces at least five passages with two
                if (detour <= longest) continue;
                longest = detour; best = c;
                if (detour >= 10) return best;
            }
        }
        return best;
    }

    private static int[] Distances(List<int>[] graph, int start, int count = -1)
    {
        if (count < 0) count = graph.Length;
        var d = Enumerable.Repeat(-1, count).ToArray();
        var q = new Queue<int>();
        d[start] = 0; q.Enqueue(start);
        while (q.TryDequeue(out int r))
            foreach (int o in graph[r] ?? new List<int>())
                if (o < count && d[o] < 0) { d[o] = d[r] + 1; q.Enqueue(o); }
        return d;
    }

    private static IEnumerable<Attachment> Candidates(Rectangle anchor, int parent, int w, int h, int perSide, Rng rng)
    {
        for (int side = 0; side < 4; side++)
        {
            bool horizontal = side < 2;
            int span = horizontal ? h : w;
            int anchorSpan = horizontal ? anchor.Height : anchor.Width;
            int offsets = anchorSpan + span - 1, first = rng.Next(offsets), samples = Math.Min(offsets, perSide);
            for (int s = 0; s < samples; s++)
            {
                int offset = (first + s * offsets / samples) % offsets - span + 1;
                int x = anchor.X + (horizontal ? (side == 0 ? -w : anchor.Width) : offset);
                int y = anchor.Y + (horizontal ? offset : (side == 2 ? -h : anchor.Height));
                yield return new Attachment(parent, side, x, y);
            }
        }
    }

    private static bool Fits(Dictionary<(int, int), int> occupied, Attachment c, int w, int h)
    {
        for (int dx = 0; dx < w; dx++)
            for (int dy = 0; dy < h; dy++)
                if (occupied.ContainsKey((c.X + dx, c.Y + dy))) return false;
        return true;
    }

    private static void Contacts(Dictionary<(int, int), int> occupied, int x, int y, int w, int h, List<int> contacts)
    {
        contacts.Clear();
        for (int dx = 0; dx < w; dx++) { Visit(x + dx, y - 1); Visit(x + dx, y + h); }
        for (int dy = 0; dy < h; dy++) { Visit(x - 1, y + dy); Visit(x + w, y + dy); }
        void Visit(int cx, int cy)
        {
            if (occupied.TryGetValue((cx, cy), out int owner) && !contacts.Contains(owner)) contacts.Add(owner);
        }
    }

    // ---- into the map ----

    /// <summary>Where a generated world goes: two screens right of the map's rooms, on the screen grid.</summary>
    public static Point OriginBeside(MapBin map)
    {
        var b = MapModel.MapBounds(map);
        if (b.IsEmpty) return Point.Empty;
        int x = (int)Math.Ceiling((b.Right + 2.0 * ScreenW) / ScreenW) * ScreenW;
        int y = (int)Math.Floor(b.Top / (double)ScreenH) * ScreenH;
        return new Point(x, y);
    }

    /// <summary>
    /// Adds the world's rooms to the map as levels named <c>prefix-000</c>…, coloured by region. With
    /// <paramref name="blockout"/> each room gets walls of <paramref name="tile"/> with openings at its passages,
    /// a few ledges under openings in the ceiling, and a player spawn on the floor. Returns the new levels.
    /// </summary>
    public static List<BinElement> AddToMap(MapBin map, World world, Point origin, string prefix, bool blockout, char tile = '1')
    {
        var rects = Enumerable.Range(0, world.Rooms.Count).Select(i => world.Pixels(i, origin)).ToList();
        var added = new List<BinElement>();
        int id = MapModel.NextId(map);
        for (int i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            var level = MapModel.NewLevel(MapModel.UniqueName(map, $"{prefix}-{world.Rooms[i].Label ?? i.ToString("000")}"), r.X, r.Y, r.Width, r.Height);
            level.Set("c", world.Rooms[i].Region);
            MapModel.Levels(map).Children.Add(level);
            added.Add(level);
        }
        if (world.Links != null)
            foreach (var pair in Passages(rects).Where(p => !world.Links.Contains((Math.Min(p.A, p.B), Math.Max(p.A, p.B)))).GroupBy(p => Math.Min(p.A, p.B)))
                added[pair.Key].Set(SealedAttr, string.Join(",", pair.Select(p => BareName(added[Math.Max(p.A, p.B)]))));
        if (blockout) Blockout(added, tile, ref id);
        return added;
    }

    /// <summary>Walls with openings at shared walls, ledges below ceiling openings, and one spawn per room.</summary>
    public static void Blockout(List<BinElement> levels, char tile, ref int nextId)
    {
        var rects = levels.Select(l => new Rectangle(l.Int("x"), l.Int("y"), l.Int("width"), l.Int("height"))).ToList();
        var passages = Passages(levels);
        for (int i = 0; i < levels.Count; i++)
        {
            var room = new Room(levels[i]);
            var g = room.Grid(true);
            int cols = g.Cols, rows = g.Rows;
            const int wall = 2;
            for (int y = 0; y < rows; y++)
                for (int x = 0; x < cols; x++)
                    if (x < wall || y < wall || x >= cols - wall || y >= rows - wall) g[x, y] = tile;

            var r = rects[i];
            var ceilingOpenings = new List<(int From, int To)>();
            foreach (var p in passages.Where(p => p.A == i || p.B == i))
            {
                if (!p.Vertical)
                {
                    bool left = p.Gap.X == r.Left;
                    int top = (p.Gap.Top - r.Y) / 8, bottom = (p.Gap.Bottom - r.Y) / 8;   // shared rows [top, bottom)
                    int floor = Math.Min(bottom, rows - wall);                             // first floor row
                    int from = Math.Max(Math.Max(top, wall), floor - 5);
                    for (int y = from; y < floor; y++)
                        for (int x = 0; x < wall; x++) g[left ? x : cols - 1 - x, y] = '0';
                    if (bottom < rows - wall)   // the doorway is above this room's floor: give it a sill to land on
                        for (int x = 0; x < 6; x++) g[left ? wall + x : cols - 1 - wall - x, floor] = tile;
                }
                else
                {
                    bool top = p.Gap.Y == r.Top;
                    int a = (p.Gap.Left - r.X) / 8, b = (p.Gap.Right - r.X) / 8;
                    int mid = (a + b) / 2, half = Math.Min(3, (b - a) / 2);
                    int from = Math.Max(wall, mid - half), to = Math.Min(cols - wall, mid + half);
                    for (int x = from; x < to; x++)
                        for (int y = 0; y < wall; y++) g[x, top ? y : rows - 1 - y] = '0';
                    if (top) ceilingOpenings.Add((from, to));
                }
            }
            // ledges zig-zagging up to each opening in the ceiling
            foreach (var (from, to) in ceilingOpenings)
            {
                int mid = (from + to) / 2, side = 0;
                for (int y = rows - wall - 5; y > wall + 2; y -= 5, side ^= 1)
                {
                    int x0 = Math.Clamp(side == 0 ? mid - 7 : mid + 3, wall, cols - wall - 4);
                    for (int x = x0; x < x0 + 4; x++) g[x, y] = tile;
                }
            }
            room.CommitGrid(true);

            var ents = room.EntitiesEl;
            if (!ents.Children.Any(MapModel.IsSpawn))
            {
                int sx = wall + 2;
                while (sx < cols - wall - 1 && g[sx, rows - wall - 1] != '0') sx++;
                var spawn = new BinElement("player");
                spawn.Set("id", nextId++);
                spawn.Set("x", sx * 8 + 4);
                spawn.Set("y", (rows - wall) * 8);
                ents.Children.Add(spawn);
            }
        }
    }
}
