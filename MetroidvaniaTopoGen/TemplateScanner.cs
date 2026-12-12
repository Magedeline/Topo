using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Celeste;

namespace MetroidvaniaTopoGen;

/// <summary>A room's <c>solids</c> text as a fixed-size grid. Short or missing rows are air, as in the game.</summary>
public sealed class TileGrid
{
    public const char Air = '0';

    private readonly char[,] tiles;

    public int Width { get; }
    public int Height { get; }

    public TileGrid(string text, int width, int height)
    {
        Width = width;
        Height = height;
        tiles = new char[width, height];
        string[] rows = text.Replace("\r", "").Split('\n');
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                tiles[x, y] = y < rows.Length && x < rows[y].Length ? rows[y][x] : Air;
    }

    public char this[int x, int y]
    {
        get => tiles[x, y];
        set => tiles[x, y] = value;
    }

    public bool Contains(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;
    public bool IsAir(int x, int y) => Contains(x, y) && tiles[x, y] == Air;
    public bool IsSolid(int x, int y) => Contains(x, y) && tiles[x, y] != Air;

    /// <summary>The border tiles of one sub-cell edge: 23 for Left/Right, 40 for Up/Down.</summary>
    public IEnumerable<(int Index, int X, int Y)> EdgeSlice(DoorPort port)
    {
        int left = port.LocalX * Grid.CellTilesWide, top = port.LocalY * Grid.CellTilesHigh;
        if (port.Side.IsHorizontal())
        {
            int x = port.Side == Side.Left ? left : left + Grid.CellTilesWide - 1;
            for (int i = 0; i < Grid.CellTilesHigh; i++) yield return (i, x, top + i);
        }
        else
        {
            int y = port.Side == Side.Up ? top : top + Grid.CellTilesHigh - 1;
            for (int i = 0; i < Grid.CellTilesWide; i++) yield return (i, left + i, y);
        }
    }

    /// <summary>Every air tile joined to one of the seeds.</summary>
    public HashSet<(int X, int Y)> Flood(IEnumerable<(int X, int Y)> seeds)
    {
        var seen = new HashSet<(int X, int Y)>();
        var queue = new Queue<(int X, int Y)>();
        void Visit(int x, int y)
        {
            if (IsAir(x, y) && seen.Add((x, y))) queue.Enqueue((x, y));
        }
        foreach (var (x, y) in seeds) Visit(x, y);
        while (queue.TryDequeue(out var t))
        {
            Visit(t.X - 1, t.Y);
            Visit(t.X + 1, t.Y);
            Visit(t.X, t.Y - 1);
            Visit(t.X, t.Y + 1);
        }
        return seen;
    }

    public override string ToString()
    {
        var sb = new StringBuilder((Width + 1) * Height);
        for (int y = 0; y < Height; y++)
        {
            if (y > 0) sb.Append('\n');
            for (int x = 0; x < Width; x++) sb.Append(tiles[x, y]);
        }
        return sb.ToString();
    }
}

/// <summary>Reads maps with the game's own reader, outside the game.</summary>
public static class CelesteMap
{
    public static BinaryPacker.Element Read(string path)
    {
        using (var reader = new BinaryReader(File.OpenRead(path), Encoding.UTF8))
            if (reader.BaseStream.Length < 16 || reader.ReadString() != "CELESTE MAP")
                throw new InvalidDataException($"'{path}' is not a Celeste map.");

        // Everest looks for the file among its loaded mods first, and compares it with the game's content folder, which is
        // only known once the game runs. Give it one that matches nothing. An unmodded game has no such property.
        PropertyInfo? contentFolder = typeof(BinaryPacker).Assembly.GetType("Celeste.Mod.Everest+Content")?
            .GetProperty("PathContentOrig", BindingFlags.Public | BindingFlags.Static);
        if (contentFolder != null && contentFolder.GetValue(null) == null) contentFolder.SetValue(null, "<game not running>");
        return BinaryPacker.FromBinary(path);
    }
}

/// <summary>Reads the donor map and works out the size, tags and doorways of each of its rooms.</summary>
public sealed partial class TemplateScanner
{
    public const string DefaultZone = "default";

    /// <summary>First name parts that describe the room rather than its zone.</summary>
    private static readonly HashSet<string> ArchetypeWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "start", "spawn", "corridor", "hall", "hallway", "shaft", "boss", "arena", "hub", "room", "screen", "level",
        "key", "goal", "end", "deadend", "treasure", "save", "single", "template"
    };

    public BinaryPacker.Element Root { get; }
    public List<RoomTemplate> Templates { get; } = [];
    public List<string> Warnings { get; } = [];

    public TemplateScanner(string path)
    {
        Root = CelesteMap.Read(path);
        BinaryPacker.Element? levels = Root.Children?.Find(c => c.Name == "levels");
        if (levels?.Children is not { Count: > 0 })
            throw new InvalidDataException($"'{path}' has no rooms.");
        foreach (BinaryPacker.Element level in levels.Children)
            if (Scan(level) is { } template) Templates.Add(template);
        if (Templates.Count == 0)
            throw new InvalidDataException($"'{path}' has no usable rooms:{Environment.NewLine}  " + string.Join(Environment.NewLine + "  ", Warnings));
    }

    [GeneratedRegex(@"^\d+x\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex SizeToken();

    private RoomTemplate? Scan(BinaryPacker.Element level)
    {
        string name = level.Attr("name");
        if (name.StartsWith("lvl_", StringComparison.Ordinal)) name = name[4..];

        int width = Pixels(level, "width"), height = Pixels(level, "height");
        if (height == 180) height = Grid.CellHeight;   // the game's own name for a 184 px room
        if (width <= 0 || height <= 0 || width % Grid.CellWidth != 0 || height % Grid.CellHeight != 0)
        {
            Warnings.Add($"{name}: skipped, {width}x{height} px is not a whole number of {Grid.CellWidth}x{Grid.CellHeight} cells.");
            return null;
        }
        int cellsWide = width / Grid.CellWidth, cellsHigh = height / Grid.CellHeight;

        var tiles = new TileGrid(SolidsText(level), width / Grid.TileSize, height / Grid.TileSize);
        List<DoorPort> ports = FindPorts(tiles, cellsWide, cellsHigh);
        Dictionary<DoorPort, ulong> openings = FindOpenings(tiles, ports, cellsWide, cellsHigh);
        if (openings.Count == 0)
        {
            Warnings.Add($"{name}: skipped, no doorway of {Grid.MinDoorTiles} or more air tiles on its edges.");
            return null;
        }
        foreach (DoorPort port in ports.Where(p => !openings.ContainsKey(p)))
            Warnings.Add($"{name}: doorway {port} will always be sealed, it is walled off from the room's other doorways.");

        string[] tokens = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        bool Tagged(string word) => tokens.Contains(word, StringComparer.OrdinalIgnoreCase);
        return new RoomTemplate
        {
            Name = name,
            ZoneTag = ParseZone(tokens),
            CellsWide = cellsWide,
            CellsHigh = cellsHigh,
            IsStart = Tagged("start") || Tagged("spawn"),
            IsBoss = Tagged("boss"),
            IsShaft = cellsHigh >= 2 && (cellsWide == 1 || Tagged("shaft")),
            Element = level,
            Ports = ports,
            NarrowGaps = OuterEdges(cellsWide, cellsHigh).Where(p => !ports.Contains(p) && AirMask(tiles, p) != 0).ToList(),
            Openings = openings
        };
    }

    public static string SolidsText(BinaryPacker.Element level) =>
        level.Children?.Find(c => c.Name == "solids")?.Attr("innerText") ?? "";

    private static int Pixels(BinaryPacker.Element e, string key) => (int)MathF.Round(e.AttrFloat(key));

    private static string ParseZone(string[] tokens)
    {
        if (tokens.Length < 2) return DefaultZone;
        string first = tokens[0];
        return ArchetypeWords.Contains(first) || SizeToken().IsMatch(first) || !first.Any(char.IsLetter)
            ? DefaultZone
            : first.ToLower(CultureInfo.InvariantCulture);
    }

    private static IEnumerable<DoorPort> OuterEdges(int cellsWide, int cellsHigh)
    {
        for (int y = 0; y < cellsHigh; y++)
        {
            yield return new DoorPort(0, y, Side.Left);
            yield return new DoorPort(cellsWide - 1, y, Side.Right);
        }
        for (int x = 0; x < cellsWide; x++)
        {
            yield return new DoorPort(x, 0, Side.Up);
            yield return new DoorPort(x, cellsHigh - 1, Side.Down);
        }
    }

    private static ulong AirMask(TileGrid tiles, DoorPort port)
    {
        ulong mask = 0;
        foreach (var (i, x, y) in tiles.EdgeSlice(port))
            if (tiles.IsAir(x, y)) mask |= 1UL << i;
        return mask;
    }

    /// <summary>True when the mask has a run of set bits long enough to be a doorway.</summary>
    public static bool HasDoorRun(ulong mask)
    {
        for (int i = 1; i < Grid.MinDoorTiles; i++) mask &= mask >> 1;
        return mask != 0;
    }

    private static List<DoorPort> FindPorts(TileGrid tiles, int cellsWide, int cellsHigh) =>
        OuterEdges(cellsWide, cellsHigh).Where(p => HasDoorRun(AirMask(tiles, p))).ToList();

    /// <summary>
    /// The walkable tiles of each doorway, limited to the air pocket most doorways open into. Room corners are left out:
    /// sealing the neighbouring edge would fill them.
    /// </summary>
    private static Dictionary<DoorPort, ulong> FindOpenings(TileGrid tiles, List<DoorPort> ports, int cellsWide, int cellsHigh)
    {
        Dictionary<DoorPort, ulong> Within(HashSet<(int X, int Y)> pocket)
        {
            var found = new Dictionary<DoorPort, ulong>();
            foreach (DoorPort port in ports)
            {
                ulong mask = 0;
                foreach (var (i, x, y) in tiles.EdgeSlice(port))
                {
                    bool corner = (x == 0 || x == tiles.Width - 1) && (y == 0 || y == tiles.Height - 1);
                    if (!corner && pocket.Contains((x, y))) mask |= 1UL << i;
                }
                if (HasDoorRun(mask)) found[port] = mask;
            }
            return found;
        }

        var best = new Dictionary<DoorPort, ulong>();
        int bestSize = 0;
        var visited = new HashSet<(int X, int Y)>();
        foreach (DoorPort port in ports)
            foreach (var (_, x, y) in tiles.EdgeSlice(port))
            {
                if (!tiles.IsAir(x, y) || visited.Contains((x, y))) continue;
                HashSet<(int X, int Y)> pocket = tiles.Flood([(x, y)]);
                visited.UnionWith(pocket);
                Dictionary<DoorPort, ulong> found = Within(pocket);
                if (found.Count > best.Count || (found.Count == best.Count && pocket.Count > bestSize))
                {
                    best = found;
                    bestSize = pocket.Count;
                }
            }
        return best;
    }
}
