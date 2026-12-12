using System.Text.RegularExpressions;

namespace MetroidvaniaTopoGen;

/// <summary>
/// Lays donor rooms out on the cell grid, then adds shortcuts, the goal, gates and keys. Every attempt is checked from
/// scratch by <see cref="ValidateReachability"/>; a failed one is thrown away and a new layout is tried.
/// </summary>
public sealed partial class LargeMetroidvaniaSolver
{
    private const int MinShortcutDepthGap = 4;

    private sealed record Socket(LargeRoomNode Room, DoorPort Port);

    private readonly SolverOptions options;
    private readonly List<RoomTemplate> templates;
    private readonly List<string> zones;

    // State of the current attempt.
    private Random rng = new(0);
    private MapLayout layout = new();
    private Dictionary<RoomTemplate, int> uses = [];

    public List<string> Warnings { get; } = [];

    public LargeMetroidvaniaSolver(IEnumerable<RoomTemplate> donors, SolverOptions options)
    {
        this.options = options;
        templates = [];
        foreach (RoomTemplate t in donors)
        {
            if (t.CellsHigh > options.MaxConsecutiveVerticalCells)
                Warnings.Add($"{t.Name}: not used, it is {t.CellsHigh} cells high and the vertical limit is {options.MaxConsecutiveVerticalCells}.");
            else if (t.IsShaft && !t.Openings.Keys.Any(p => p.Side.IsHorizontal()))
                Warnings.Add($"{t.Name}: not used, a shaft needs a doorway in its left or right wall.");
            else templates.Add(t);
        }
        if (templates.Count == 0)
            throw new InvalidOperationException("No donor room can be used." + Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", Warnings));

        zones = templates.Select(t => t.ZoneTag).Where(z => z != TemplateScanner.DefaultZone).Distinct()
                         .OrderBy(z => Digits().Replace(z, m => m.Value.PadLeft(6, '0')), StringComparer.Ordinal).ToList();
        if (zones.Count == 0) zones.Add(TemplateScanner.DefaultZone);
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    public IReadOnlyList<string> Zones => zones;

    public MapLayout Solve()
    {
        var failures = new Dictionary<string, int>();
        for (int attempt = 1; attempt <= options.MaxAttempts; attempt++)
        {
            rng = new Random(unchecked(options.Seed + (attempt - 1) * 1_000_003));
            layout = new MapLayout { Attempt = attempt };
            uses = templates.ToDictionary(t => t, _ => 0);

            string? failure = Grow();
            if (failure == null)
            {
                RefreshRoute();
                AddShortcuts();
                failure = (Strict ? CheckPacing() : null) ?? AssignLocks();
            }
            if (failure == null && !ValidateReachability(layout, options, out string reason)) failure = reason;
            if (failure == null) return layout;
            failures[failure] = failures.GetValueOrDefault(failure) + 1;
        }
        throw new InvalidOperationException(
            $"No valid map in {options.MaxAttempts} attempts. Reasons:{Environment.NewLine}  " +
            string.Join(Environment.NewLine + "  ", failures.OrderByDescending(f => f.Value).Select(f => $"{f.Value}x {f.Key}")));
    }

    /// <summary>The first half of the attempts also have to be well paced; after that any valid map will do.</summary>
    private bool Strict => layout.Attempt <= options.MaxAttempts / 2;

    private string? CheckPacing()
    {
        if (layout.ShortcutCount == 0 && layout.Attempt <= options.MaxAttempts / 3) return "no shortcut loop fits";
        if (layout.Goal.ZoneIndex != zones.Count - 1) return "the goal is not in the last zone";
        if (layout.CriticalPath.Count < 1.5 * Math.Sqrt(options.TargetRoomCount)) return "the route to the goal is too short for the map's size";
        return layout.Goal.Depth < 0.6 * layout.Rooms.Max(r => r.Depth) ? "the goal is much closer to the start than the deepest room" : null;
    }

    // ---------------------------------------------------------------- growth

    private int ZoneNow => Math.Min(zones.Count - 1, layout.Rooms.Count * zones.Count / options.TargetRoomCount);

    private string? Grow()
    {
        Place(PickStart(), new GridPos(0, 0), 0, null, null);
        layout.Start.IsStart = true;

        while (layout.Rooms.Count < options.TargetRoomCount)
        {
            if (layout.Rooms.Count == options.TargetRoomCount - 1 && PlaceFinalArena()) break;
            if (!PlaceNext())
                return "growth ran out of doorways that a donor room fits (add donor rooms with more, or better aligned, doorways)";
        }
        return null;
    }

    private RoomTemplate PickStart()
    {
        int Rank(RoomTemplate t) =>
            (t.IsStart ? 0 : 100) + (t.IsBoss ? 40 : 0) + (t.IsShaft ? 20 : 0) +
            (t.ZoneTag == zones[0] || t.ZoneTag == TemplateScanner.DefaultZone ? 0 : 10) +
            (t.Openings.Count >= 2 ? 0 : 5) + (t.IsMultiScreen ? 1 : 0);
        int best = templates.Min(Rank);
        return Pick(templates.Where(t => Rank(t) == best).ToList());
    }

    private bool PlaceNext()
    {
        int zone = ZoneNow;
        List<Socket> open = OpenSockets();

        // Stay inside the current zone while it has room, else bud off the one before it, so zones follow one another.
        foreach (var group in open.Where(s => !Strict || s.Room.ZoneIndex >= zone - 1)
                                  .GroupBy(s => s.Room.ZoneIndex).OrderByDescending(g => g.Key))
        {
            List<Socket> pool = [.. group.OrderByDescending(s => s.Room.Depth)];
            while (pool.Count > 0)
            {
                // Half the time push on from the deepest rooms, otherwise branch anywhere.
                int index = rng.NextDouble() < 0.5 ? rng.Next(Math.Max(1, pool.Count / 4)) : rng.Next(pool.Count);
                Socket socket = pool[index];
                pool.RemoveAt(index);
                if (TryAttach(socket, GrowthTemplates(zone), zone, open.Count)) return true;
            }
        }
        return false;
    }

    private bool SuitsZone(RoomTemplate t, int zone) => t.ZoneTag == zones[zone] || t.ZoneTag == TemplateScanner.DefaultZone;

    /// <summary>The zone's own rooms and the untagged ones. Start rooms are kept for the start, bosses for one per zone.</summary>
    private List<RoomTemplate> GrowthTemplates(int zone)
    {
        double zoneProgress = layout.Rooms.Count * (double)zones.Count / options.TargetRoomCount - zone;
        bool bossAllowed = zone < zones.Count - 1 && zoneProgress > 0.6 &&
                           !layout.Rooms.Any(r => r.ZoneIndex == zone && r.Template.IsBoss);

        List<RoomTemplate> usable = templates.Where(t => SuitsZone(t, zone) && !t.IsStart && (!t.IsBoss || bossAllowed)).ToList();
        if (usable.Count > 0) return usable;
        usable = templates.Where(t => SuitsZone(t, zone)).ToList();
        return usable.Count > 0 ? usable : templates;
    }

    /// <summary>The last room: a boss room, or failing that a 2x2 or 2x1 one, on the deepest doorway it fits.</summary>
    private bool PlaceFinalArena()
    {
        int zone = zones.Count - 1;
        List<RoomTemplate>[] choices =
        [
            templates.Where(t => t.IsBoss && SuitsZone(t, zone)).ToList(),
            templates.Where(t => t.IsBoss).ToList(),
            templates.Where(t => IsArenaSize(t) && SuitsZone(t, zone) && !t.IsStart).ToList()
        ];
        List<Socket> open = [.. OpenSockets().Where(s => !s.Room.IsStart).OrderByDescending(s => s.Room.Depth)];
        foreach (List<RoomTemplate> choice in choices)
            foreach (Socket socket in open)
                if (TryAttach(socket, choice, zone, open.Count)) return true;
        return false;
    }

    private static bool IsArenaSize(RoomTemplate t) => t is { CellsWide: 2, CellsHigh: 1 or 2, IsShaft: false };

    private List<Socket> OpenSockets() =>
        (from room in layout.Rooms
         from port in room.Template.Openings.Keys
         where !room.ConnectedPorts.Contains(port) && !layout.Occupancy.ContainsKey(room.CellBeyond(port))
         select new Socket(room, port)).ToList();

    private bool TryAttach(Socket socket, List<RoomTemplate> candidates, int zone, int openCount)
    {
        GridPos targetEntryCell = socket.Room.CellBeyond(socket.Port);
        ulong exit = socket.Room.Template.Openings[socket.Port];

        foreach (RoomTemplate template in WeightedOrder(candidates, openCount))
        {
            // A shaft brings a second room with it, and the last place is kept for the goal.
            if (template.IsShaft && layout.Rooms.Count + 3 > options.TargetRoomCount) continue;

            List<DoorPort> entries = template.Openings
                .Where(o => o.Key.Side == socket.Port.Side.Opposite() && TemplateScanner.HasDoorRun(o.Value & exit))
                .Select(o => o.Key).ToList();
            Shuffle(entries);
            foreach (DoorPort entryPort in entries)
            {
                GridPos origin = targetEntryCell - entryPort.LocalOffset;
                if (!Fits(template, origin)) continue;

                LargeRoomNode room = Place(template, origin, zone, entryPort, socket);
                if (VerticalRunsAllowed(room) && (!template.IsShaft || AddLanding(room, zone, openCount))) return true;
                RemoveLast(room);
            }
        }
        return false;
    }

    /// <summary>A shaft must open sideways somewhere besides the doorway it was entered by: give it that branch now.</summary>
    private bool AddLanding(LargeRoomNode shaft, int zone, int openCount)
    {
        List<DoorPort> landings = shaft.Template.Openings.Keys
            .Where(p => p.Side.IsHorizontal() && p != shaft.EntryPort && !layout.Occupancy.ContainsKey(shaft.CellBeyond(p))).ToList();
        Shuffle(landings);
        List<RoomTemplate> rooms = GrowthTemplates(zone).Where(t => !t.IsShaft && !t.IsBoss).ToList();
        return landings.Any(port => TryAttach(new Socket(shaft, port), rooms, zone, openCount));
    }

    /// <summary>Random order favouring rooms used less so far, and rooms with more exits when few doorways are left open.</summary>
    private List<RoomTemplate> WeightedOrder(List<RoomTemplate> candidates, int openCount)
    {
        double Weight(RoomTemplate t)
        {
            double weight = 1.0 / Math.Pow(1 + uses[t], 1.5);
            int exits = t.Openings.Count - 1;
            if (openCount < 6 && exits < 2) weight *= 0.05;
            if (openCount > 30 && exits > 2) weight *= 0.4;
            return weight;
        }
        return candidates.Select(t => (Template: t, Key: Math.Log(1 - rng.NextDouble()) / Weight(t)))
                         .OrderByDescending(c => c.Key).Select(c => c.Template).ToList();
    }

    private bool Fits(RoomTemplate template, GridPos origin)
    {
        for (int y = 0; y < template.CellsHigh; y++)
            for (int x = 0; x < template.CellsWide; x++)
                if (layout.Occupancy.ContainsKey(origin + new GridPos(x, y))) return false;
        return true;
    }

    private LargeRoomNode Place(RoomTemplate template, GridPos origin, int zone, DoorPort? entryPort, Socket? from)
    {
        var room = new LargeRoomNode
        {
            Template = template,
            Origin = origin,
            ZoneIndex = zone,
            ZoneTag = zones[zone],
            EntryPort = entryPort,
            Depth = from == null ? 0 : from.Room.Depth + 1,
            IsZoneEntry = layout.Rooms.All(r => r.ZoneIndex != zone)
        };
        layout.Rooms.Add(room);
        uses[template]++;
        foreach (GridPos cell in room.Cells()) layout.Occupancy.Add(cell, room);
        if (from != null && entryPort is { } entry) Connect(from.Room, from.Port, room, entry, isShortcut: false);
        return room;
    }

    private void RemoveLast(LargeRoomNode room)
    {
        Disconnect(room.Edges[0]);
        foreach (GridPos cell in room.Cells()) layout.Occupancy.Remove(cell);
        uses[room.Template]--;
        layout.Rooms.RemoveAt(layout.Rooms.Count - 1);
    }

    private LargeRoomEdge Connect(LargeRoomNode a, DoorPort portA, LargeRoomNode b, DoorPort portB, bool isShortcut)
    {
        var there = new LargeRoomEdge { From = a, To = b, LocalPort = portA, IsShortcut = isShortcut };
        var back = new LargeRoomEdge { From = b, To = a, LocalPort = portB, IsShortcut = isShortcut, Reverse = there };
        there.Reverse = back;
        a.Edges.Add(there);
        b.Edges.Add(back);
        a.ConnectedPorts.Add(portA);
        b.ConnectedPorts.Add(portB);
        if (UpperCell(there) is { } upper) layout.VerticalLinks.Add(upper);
        return there;
    }

    private void Disconnect(LargeRoomEdge edge)
    {
        if (UpperCell(edge) is { } upper) layout.VerticalLinks.Remove(upper);
        foreach (LargeRoomEdge half in new[] { edge, edge.Reverse })
        {
            half.From.Edges.Remove(half);
            half.From.ConnectedPorts.Remove(half.LocalPort);
        }
    }

    private static GridPos? UpperCell(LargeRoomEdge edge) => edge.LocalPort.Side switch
    {
        Side.Down => edge.From.Origin + edge.LocalPort.LocalOffset,
        Side.Up => edge.To.Origin + edge.Reverse.LocalPort.LocalOffset,
        _ => null
    };

    // ---------------------------------------------------------------- vertical limit

    private bool VerticalRunsAllowed(LargeRoomNode room) =>
        room.Cells().All(cell => VerticalRun(layout, cell) <= options.MaxConsecutiveVerticalCells);

    /// <summary>Cells the player can climb or fall through in a straight line through this one, across rooms.</summary>
    public static int VerticalRun(MapLayout layout, GridPos cell)
    {
        bool OpenBelow(GridPos c) =>
            layout.VerticalLinks.Contains(c) ||
            (layout.Occupancy.TryGetValue(c, out LargeRoomNode? here) &&
             layout.Occupancy.TryGetValue(c + new GridPos(0, 1), out LargeRoomNode? below) && here == below);

        int run = 1;
        for (GridPos c = cell; OpenBelow(c); c += new GridPos(0, 1)) run++;
        for (GridPos c = cell - new GridPos(0, 1); OpenBelow(c); c -= new GridPos(0, 1)) run++;
        return run;
    }

    // ---------------------------------------------------------------- goal, route and shortcuts

    /// <summary>Recomputes depths, the goal and the shortest route to it.</summary>
    private void RefreshRoute()
    {
        var arrivedBy = new Dictionary<LargeRoomNode, LargeRoomEdge?> { [layout.Start] = null };
        var queue = new Queue<LargeRoomNode>([layout.Start]);
        layout.Start.Depth = 0;
        while (queue.TryDequeue(out LargeRoomNode? room))
            foreach (LargeRoomEdge edge in room.Edges)
                if (arrivedBy.TryAdd(edge.To, edge))
                {
                    edge.To.Depth = room.Depth + 1;
                    queue.Enqueue(edge.To);
                }

        foreach (LargeRoomNode room in layout.Rooms) room.IsGoal = false;
        layout.Goal = PickGoal();
        layout.Goal.IsGoal = true;

        layout.CriticalPath = [];
        for (LargeRoomEdge? edge = arrivedBy[layout.Goal]; edge != null; edge = arrivedBy[edge.From]) layout.CriticalPath.Add(edge);
        layout.CriticalPath.Reverse();
    }

    private LargeRoomNode PickGoal()
    {
        LargeRoomNode? Deepest(Func<LargeRoomNode, bool> suits) =>
            layout.Rooms.Where(r => !r.IsStart && suits(r)).MaxBy(r => r.Depth);
        int lastZone = zones.Count - 1;
        return Deepest(r => r.Template.IsBoss && r.ZoneIndex == lastZone)
            ?? Deepest(r => IsArenaSize(r.Template) && r.ZoneIndex == lastZone)
            ?? Deepest(r => IsArenaSize(r.Template))
            ?? Deepest(r => r.Template.IsMultiScreen)
            ?? Deepest(_ => true)!;
    }

    /// <summary>
    /// Joins a few neighbouring rooms that are far apart by route. A loop can lead around a gate, so one is kept only
    /// while the critical path still has plenty of passages that cannot be bypassed.
    /// </summary>
    private void AddShortcuts()
    {
        List<(LargeRoomNode Room, DoorPort Port, LargeRoomNode Other, DoorPort OtherPort)> pairs = [];
        foreach (LargeRoomNode room in layout.Rooms)
            foreach (var (port, mask) in room.Template.Openings)
            {
                if (port.Side is not (Side.Right or Side.Down) || room.ConnectedPorts.Contains(port)) continue;
                if (!layout.Occupancy.TryGetValue(room.CellBeyond(port), out LargeRoomNode? other) || other == room) continue;
                GridPos local = room.CellBeyond(port) - other.Origin;
                var otherPort = new DoorPort(local.X, local.Y, port.Side.Opposite());
                if (!other.ConnectedPorts.Contains(otherPort) && other.Template.Openings.TryGetValue(otherPort, out ulong otherMask) &&
                    TemplateScanner.HasDoorRun(mask & otherMask))
                    pairs.Add((room, port, other, otherPort));
            }
        Shuffle(pairs);

        int wanted = Math.Max(1, options.TargetRoomCount / 20);
        int chokePointsNeeded = options.Flags.Count * 2;
        foreach (var (room, port, other, otherPort) in pairs)
        {
            if (layout.ShortcutCount >= wanted) break;
            if (room.IsGoal || other.IsGoal || Math.Abs(room.Depth - other.Depth) < MinShortcutDepthGap) continue;
            if (room.Edges.Any(e => e.To == other)) continue;

            LargeRoomEdge edge = Connect(room, port, other, otherPort, isShortcut: true);
            RefreshRoute();
            if (VerticalRunsAllowed(room) && ChokePoints().Count >= chokePointsNeeded) layout.ShortcutCount++;
            else
            {
                Disconnect(edge);
                RefreshRoute();
            }
        }
    }

    /// <summary>Positions along the critical path whose passage is the only way on to the goal.</summary>
    private List<int> ChokePoints() =>
        Enumerable.Range(0, layout.CriticalPath.Count)
                  .Where(i => !ReachableWithout(layout.CriticalPath[i]).Contains(layout.Goal))
                  .ToList();

    private HashSet<LargeRoomNode> ReachableWithout(LargeRoomEdge closed) =>
        Reachable(layout, e => e != closed && e.Reverse != closed);

    private static HashSet<LargeRoomNode> Reachable(MapLayout layout, Func<LargeRoomEdge, bool> passable)
    {
        var seen = new HashSet<LargeRoomNode> { layout.Start };
        var queue = new Queue<LargeRoomNode>([layout.Start]);
        while (queue.TryDequeue(out LargeRoomNode? room))
            foreach (LargeRoomEdge edge in room.Edges)
                if (passable(edge) && seen.Add(edge.To)) queue.Enqueue(edge.To);
        return seen;
    }

    // ---------------------------------------------------------------- locks and keys

    private string? AssignLocks()
    {
        List<int> chokePoints = ChokePoints();
        var onPath = new HashSet<LargeRoomNode>(layout.CriticalPath.Select(e => e.To)) { layout.Start };
        var alreadyOpen = new HashSet<LargeRoomNode>();
        int previous = -1;

        for (int k = 0; k < options.Flags.Count; k++)
        {
            double ideal = (k + 1.0) * layout.CriticalPath.Count / (options.Flags.Count + 1);
            int gatesAfter = options.Flags.Count - 1 - k;
            bool placed = false;
            foreach (int i in chokePoints.Where(i => i > previous && chokePoints.Count(c => c > i) >= gatesAfter)
                                         .OrderBy(i => Math.Abs(i - ideal)))
            {
                LargeRoomEdge gate = layout.CriticalPath[i];
                HashSet<LargeRoomNode> before = ReachableWithout(gate);
                LargeRoomNode? keyRoom = PickKeyRoom(before, alreadyOpen, onPath, gate.From.ZoneIndex);
                if (keyRoom == null) continue;

                gate.RequiredFlag = options.Flags[k];
                keyRoom.GrantedFlag = options.Flags[k];
                alreadyOpen = before;
                previous = i;
                placed = true;
                break;
            }
            if (!placed) return "no side room free for a key before one of the gates (use more rooms or fewer flags)";
        }
        return null;
    }

    /// <summary>
    /// A side room on the near side of the gate. Best is one the previous gate opened, then one no zone further on than the
    /// gate, then a dead end.
    /// </summary>
    private LargeRoomNode? PickKeyRoom(HashSet<LargeRoomNode> before, HashSet<LargeRoomNode> alreadyOpen, HashSet<LargeRoomNode> onPath, int gateZone)
    {
        List<LargeRoomNode> free = layout.Rooms.Where(r => before.Contains(r) && !onPath.Contains(r) && r.GrantedFlag == null).ToList();
        if (Strict) free.RemoveAll(alreadyOpen.Contains);   // every gate must lead to the next key
        if (free.Count == 0) return null;
        int Rank(LargeRoomNode r) => (alreadyOpen.Contains(r) ? 4 : 0) + (r.ZoneIndex > gateZone ? 2 : 0) + (r.Edges.Count == 1 ? 0 : 1);
        int best = free.Min(Rank);
        return Pick(free.Where(r => Rank(r) == best).ToList());
    }

    /// <summary>
    /// Plays the map: explores what the held flags allow, collects the flags found, and repeats until nothing new opens.
    /// The map is valid when that reaches every room, no gate can be walked around, and the shaft rules hold.
    /// </summary>
    public static bool ValidateReachability(MapLayout layout, SolverOptions options, out string reason)
    {
        HashSet<LargeRoomNode> Play(string? withoutFlag)
        {
            var held = new HashSet<string>();
            while (true)
            {
                HashSet<LargeRoomNode> seen = Reachable(layout, e => e.BlockingFlag == null || held.Contains(e.BlockingFlag));
                int before = held.Count;
                foreach (LargeRoomNode room in seen)
                    if (room.GrantedFlag != null && room.GrantedFlag != withoutFlag) held.Add(room.GrantedFlag);
                if (held.Count == before) return seen;
            }
        }

        HashSet<LargeRoomNode> reached = Play(null);
        reason =
            !reached.Contains(layout.Goal) ? "the goal cannot be reached"
            : reached.Count != layout.Rooms.Count ? "some rooms cannot be reached"
            : options.Flags.Any(flag => Play(flag).Contains(layout.Goal)) ? "a gate can be bypassed"
            : layout.Occupancy.Keys.Any(c => VerticalRun(layout, c) > options.MaxConsecutiveVerticalCells) ? "a vertical drop is too long"
            : layout.Rooms.Any(r => r.Template.IsShaft && !r.ConnectedPorts.Any(p => p.Side.IsHorizontal() && p != r.EntryPort)) ? "a shaft has no side branch"
            : "";
        return reason.Length == 0;
    }

    // ---------------------------------------------------------------- random helpers

    private T Pick<T>(List<T> items) => items[rng.Next(items.Count)];

    private void Shuffle<T>(List<T> items)
    {
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }
}
