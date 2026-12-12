using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Celeste;

namespace MetroidvaniaTopoGen;

/// <summary>Turns a solved layout into a Celeste map made of copies of the donor rooms.</summary>
public sealed class TopoLargeMapExporter(BinaryPacker.Element donorRoot)
{
    private const string FlagTriggerName = "everest/flagTrigger";
    private const string FlagGateName = "MaxHelpingHand/FlagSwitchGate";
    private const char SealTile = '1';
    private const int GateThickness = 16;

    private readonly ExportReport report = new();
    private int nextId = 1;

    public ExportReport Export(MapLayout layout, string outputPath, string package)
    {
        foreach (LargeRoomNode room in layout.Rooms) report.RoomNames[room] = RoomName(room);
        LargeRoomNode beforeGoal = layout.CriticalPath[^1].From;

        // Everest numbers checkpoints, and the berries after them, in room order: write the rooms in the order they are met.
        var levels = new BinaryPacker.Element { Name = "levels", Attributes = [], Children = [] };
        foreach (LargeRoomNode room in layout.Rooms.OrderBy(r => r.ZoneIndex).ThenBy(r => r.Depth))
            levels.Children.Add(BuildRoom(room, isCheckpoint: !room.IsStart && !room.IsGoal && (room.IsZoneEntry || room == beforeGoal)));

        var root = new BinaryPacker.Element { Name = donorRoot.Name, Attributes = CopyAttributes(donorRoot), Children = [levels] };
        root.Children.Add(new BinaryPacker.Element { Name = "Filler", Attributes = [], Children = [] });
        foreach (BinaryPacker.Element child in donorRoot.Children.Where(c => c.Name is not ("levels" or "Filler")))
            root.Children.Add(Clone(child));
        if (root.Children.Find(c => c.Name == "Style") is { } style) RetargetBackdrops(style, layout);
        else root.Children.Add(new BinaryPacker.Element { Name = "Style", Attributes = [], Children = [] });
        if (root.Children.Find(c => c.Name == "meta") is { } meta) RetargetStartLevel(meta, report.RoomNames[layout.Start]);

        BinaryMapWriter.Write(root, outputPath, package);
        return report;
    }

    private static string RoomName(LargeRoomNode room)
    {
        string role = room.IsStart ? "start"
            : room.IsGoal ? "goal"
            : room.GrantedFlag != null ? "key"
            : room.Template.IsBoss ? "boss"
            : room.Template.IsShaft ? "shaft"
            : room.Edges.Count == 1 ? "deadend"
            : room.Template is { CellsWide: > 1, CellsHigh: > 1 } ? "arena"
            : room.Template.CellsWide > 1 ? "corridor"
            : room.Edges.Count > 2 ? "hub"
            : "room";
        return $"{room.Origin.X}_{room.Origin.Y}_{room.ZoneTag}_{role}";
    }

    // ---------------------------------------------------------------- rooms

    private BinaryPacker.Element BuildRoom(LargeRoomNode room, bool isCheckpoint)
    {
        RoomTemplate template = room.Template;
        BinaryPacker.Element level = Clone(template.Element);
        level.Attributes["name"] = "lvl_" + report.RoomNames[room];
        level.Attributes["x"] = room.Origin.X * Grid.CellWidth;
        level.Attributes["y"] = room.Origin.Y * Grid.CellHeight;
        level.Attributes["width"] = template.CellsWide * Grid.CellWidth;
        level.Attributes["height"] = template.CellsHigh * Grid.CellHeight;

        var tiles = new TileGrid(TemplateScanner.SolidsText(level), template.CellsWide * Grid.CellTilesWide, template.CellsHigh * Grid.CellTilesHigh);
        foreach (DoorPort port in template.Ports.Where(p => !room.ConnectedPorts.Contains(p)))
            foreach (var (_, x, y) in tiles.EdgeSlice(port)) tiles[x, y] = SealTile;
        foreach (DoorPort gap in template.NarrowGaps)
            foreach (var (_, x, y) in tiles.EdgeSlice(gap))
                if (tiles.IsAir(x, y)) tiles[x, y] = SealTile;
        Child(level, "solids").Attributes["innerText"] = tiles.ToString();

        List<BinaryPacker.Element> entities = Child(level, "entities").Children;
        List<BinaryPacker.Element> triggers = Child(level, "triggers").Children;

        foreach (LargeRoomEdge edge in room.Edges.Where(e => e.RequiredFlag != null)) AddGate(room, edge, tiles, entities);

        var space = new OpenSpace(room, tiles, entities);
        EnsureSpawn(room, tiles, entities, space);
        if (room.GrantedFlag != null) AddKey(room, tiles, triggers);
        if (isCheckpoint) AddCheckpoint(room, entities, space);
        if (template.IsShaft) AddRefills(room, tiles, entities, space);
        if (room.Edges.Count == 1 && !room.IsStart && !room.IsGoal && room.GrantedFlag == null) AddStrawberry(room, tiles, entities, space);

        foreach (BinaryPacker.Element item in entities.Concat(triggers)) item.Attributes["id"] = nextId++;
        return level;
    }

    private PlacedItem Placed(string what, LargeRoomNode room, int x, int y) =>
        new(what, report.RoomNames[room], room.Origin.X * Grid.CellWidth + x, room.Origin.Y * Grid.CellHeight + y, x, y);

    /// <summary>
    /// The trigger is centred in the room and reaches to one tile from its edges: it is invisible in game, and the solver
    /// counts on the flag being set by anyone who enters.
    /// </summary>
    private void AddKey(LargeRoomNode room, TileGrid tiles, List<BinaryPacker.Element> triggers)
    {
        int width = tiles.Width * Grid.TileSize, height = tiles.Height * Grid.TileSize;
        triggers.Add(Item(FlagTriggerName,
            ("x", Grid.TileSize), ("y", Grid.TileSize), ("width", width - 2 * Grid.TileSize), ("height", height - 2 * Grid.TileSize),
            ("flag", room.GrantedFlag!), ("state", true), ("mode", "OnPlayerEnter"), ("only_once", true), ("death_count", -1)));
        report.Keys.Add(Placed(room.GrantedFlag!, room, width / 2, height / 2));
    }

    /// <summary>Fills the doorway with a gate that slides along the wall, towards the side with the most wall to hide in.</summary>
    private void AddGate(LargeRoomNode room, LargeRoomEdge edge, TileGrid tiles, List<BinaryPacker.Element> entities)
    {
        const int thick = GateThickness / Grid.TileSize;
        DoorPort port = edge.LocalPort;
        bool upright = port.Side.IsHorizontal();
        List<(int Index, int X, int Y)> gap = tiles.EdgeSlice(port).Where(t => tiles.IsAir(t.X, t.Y)).ToList();
        int span = gap[^1].Index - gap[0].Index + 1;
        int tileX = gap[0].X - (port.Side == Side.Right ? thick - 1 : 0);
        int tileY = gap[0].Y - (port.Side == Side.Down ? thick - 1 : 0);

        int Cost(int shift)
        {
            int cost = 0;
            for (int along = 0; along < span; along++)
                for (int across = 0; across < thick; across++)
                {
                    int x = tileX + (upright ? across : along + shift), y = tileY + (upright ? along + shift : across);
                    if (!tiles.IsAir(x, y)) continue;
                    bool onEdge = x == 0 || y == 0 || x == tiles.Width - 1 || y == tiles.Height - 1;
                    cost += onEdge ? 100 : 1;   // air on the edge is another doorway: do not park the gate across it
                }
            return cost;
        }
        int slide = (Cost(-span) <= Cost(span) ? -span : span) * Grid.TileSize;

        int px = tileX * Grid.TileSize, py = tileY * Grid.TileSize, length = span * Grid.TileSize;
        BinaryPacker.Element gate = Item(FlagGateName,
            ("x", px), ("y", py), ("width", upright ? GateThickness : length), ("height", upright ? length : GateThickness),
            ("flag", edge.RequiredFlag!), ("persistent", true), ("sprite", "block"), ("icon", "vanilla"),
            ("inactiveColor", "5FCDE4"), ("activeColor", "FFFFFF"), ("finishColor", "F141DF"),
            ("shakeTime", 0.5f), ("moveTime", 1.8f), ("moveEased", true), ("allowReturn", false),
            ("moveSound", "event:/game/general/touchswitch_gate_open"), ("finishedSound", "event:/game/general/touchswitch_gate_finish"),
            ("smoke", true), ("surfaceIndex", 8), ("particles", true), ("speedMode", false), ("moveSpeed", 60f), ("moveImmediately", false));
        gate.Children.Add(Item("node", ("x", px + (upright ? 0 : slide)), ("y", py + (upright ? slide : 0))));
        entities.Add(gate);
        report.Gates.Add(Placed(edge.RequiredFlag!, room, px, py));
    }

    /// <summary>The game cannot load a room without a spawn point, and one inside a sealed wall or a gate kills the player.</summary>
    private void EnsureSpawn(LargeRoomNode room, TileGrid tiles, List<BinaryPacker.Element> entities, OpenSpace space)
    {
        List<BinaryPacker.Element> gates = entities.Where(e => e.Name == FlagGateName).ToList();
        entities.RemoveAll(e => e.Name == "player" && IsStuck(e.AttrFloat("x"), e.AttrFloat("y"), tiles, gates));
        if (entities.Any(e => e.Name == "player")) return;

        (int X, int Y) target = (tiles.Width * Grid.TileSize / 2, tiles.Height * Grid.TileSize / 2);
        (int X, int Y)? ground = space.NearestGround(target);
        if (ground == null)
            report.Warnings.Add($"{report.RoomNames[room]}: no ground for a spawn point, so it is in the air. Give '{room.Template.Name}' a floor or a spawn.");
        var (x, y) = ground ?? space.NearestAir(target, int.MaxValue) ?? target;
        entities.Add(Item("player", ("x", x), ("y", y)));
    }

    /// <summary>Whether the player's 8x11 px body, standing at this point, overlaps a solid tile or a closed gate.</summary>
    private static bool IsStuck(float x, float y, TileGrid tiles, List<BinaryPacker.Element> gates)
    {
        float left = x - 4, right = x + 4, top = y - 11;
        if (gates.Any(g => right > g.AttrFloat("x") && left < g.AttrFloat("x") + g.AttrFloat("width") &&
                           y > g.AttrFloat("y") && top < g.AttrFloat("y") + g.AttrFloat("height"))) return true;
        static int Tile(float pixel) => (int)MathF.Floor(pixel / Grid.TileSize);
        for (int ty = Tile(top); ty <= Tile(y - 1); ty++)
            for (int tx = Tile(left); tx <= Tile(right - 1); tx++)
                if (tiles.IsSolid(tx, ty)) return true;
        return false;
    }

    private void AddCheckpoint(LargeRoomNode room, List<BinaryPacker.Element> entities, OpenSpace space)
    {
        if (entities.Any(e => e.Name == "checkpoint")) return;
        BinaryPacker.Element spawn = entities.First(e => e.Name == "player");
        (int X, int Y) near = ((int)spawn.AttrFloat("x"), (int)spawn.AttrFloat("y"));
        var (x, y) = space.NearestGround(near) ?? near;
        entities.Add(Item("checkpoint", ("x", x), ("y", y), ("bg", "")));
        report.Checkpoints.Add(Placed("checkpoint", room, x, y));
    }

    private void AddRefills(LargeRoomNode room, TileGrid tiles, List<BinaryPacker.Element> entities, OpenSpace space)
    {
        for (int seam = 1; seam < room.Template.CellsHigh; seam++)
        {
            int seamY = seam * Grid.CellHeight;
            if (entities.Any(e => e.Name == "refill" && Math.Abs(e.AttrFloat("y") - seamY) <= 64)) continue;
            if (space.NearestAir((tiles.Width * Grid.TileSize / 2, seamY), 12 * Grid.TileSize) is not { } spot)
            {
                report.Warnings.Add($"{report.RoomNames[room]}: no open space for a refill near the seam at y={seamY}.");
                continue;
            }
            entities.Add(Item("refill", ("x", spot.X), ("y", spot.Y), ("twoDash", false), ("oneUse", false)));
            report.Refills.Add(Placed("refill", room, spot.X, spot.Y));
        }
    }

    private void AddStrawberry(LargeRoomNode room, TileGrid tiles, List<BinaryPacker.Element> entities, OpenSpace space)
    {
        if (entities.Any(e => e.Name == "strawberry")) return;
        if (space.NearestAir((tiles.Width * Grid.TileSize / 2, tiles.Height * Grid.TileSize / 2), int.MaxValue) is not { } spot)
        {
            report.Warnings.Add($"{report.RoomNames[room]}: no open space for a strawberry.");
            return;
        }
        entities.Add(Item("strawberry", ("x", spot.X), ("y", spot.Y), ("winged", false), ("moon", false), ("checkpointID", -1), ("order", -1)));
        report.Strawberries.Add(Placed("strawberry", room, spot.X, spot.Y));
    }

    /// <summary>The air the player can get to from the room's open doorways, and free spots in it.</summary>
    private sealed class OpenSpace(LargeRoomNode room, TileGrid tiles, List<BinaryPacker.Element> entities)
    {
        private const int Margin = 12;

        private readonly HashSet<(int X, int Y)> air = tiles.Flood(
            from port in room.ConnectedPorts
            from t in tiles.EdgeSlice(port)
            where (room.Template.Openings[port] >> t.Index & 1) != 0
            select (t.X, t.Y));

        /// <summary>The closest point with air all round it (2x2 tiles) that is clear of every other entity.</summary>
        public (int X, int Y)? NearestAir((int X, int Y) target, int maxDistance) =>
            Nearest(target, maxDistance, from t in air
                                         where air.Contains((t.X - 1, t.Y)) && air.Contains((t.X, t.Y - 1)) && air.Contains((t.X - 1, t.Y - 1))
                                         select (t.X * Grid.TileSize, t.Y * Grid.TileSize));

        /// <summary>The closest place to stand: feet position, with a solid tile underneath and headroom above.</summary>
        public (int X, int Y)? NearestGround((int X, int Y) target) =>
            Nearest(target, int.MaxValue, from t in air
                                          where t.X > 1 && t.X < tiles.Width - 2 && tiles.IsSolid(t.X, t.Y + 1) && air.Contains((t.X, t.Y - 1))
                                          select (t.X * Grid.TileSize + Grid.TileSize / 2, (t.Y + 1) * Grid.TileSize));

        private (int X, int Y)? Nearest((int X, int Y) target, int maxDistance, IEnumerable<(int X, int Y)> spots)
        {
            double Distance((int X, int Y) s) => Math.Sqrt(Math.Pow(s.X - target.X, 2) + Math.Pow(s.Y - target.Y, 2));
            foreach (var spot in spots.Where(s => Distance(s) <= maxDistance).OrderBy(Distance).ThenBy(s => s.Y).ThenBy(s => s.X))
                if (IsClear(spot.X, spot.Y)) return spot;
            return null;
        }

        private bool IsClear(int x, int y) => entities.All(e =>
        {
            if (e.Name == "player") return true;
            float left = e.AttrFloat("x"), top = e.AttrFloat("y");
            float right = left + e.AttrFloat("width"), bottom = top + e.AttrFloat("height");
            return x < left - Margin || x > right + Margin || y < top - Margin || y > bottom + Margin;
        });
    }

    // ---------------------------------------------------------------- references to room names

    /// <summary>Backdrops can be limited to named rooms: point those lists at the copies of the rooms they named.</summary>
    private void RetargetBackdrops(BinaryPacker.Element element, MapLayout layout)
    {
        foreach (string key in new[] { "only", "exclude" })
        {
            if (element.Attributes?.GetValueOrDefault(key) is not string list || list is "" or "*") continue;
            element.Attributes[key] = string.Join(',', list.Split(',').SelectMany(entry =>
            {
                var pattern = new Regex("^" + Regex.Escape(entry.Trim()).Replace("\\*", ".*") + "$");
                List<string> copies = layout.Rooms.Where(r => pattern.IsMatch(r.Template.Name)).Select(r => report.RoomNames[r]).ToList();
                return copies.Count > 0 ? copies : [entry];
            }).Distinct());
        }
        foreach (BinaryPacker.Element child in element.Children ?? []) RetargetBackdrops(child, layout);
    }

    private static void RetargetStartLevel(BinaryPacker.Element element, string startRoom)
    {
        foreach (string key in CopyAttributes(element).Keys.Where(k => k.Equals("StartLevel", StringComparison.OrdinalIgnoreCase)))
            element.Attributes[key] = startRoom;
        foreach (BinaryPacker.Element child in element.Children ?? []) RetargetStartLevel(child, startRoom);
    }

    // ---------------------------------------------------------------- elements

    private static Dictionary<string, object> CopyAttributes(BinaryPacker.Element e) => e.Attributes == null ? [] : new(e.Attributes);

    private static BinaryPacker.Element Clone(BinaryPacker.Element e) => new()
    {
        Name = e.Name,
        Attributes = CopyAttributes(e),
        Children = e.Children?.Select(Clone).ToList() ?? []
    };

    private static BinaryPacker.Element Child(BinaryPacker.Element parent, string name)
    {
        BinaryPacker.Element? child = parent.Children.Find(c => c.Name == name);
        if (child == null) parent.Children.Add(child = new BinaryPacker.Element { Name = name, Attributes = [], Children = [] });
        return child;
    }

    private static BinaryPacker.Element Item(string name, params (string Key, object Value)[] attributes) => new()
    {
        Name = name,
        Attributes = attributes.ToDictionary(a => a.Key, a => a.Value),
        Children = []
    };
}

/// <summary>
/// Writes an element tree with <see cref="BinaryPacker.ToBinary(XmlElement, string)"/>, the packer's only way to write.
/// XML cannot hold names such as <c>everest/flagTrigger</c>, and the packer stores any text that looks like a number or a
/// bool as one (the colour "000000" becomes 0). Both go in as stand-ins, which are swapped back in the finished file's
/// string table; the rest of the file refers to strings by their position there.
/// </summary>
public static class BinaryMapWriter
{
    private const string StandIn = "__topogen_";

    public static void Write(BinaryPacker.Element root, string path, string package)
    {
        var originals = new Dictionary<string, string>();   // stand-in -> text
        var standIns = new Dictionary<string, string>();    // text -> stand-in
        string Hide(string text)
        {
            if (standIns.TryGetValue(text, out string? known)) return known;
            string standIn = StandIn + standIns.Count.ToString("x", CultureInfo.InvariantCulture) + "_";
            originals[standIn] = text;
            return standIns[text] = standIn;
        }

        XmlElement xml = ToXml(new XmlDocument(), root, Hide);

        string full = Path.GetFullPath(path), packed = full + ".packed", finished = full + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        try
        {
            BinaryPacker.ToBinary(xml, packed);
            RestoreStrings(packed, finished, package, originals);
            CelesteMap.Read(finished);   // the game must be able to read it back before it replaces anything
            File.Move(finished, full, overwrite: true);
        }
        finally
        {
            File.Delete(packed);
            File.Delete(finished);
        }
    }

    private static XmlElement ToXml(XmlDocument document, BinaryPacker.Element element, Func<string, string> hide)
    {
        XmlElement xml = document.CreateElement(XmlName(element.Name, hide));
        bool hasChildren = element.Children is { Count: > 0 };
        foreach (var (key, value) in element.Attributes ?? [])
        {
            if (value == null) continue;
            if (key == BinaryPacker.InnerTextAttributeName && !hasChildren)
            {
                string text = value.ToString()!;
                if (element.Name is "solids" or "bg" && RunLengthEncoding.Encode(text).Length > short.MaxValue)
                    throw new InvalidDataException($"A room's '{element.Name}' tiles are too detailed for the map format.");
                xml.InnerText = text;
            }
            else xml.SetAttribute(XmlName(key, hide), ValueText(value, hide));
        }
        foreach (BinaryPacker.Element child in element.Children ?? []) xml.AppendChild(ToXml(document, child, hide));
        return xml;
    }

    private static string XmlName(string name, Func<string, string> hide) =>
        name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? name
            : hide(name);

    private static string ValueText(object value, Func<string, string> hide) => value switch
    {
        bool b => b ? "true" : "false",
        float f => ((double)f).ToString("0.##########", CultureInfo.InvariantCulture),
        string s => bool.TryParse(s, out _) || double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out _) ? hide(s) : s,
        IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };

    private static void RestoreStrings(string source, string target, string package, Dictionary<string, string> originals)
    {
        using var reader = new BinaryReader(File.OpenRead(source), Encoding.UTF8);
        using var writer = new BinaryWriter(File.Create(target), Encoding.UTF8);
        writer.Write(reader.ReadString());   // "CELESTE MAP"
        reader.ReadString();                 // the packer's own package name, taken from the temporary file's name
        writer.Write(package);
        short count = reader.ReadInt16();
        writer.Write(count);
        for (int i = 0; i < count; i++)
        {
            string text = reader.ReadString();
            writer.Write(originals.GetValueOrDefault(text, text));
        }
        writer.Flush();
        reader.BaseStream.CopyTo(writer.BaseStream);
    }
}
