using Celeste;

namespace MetroidvaniaTopoGen;

/// <summary>The map grid: one cell is one Celeste screen.</summary>
public static class Grid
{
    public const int TileSize = 8;
    public const int CellTilesWide = 40, CellTilesHigh = 23;
    public const int CellWidth = CellTilesWide * TileSize, CellHeight = CellTilesHigh * TileSize;

    /// <summary>Fewest consecutive air tiles that count as a doorway.</summary>
    public const int MinDoorTiles = 3;
}

public readonly record struct GridPos(int X, int Y)
{
    public static GridPos operator +(GridPos a, GridPos b) => new(a.X + b.X, a.Y + b.Y);
    public static GridPos operator -(GridPos a, GridPos b) => new(a.X - b.X, a.Y - b.Y);
}

public enum Side { Left, Right, Up, Down }

public static class SideExtensions
{
    public static Side Opposite(this Side side) => side switch
    {
        Side.Left => Side.Right,
        Side.Right => Side.Left,
        Side.Up => Side.Down,
        _ => Side.Up
    };

    public static GridPos Delta(this Side side) => side switch
    {
        Side.Left => new(-1, 0),
        Side.Right => new(1, 0),
        Side.Up => new(0, -1),
        _ => new(0, 1)
    };

    public static bool IsHorizontal(this Side side) => side is Side.Left or Side.Right;
}

/// <summary>A doorway on one outer edge of one sub-cell of a room.</summary>
public readonly record struct DoorPort(int LocalX, int LocalY, Side Side)
{
    public GridPos LocalOffset => new(LocalX, LocalY);
    public override string ToString() => $"{Side}@({LocalX},{LocalY})";
}

/// <summary>A donor room and everything the solver needs to know about it.</summary>
public sealed class RoomTemplate
{
    /// <summary>Room name without the <c>lvl_</c> prefix.</summary>
    public required string Name { get; init; }
    public required string ZoneTag { get; init; }
    public required int CellsWide { get; init; }
    public required int CellsHigh { get; init; }
    public required bool IsStart { get; init; }
    public required bool IsBoss { get; init; }
    public required bool IsShaft { get; init; }
    public required BinaryPacker.Element Element { get; init; }

    /// <summary>Every doorway found on the room's outer edges.</summary>
    public required IReadOnlyList<DoorPort> Ports { get; init; }

    /// <summary>
    /// Outer edges with air too narrow to be a doorway, such as the last tile of one that straddles two sub-cells. The player
    /// could still slip through, so they are always closed.
    /// </summary>
    public required IReadOnlyList<DoorPort> NarrowGaps { get; init; }

    /// <summary>
    /// The doorways rooms may be joined at, each with the edge tiles that can be walked through (bit 0 is the top or left
    /// tile of the sub-cell). All of them open into the same air pocket, so the player can get from any one to any other.
    /// </summary>
    public required IReadOnlyDictionary<DoorPort, ulong> Openings { get; init; }

    public bool IsMultiScreen => CellsWide * CellsHigh > 1;
    public string SizeLabel => $"{CellsWide}x{CellsHigh}";
}

/// <summary>One direction of a connection. Both rooms hold their own half.</summary>
public sealed class LargeRoomEdge
{
    public required LargeRoomNode From { get; init; }
    public required LargeRoomNode To { get; init; }
    public required DoorPort LocalPort { get; init; }
    public required bool IsShortcut { get; init; }
    public LargeRoomEdge Reverse { get; set; } = null!;

    /// <summary>Flag that opens the gate standing in <see cref="From"/>; null when there is no gate on this half.</summary>
    public string? RequiredFlag { get; set; }

    /// <summary>The flag needed to pass in either direction: the gate is solid from both sides.</summary>
    public string? BlockingFlag => RequiredFlag ?? Reverse.RequiredFlag;
}

public sealed class LargeRoomNode
{
    public required RoomTemplate Template { get; init; }
    public required GridPos Origin { get; init; }
    public required int ZoneIndex { get; init; }
    public required string ZoneTag { get; init; }

    /// <summary>The doorway this room was attached by; null for the start room.</summary>
    public DoorPort? EntryPort { get; init; }

    /// <summary>Rooms between here and the start, along the shortest route.</summary>
    public int Depth { get; set; }
    public bool IsStart { get; set; }
    public bool IsGoal { get; set; }
    public bool IsZoneEntry { get; set; }
    public string? GrantedFlag { get; set; }

    public List<LargeRoomEdge> Edges { get; } = [];
    public HashSet<DoorPort> ConnectedPorts { get; } = [];

    public IEnumerable<GridPos> Cells()
    {
        for (int y = 0; y < Template.CellsHigh; y++)
            for (int x = 0; x < Template.CellsWide; x++)
                yield return Origin + new GridPos(x, y);
    }

    /// <summary>The grid cell on the far side of a doorway.</summary>
    public GridPos CellBeyond(DoorPort port) => Origin + port.LocalOffset + port.Side.Delta();
}

public sealed class SolverOptions
{
    public required int TargetRoomCount { get; init; }
    public required int MaxConsecutiveVerticalCells { get; init; }
    public required int Seed { get; init; }
    public required IReadOnlyList<string> Flags { get; init; }
    public int MaxAttempts { get; init; } = 600;
}

public sealed class MapLayout
{
    public List<LargeRoomNode> Rooms { get; } = [];
    public Dictionary<GridPos, LargeRoomNode> Occupancy { get; } = [];

    /// <summary>Cells with an open doorway down into the cell below.</summary>
    public HashSet<GridPos> VerticalLinks { get; } = [];

    public LargeRoomNode Start => Rooms[0];
    public LargeRoomNode Goal { get; set; } = null!;
    public List<LargeRoomEdge> CriticalPath { get; set; } = [];
    public int Attempt { get; set; }
    public int ShortcutCount { get; set; }
}

public sealed record PlacedItem(string What, string Room, int WorldX, int WorldY, int LocalX, int LocalY);

public sealed class ExportReport
{
    public List<PlacedItem> Keys { get; } = [];
    public List<PlacedItem> Gates { get; } = [];
    public List<PlacedItem> Checkpoints { get; } = [];
    public List<PlacedItem> Strawberries { get; } = [];
    public List<PlacedItem> Refills { get; } = [];
    public List<string> Warnings { get; } = [];
    public Dictionary<LargeRoomNode, string> RoomNames { get; } = [];
}
