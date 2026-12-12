using System.Text.Json.Nodes;

namespace CELMapViewer.Agent;

/// <summary>
/// Metroidvania progression tags for a map, kept beside it as <c>&lt;map&gt;.progression.json</c>:
/// items (abilities, keys, anything the player picks up in a room) and gates (room openings that need items to cross).
/// </summary>
public sealed class ProgressionSpec
{
    public sealed record Item(string Name, string Room, string? Note);

    /// <summary>
    /// A gate on a room's openings. <see cref="Side"/> null = every opening of the room. <see cref="At"/> = a cell along that side
    /// (picks one opening when a side has several). <see cref="Dir"/>: both, in (only entering the room through it) or out (only leaving).
    /// </summary>
    public sealed record Gate(string Room, string? Side, int? At, List<string> Needs, string Dir, string? Note);

    public readonly List<Item> Items = new();
    public readonly List<Gate> Gates = new();
    /// <summary>Rooms that count as finishing the map; empty = rooms with an end marker (heart, golden berry, cassette, boss).</summary>
    public readonly List<string> Goals = new();

    public static ProgressionSpec FromJson(JsonObject? o)
    {
        var s = new ProgressionSpec();
        if (o == null) return s;
        foreach (var n in o["items"] as JsonArray ?? new JsonArray())
            if (n is JsonObject i && i["name"]?.ToString() is { Length: > 0 } name && i["room"]?.ToString() is { Length: > 0 } room)
                s.Items.Add(new Item(name, room, i["note"]?.ToString()));
        foreach (var n in o["gates"] as JsonArray ?? new JsonArray())
            if (n is JsonObject g && g["room"]?.ToString() is { Length: > 0 } room)
            {
                // an int when the tags come straight from ToJson, a number token when they come from a file
                int? at = g["at"] is not JsonValue v ? null : v.TryGetValue(out int cell) ? cell : v.TryGetValue(out double d) ? (int)d : null;
                s.Gates.Add(new Gate(room, g["side"]?.ToString(), at, ParseNeeds(g["needs"]), g["dir"]?.ToString() ?? "both", g["note"]?.ToString()));
            }
        foreach (var n in o["goals"] as JsonArray ?? new JsonArray())
            if (n?.ToString() is { Length: > 0 } goal) s.Goals.Add(goal);
        return s;
    }

    public JsonObject ToJson()
    {
        var items = new JsonArray();
        foreach (var i in Items)
        {
            var o = new JsonObject { ["name"] = i.Name, ["room"] = i.Room };
            if (i.Note != null) o["note"] = i.Note;
            items.Add(o);
        }
        var gates = new JsonArray();
        foreach (var g in Gates)
        {
            var o = new JsonObject { ["room"] = g.Room };
            if (g.Side != null) o["side"] = g.Side;
            if (g.At != null) o["at"] = g.At;
            o["needs"] = new JsonArray(g.Needs.Select(x => (JsonNode)x).ToArray());
            if (g.Dir != "both") o["dir"] = g.Dir;
            if (g.Note != null) o["note"] = g.Note;
            gates.Add(o);
        }
        return new JsonObject { ["items"] = items, ["gates"] = gates, ["goals"] = new JsonArray(Goals.Select(x => (JsonNode)x).ToArray()) };
    }

    /// <summary>needs as a JSON array of tokens, or one string split on commas.</summary>
    public static List<string> ParseNeeds(JsonNode? n) => n switch
    {
        JsonArray a => a.Select(x => x?.ToString().Trim() ?? "").Where(x => x.Length > 0).ToList(),
        null => new List<string>(),
        _ => n.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
    };
}

/// <summary>
/// Where progression tags live: <c>&lt;map&gt;.progression.json</c> beside the map, or memory while the map has no path.
/// Shared by the editor and the agent tool; <see cref="Changed"/> fires after every save (on the saving thread).
/// </summary>
public static class ProgressionStore
{
    private static readonly object Gate = new();
    private static ProgressionSpec? _memory;
    public static event Action? Changed;

    public static string? PathFor(string? mapPath) => mapPath != null ? mapPath + ".progression.json" : null;

    public static ProgressionSpec Load(string? mapPath)
    {
        lock (Gate)
        {
            string? path = PathFor(mapPath);
            if (path == null || !File.Exists(path)) return path == null ? _memory ??= new ProgressionSpec() : new ProgressionSpec();
            try { return ProgressionSpec.FromJson(JsonNode.Parse(File.ReadAllText(path)) as JsonObject); }
            catch (System.Text.Json.JsonException ex) { throw new InvalidDataException($"{path} is not valid JSON: {ex.Message}", ex); }
        }
    }

    public static void Save(string? mapPath, ProgressionSpec spec)
    {
        lock (Gate)
        {
            string? path = PathFor(mapPath);
            if (path == null) _memory = spec;
            else if (spec.Items.Count == 0 && spec.Gates.Count == 0 && spec.Goals.Count == 0) { if (File.Exists(path)) File.Delete(path); }
            else File.WriteAllText(path, spec.ToJson().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        Changed?.Invoke();
    }

    // Undo snapshots of the map that also hold its tags, for edits that change both (the metroidvania generator).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BinElement, JsonObject> Snapshots = new();

    /// <summary>Keeps the current tags with <paramref name="undoRoot"/>, an undo snapshot of the map.</summary>
    public static void Snapshot(BinElement undoRoot, string? mapPath) => Snapshots.AddOrUpdate(undoRoot, Load(mapPath).ToJson());

    /// <summary>
    /// After undo or redo made <paramref name="root"/> the map again: brings back the tags kept with it, if any, after keeping
    /// the current ones with <paramref name="left"/>, the snapshot of the state that was left.
    /// </summary>
    public static void Restore(BinElement root, BinElement? left, string? mapPath)
    {
        if (!Snapshots.TryGetValue(root, out var tags)) return;
        if (left != null) Snapshot(left, mapPath);
        Snapshots.Remove(root);
        Save(mapPath, ProgressionSpec.FromJson(tags));
    }

    /// <summary>Load, change, save in one step.</summary>
    public static ProgressionSpec Update(string? mapPath, Action<ProgressionSpec> change)
    {
        lock (Gate)
        {
            var spec = Load(mapPath);
            change(spec);
            Save(mapPath, spec);
            return spec;
        }
    }
}

/// <summary>
/// Metroidvania progression check: which rooms and items the player can reach with what they have, in "spheres" (sphere 0 = no
/// items; sphere k = what the items of spheres before it open), items and goals that can never be reached, gates that need
/// something nothing gives, and places where the player can get stranded: reached with the items of that moment, but with no way
/// on to a goal (or back to the start) from there.
///
/// Requirement tokens: an item name (all of a gate's tokens are needed), "a|b" for either, "name>=N" for a count, "never" for a
/// gate that can't be crossed (a one-way door with dir=in or out). Items found automatically when <c>auto</c> is on:
/// "flag:NAME" in rooms that set the flag, "heart" per crystal heart, "key" per key, "cassette" per cassette.
/// </summary>
public static class Progression
{
    public sealed class Node
    {
        public required Room Room;
        /// <summary>The opening the player came in through (null = the start spawn).</summary>
        public MapGraph.Opening? Entry;
        public string Key => Room.Name + "|" + (Entry == null ? "spawn" : Entry.Exit.Label);
        public string Label => Entry == null ? $"{Room.Name} (spawn)" : $"{Room.Name} via {Entry.Exit.Label}";
    }

    public sealed class Result
    {
        public MapGraph.Result Graph = null!;
        public Room? Start;
        public readonly List<Room> Goals = new();
        public bool GoalsFromMarkers;
        public readonly List<(int Sphere, List<string> Gained, List<Room> Rooms)> Spheres = new();
        public readonly Dictionary<Room, int> RoomSphere = new();
        public readonly List<(string Item, string Room, string Why)> Unreachable = new();
        public readonly List<string> Issues = new();
        public readonly List<string> Stranded = new();
        public readonly List<string> Suggestions = new();
        public readonly List<string> AutoItems = new();
        public bool GoalReached;
        public int StrandChecks;
        /// <summary>For the editor overlay: each gated opening with its gate, every item with its room, rooms where the player strands.</summary>
        public readonly List<(MapGraph.Opening Opening, ProgressionSpec.Gate Gate)> GateMarks = new();
        public readonly List<(string Name, Room Room, bool Auto)> ItemList = new();
        public readonly HashSet<Room> StrandedRooms = new();
        public Dictionary<string, int> FinalInventory = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A class, not a record: two keys in one room are two items.</summary>
    private sealed class ItemAt(string name, Room room, bool auto)
    {
        public readonly string Name = name;
        public readonly Room Room = room;
        public readonly bool Auto = auto;
    }

    /// <param name="movement">Use the movement model inside rooms (which exits each entry reaches); otherwise every opening of a room reaches every other.</param>
    public static Result Analyze(MapBin map, ProgressionSpec spec, bool auto = true, bool movement = false, Tech tech = Tech.Advanced, int strandLimit = 400)
    {
        var res = new Result { Graph = MapGraph.Analyze(map, detailed: false) };
        var g = res.Graph;
        var byName = new Dictionary<string, Room>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in g.Rooms) byName[r.Name] = r;
        Room? RoomOf(string n) => byName.GetValueOrDefault(n.StartsWith("lvl_") ? n[4..] : n);
        res.Start = g.Start;

        // items
        var items = new List<ItemAt>();
        foreach (var i in spec.Items)
        {
            if (RoomOf(i.Room) is { } r) items.Add(new ItemAt(i.Name, r, false));
            else res.Issues.Add($"Item '{i.Name}' is tagged in room '{i.Room}', which does not exist.");
        }
        if (auto)
        {
            foreach (var u in MapSearch.Flags(map).Where(u => u.Sets))
                if (RoomOf(u.Hit.Room.Name) is { } r && !items.Any(x => x.Room == r && x.Name == "flag:" + u.Flag)) items.Add(new ItemAt("flag:" + u.Flag, r, true));
            foreach (var r in g.Rooms)
                foreach (var e in r.EntitiesEl.Children)
                {
                    string n = e.Name.ToLowerInvariant();
                    string? token = n.Contains("heartgem") || n == "blackgem" ? "heart" : n == "key" ? "key" : n == "cassette" ? "cassette" : null;
                    if (token != null) items.Add(new ItemAt(token, r, true));
                }
            res.AutoItems.AddRange(items.Where(i => i.Auto).GroupBy(i => i.Name).Select(x => x.Count() > 1 ? $"{x.Key} x{x.Count()}" : x.Key));
        }

        res.ItemList.AddRange(items.Select(i => (i.Name, i.Room, i.Auto)));

        // gates -> requirements per crossing (opening, direction)
        var outNeeds = new Dictionary<MapGraph.Opening, List<string>>();
        var inNeeds = new Dictionary<MapGraph.Opening, List<string>>();
        foreach (var gate in spec.Gates)
        {
            var r = RoomOf(gate.Room);
            if (r == null) { res.Issues.Add($"Gate in room '{gate.Room}': no such room."); continue; }
            var ops = g.Openings.Where(o => o.Room == r && (gate.Side == null || o.Exit.Side == gate.Side)
                                            && (gate.At == null || (o.Exit.From <= gate.At && gate.At <= o.Exit.To))).ToList();
            if (ops.Count == 0)
            {
                res.Issues.Add($"Gate in {r.Name}{(gate.Side != null ? " " + gate.Side : "")}{(gate.At != null ? " at " + gate.At : "")}: no opening there (openings: " +
                               string.Join(", ", g.Openings.Where(o => o.Room == r).Select(o => o.Exit.Label).DefaultIfEmpty("none")) + ").");
                continue;
            }
            foreach (var o in ops)
            {
                res.GateMarks.Add((o, gate));
                if (gate.Dir is "both" or "out") Append(outNeeds, o, gate.Needs);
                if (gate.Dir is "both" or "in") Append(inNeeds, o, gate.Needs);
            }
        }

        // needs that nothing provides
        var provided = new HashSet<string>(items.Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var gate in spec.Gates)
            foreach (var tok in gate.Needs)
                foreach (var alt in tok.Split('|', StringSplitOptions.TrimEntries))
                {
                    string name = BaseName(alt);
                    if (name.Equals("never", StringComparison.OrdinalIgnoreCase) || provided.Contains(name)) continue;
                    res.Issues.Add($"Gate in {gate.Room}{(gate.Side != null ? " " + gate.Side : "")} needs '{alt}', but no item gives '{name}' (tag one with action=tag_item).");
                }
        var used = new HashSet<string>(spec.Gates.SelectMany(x => x.Needs).SelectMany(t => t.Split('|')).Select(BaseName), StringComparer.OrdinalIgnoreCase);
        foreach (var name in spec.Items.Select(i => i.Name).Distinct(StringComparer.OrdinalIgnoreCase))
            if (!used.Contains(name)) res.Suggestions.Add($"Item '{name}' is never needed by a gate: tag what it opens, or it only matters for completion.");

        // goals
        foreach (var goal in spec.Goals)
            if (RoomOf(goal) is { } r) res.Goals.Add(r);
            else res.Issues.Add($"Goal room '{goal}' does not exist.");
        if (spec.Goals.Count == 0)
        {
            res.GoalsFromMarkers = true;
            res.Goals.AddRange(g.EndMarkers.Select(RoomOf).OfType<Room>());
        }

        // movement inside rooms: which openings each entry reaches
        var exitsCache = new Dictionary<string, List<MapGraph.Opening>>();
        List<MapGraph.Opening> ExitsFrom(Node n)
        {
            if (exitsCache.TryGetValue(n.Key, out var list)) return list;
            var own = g.Openings.Where(o => o.Room == n.Room && o.Status == "connected").ToList();
            if (movement)
            {
                var an = g.Built[n.Room];
                if (n.Entry == null && an.Spawn == null) list = own;
                else
                {
                    an.Run(tech, n.Entry?.Cells.ToList());
                    list = own.Where(o => an.Exits.FirstOrDefault(e => e.Side == o.Exit.Side && e.From == o.Exit.From) is { Reached: true }).ToList();
                }
            }
            else list = own;
            return exitsCache[n.Key] = list;
        }

        var nodes = new Dictionary<string, Node>();
        Node NodeFor(Room r, MapGraph.Opening? entry)
        {
            var n = new Node { Room = r, Entry = entry };
            return nodes.TryGetValue(n.Key, out var old) ? old : nodes[n.Key] = n;
        }

        // reach: every node the player gets to from `from` holding `inv`
        HashSet<Node> Reach(IEnumerable<Node> from, Dictionary<string, int> inv)
        {
            var seen = new HashSet<Node>(from);
            var q = new Queue<Node>(seen);
            while (q.Count > 0)
            {
                var n = q.Dequeue();
                foreach (var o in ExitsFrom(n))
                {
                    if (!Meets(outNeeds.GetValueOrDefault(o), inv) || !Meets(inNeeds.GetValueOrDefault(o.Partner!), inv)) continue;
                    var next = NodeFor(o.Neighbor!, o.Partner);
                    if (seen.Add(next)) q.Enqueue(next);
                }
            }
            return seen;
        }

        // spheres: reach, pick up everything in reached rooms, repeat
        (HashSet<Node> Reached, Dictionary<string, int> Inv) Fixpoint(IEnumerable<Node> from, Dictionary<string, int> inv0, List<ItemAt> taken0,
                                                                          Action<int, List<string>, HashSet<Node>, Dictionary<string, int>>? onSphere)
        {
            var inv = new Dictionary<string, int>(inv0, StringComparer.OrdinalIgnoreCase);
            var taken = new HashSet<ItemAt>(taken0);
            var gained = new List<string>();
            for (int sphere = 0; ; sphere++)
            {
                var reached = Reach(from, inv);
                onSphere?.Invoke(sphere, gained, reached, new Dictionary<string, int>(inv, StringComparer.OrdinalIgnoreCase));
                var rooms = reached.Select(n => n.Room).ToHashSet();
                gained = new List<string>();
                foreach (var it in items)
                    if (rooms.Contains(it.Room) && taken.Add(it))
                    {
                        inv[it.Name] = inv.GetValueOrDefault(it.Name) + 1;
                        gained.Add(it.Name);
                    }
                if (gained.Count == 0) return (reached, inv);
                from = reached; // anything reached stays reachable: items are never lost
            }
        }

        if (res.Start == null)
        {
            res.Issues.Add("No room has a player spawn, so progression has no start.");
            return res;
        }
        var startNode = NodeFor(res.Start, null);
        var firstReach = new Dictionary<Node, (int Sphere, Dictionary<string, int> Inv)>();
        var final = Fixpoint(new[] { startNode }, new(), new(), (sphere, gained, reached, inv) =>
        {
            var newRooms = new List<Room>();
            foreach (var n in reached)
            {
                if (!firstReach.ContainsKey(n)) firstReach[n] = (sphere, inv);
                if (res.RoomSphere.TryAdd(n.Room, sphere)) newRooms.Add(n.Room);
            }
            res.Spheres.Add((sphere, gained.Distinct().ToList(), newRooms));
        });
        var finalRooms = final.Reached.Select(n => n.Room).ToHashSet();
        res.FinalInventory = final.Inv;

        foreach (var it in items.Where(i => !finalRooms.Contains(i.Room)))
            res.Unreachable.Add((it.Name, it.Room.Name, WhyUnreached(it.Room, g, outNeeds, inNeeds, finalRooms, final.Inv)));
        foreach (var r in g.Rooms.Where(r => !finalRooms.Contains(r)))
            res.Issues.Add($"{r.Name}: never reached with every item ({WhyUnreached(r, g, outNeeds, inNeeds, finalRooms, final.Inv)}).");
        res.GoalReached = res.Goals.Count > 0 && res.Goals.All(finalRooms.Contains);
        foreach (var goal in res.Goals.Where(x => !finalRooms.Contains(x)))
            res.Issues.Add($"Goal {goal.Name} can't be reached even with every item.");
        if (res.Goals.Count == 0) res.Issues.Add("No goal: tag one with action=set_goals, or place a crystal heart / golden berry / cassette / boss. Stranding is checked against getting back to the start.");

        // stranding: from each node, with the items of the moment it was first reached, can the player still finish?
        // against the goal when the goal can be reached at all; otherwise every place would strand, so against getting back to the start
        bool toGoal = res.GoalReached;
        bool CanFinish(HashSet<Room> rooms) => toGoal ? res.Goals.All(rooms.Contains) : rooms.Contains(res.Start);
        var takenAt = new Dictionary<Node, List<ItemAt>>();
        foreach (var (node, (sphere, inv)) in firstReach.OrderBy(kv => kv.Value.Sphere).ThenBy(kv => kv.Key.Key, StringComparer.Ordinal))
        {
            if (res.StrandChecks >= strandLimit) { res.Issues.Add($"Stranding check stopped after {strandLimit} places (raise strand_limit)."); break; }
            res.StrandChecks++;
            // items already taken at that point: everything in rooms of earlier spheres
            var taken = items.Where(i => res.RoomSphere.TryGetValue(i.Room, out int s) && s < sphere).ToList();
            var (reached, _) = Fixpoint(new[] { node }, inv, taken, null);
            if (!CanFinish(reached.Select(n => n.Room).ToHashSet()))
            {
                string have = inv.Count == 0 ? "no items" : string.Join(", ", inv.Select(kv => kv.Value > 1 ? $"{kv.Key} x{kv.Value}" : kv.Key));
                res.StrandedRooms.Add(node.Room);
                res.Stranded.Add($"{node.Label} with {have}: no way on to {(toGoal ? "the goal" : "back to the start")} from here.");
            }
        }

        // flag readers that look like gates but aren't tagged
        var taggedFlags = new HashSet<string>(spec.Gates.SelectMany(x => x.Needs).Where(t => t.StartsWith("flag:", StringComparison.OrdinalIgnoreCase)).Select(t => t[5..]), StringComparer.OrdinalIgnoreCase);
        foreach (var grp in MapSearch.Flags(map).Where(u => !u.Sets && u.Hit.El != null && !u.Hit.Name.Contains("trigger", StringComparison.OrdinalIgnoreCase))
                     .GroupBy(u => (u.Flag, Room: u.Hit.Room.Name)).Take(12))
            if (!taggedFlags.Contains(grp.Key.Flag))
                res.Suggestions.Add($"{grp.Key.Room}: {string.Join(", ", grp.Select(u => u.Hit.Name).Distinct())} reads flag '{grp.Key.Flag}'. If it blocks a way through, tag that opening with needs flag:{grp.Key.Flag}.");
        return res;
    }

    private static void Append(Dictionary<MapGraph.Opening, List<string>> d, MapGraph.Opening o, List<string> needs)
    {
        if (!d.TryGetValue(o, out var l)) d[o] = l = new List<string>();
        l.AddRange(needs);
    }

    private static string BaseName(string token)
    {
        int ge = token.IndexOf(">=", StringComparison.Ordinal);
        return (ge >= 0 ? token[..ge] : token).Trim();
    }

    /// <summary>All tokens met (a token is "a|b|c" alternatives; each may be "name>=N").</summary>
    public static bool Meets(List<string>? needs, IReadOnlyDictionary<string, int> inv)
    {
        if (needs == null) return true;
        foreach (var tok in needs)
        {
            bool any = false;
            foreach (var alt in tok.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (alt.Equals("never", StringComparison.OrdinalIgnoreCase)) continue;
                int want = 1;
                int ge = alt.IndexOf(">=", StringComparison.Ordinal);
                if (ge >= 0 && int.TryParse(alt[(ge + 2)..].Trim(), out int n)) want = n;
                if (inv.GetValueOrDefault(BaseName(alt)) >= want) { any = true; break; }
            }
            if (!any) return false;
        }
        return true;
    }

    private static string WhyUnreached(Room r, MapGraph.Result g, Dictionary<MapGraph.Opening, List<string>> outNeeds,
                                       Dictionary<MapGraph.Opening, List<string>> inNeeds, HashSet<Room> reached, Dictionary<string, int> inv)
    {
        var ways = g.Openings.Where(o => o.Room == r && o.Status == "connected").ToList();
        if (ways.Count == 0) return "no connected opening";
        var locked = new List<string>();
        foreach (var o in ways)
        {
            var needs = (inNeeds.GetValueOrDefault(o) ?? new()).Concat(outNeeds.GetValueOrDefault(o.Partner!) ?? new()).ToList();
            if (needs.Count > 0 && !Meets(needs, inv)) locked.Add($"{o.Exit.Label} from {o.Neighbor!.Name} needs {string.Join(" + ", needs)}");
        }
        if (locked.Count > 0) return "locked: " + string.Join("; ", locked);
        return ways.Any(o => reached.Contains(o.Neighbor!)) ? "neighbours are reached but no exit of theirs leads in (movement or a one-way gate)" : "only joined to rooms that are not reached either";
    }

    public static JsonObject ToJson(Result res, bool listRooms)
    {
        string Names(IEnumerable<Room> rooms, int max = 30)
        {
            var l = rooms.Select(r => r.Name).ToList();
            return l.Count <= max ? string.Join(", ", l) : string.Join(", ", l.Take(max)) + $" (+{l.Count - max} more)";
        }
        var spheres = new JsonArray();
        foreach (var (s, gained, rooms) in res.Spheres.Where(x => x.Rooms.Count > 0 || x.Gained.Count > 0))
        {
            var o = new JsonObject { ["sphere"] = s };
            if (gained.Count > 0) o["opened_by"] = string.Join(", ", gained);
            o["new_rooms"] = rooms.Count;
            if (listRooms) o["rooms"] = Names(rooms);
            spheres.Add(o);
        }
        int total = res.Graph.Rooms.Count;
        var o2 = new JsonObject
        {
            ["start_room"] = res.Start?.Name,
            ["goals"] = res.Goals.Count == 0 ? "none" : Names(res.Goals) + (res.GoalsFromMarkers ? " (end markers)" : ""),
            ["completable"] = res.Goals.Count == 0 ? null : res.GoalReached,
            ["rooms_reached"] = $"{res.RoomSphere.Count}/{total}",
            ["spheres"] = spheres,
        };
        if (res.AutoItems.Count > 0) o2["auto_items"] = string.Join(", ", res.AutoItems);
        if (res.Unreachable.Count > 0) o2["unreachable_items"] = new JsonArray(res.Unreachable.Take(40).Select(u => (JsonNode)$"{u.Item} in {u.Room}: {u.Why}").ToArray());
        if (res.Stranded.Count > 0) o2["stranded"] = new JsonArray(res.Stranded.Take(30).Select(x => (JsonNode)x).ToArray());
        if (res.Issues.Count > 0) o2["issues"] = new JsonArray(res.Issues.Take(60).Select(x => (JsonNode)x).ToArray());
        if (res.Suggestions.Count > 0) o2["suggestions"] = new JsonArray(res.Suggestions.Take(15).Select(x => (JsonNode)x).ToArray());
        return o2;
    }
}
