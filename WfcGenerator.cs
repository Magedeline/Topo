using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using MoonSharp.Interpreter;

namespace CELMapViewer;

/// <summary>One room written by DeBroglieRoomGen. Rows use its alphabet: 0 air, 1 solid, ^ v &lt; &gt; spikes. Sizes and positions are in tiles.</summary>
public sealed class WfcRoom
{
    public string Name = "", Kind = "";
    public int X, Y, W, H;
    /// <summary>The generator ran out of tries for this room: it has no rows.</summary>
    public bool Failed;
    /// <summary>Only Kirby's float can finish it.</summary>
    public bool KirbyOnly;
    /// <summary>The tile the player's feet are in, or -1.</summary>
    public int SpawnX = -1, SpawnY = -1;
    public string[] Rows = Array.Empty<string>();
}

public sealed class WfcResult
{
    public int Seed;
    public List<WfcRoom> Rooms = new();
    public IEnumerable<WfcRoom> Filled => Rooms.Where(r => !r.Failed);
}

/// <summary>
/// Runs the external Wave Function Collapse generator (DeBroglieRoomGen, a separate dev-time program that is not part of
/// Topo) and converts its rooms into map elements. Same conversion as CEL's Lönn scripts (Loenn/libraries/cel_wfc.lua):
/// keep the two in step. Every room gets a spawn, because the game looks for one in each room the player enters.
/// </summary>
public static class WfcGenerator
{
    public const string ExeName = "DeBroglieRoomGen.exe";

    private static readonly string[] SpikeNames = { "spikesUp", "spikesDown", "spikesLeft", "spikesRight" };

    // ---- finding the program ----

    /// <summary>The generator to run: the one chosen in Topo, else the usual build output under Documents. Null when there is none.</summary>
    public static string? FindExe(string? chosen)
    {
        if (!string.IsNullOrWhiteSpace(chosen)) return File.Exists(chosen) ? chosen : null;
        string usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "CelesteTiledPcg", "DeBroglieRoomGen", "bin", "Release", "net8.0", ExeName);
        return File.Exists(usual) ? usual : null;
    }

    /// <summary>The <c>samples\default</c> folder next to the program or in a folder above it (its project folder).</summary>
    public static string? FindSamples(string exe)
    {
        for (var d = new FileInfo(exe).Directory; d != null; d = d.Parent)
            if (Path.Combine(d.FullName, "samples", "default") is var s && Directory.Exists(s)) return s;
        return null;
    }

    // ---- running it ----

    /// <summary>
    /// Runs one command (<c>room</c>, <c>layout</c> or <c>path</c>) and reads its result. Started directly, without a shell.
    /// Cancelling ends the program. Throws <see cref="InvalidOperationException"/> with the generator's own message when it fails.
    /// </summary>
    public static async Task<WfcResult> RunAsync(string exe, string command, IEnumerable<string> args, CancellationToken cancel)
    {
        string dir = Directory.CreateTempSubdirectory("topo-wfc-").FullName;
        try
        {
            string output = Path.Combine(dir, "rooms.lua");
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = dir };
            psi.ArgumentList.Add(command);
            foreach (string a in args) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("--out");
            psi.ArgumentList.Add(output);

            cancel.ThrowIfCancellationRequested();
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("The generator didn't start: " + exe);
            // read both streams while it runs, so a full pipe can't block it
            var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
            try { await p.WaitForExitAsync(cancel).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); p.WaitForExit(2000); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                throw;
            }
            await stdout.ConfigureAwait(false);
            string err = (await stderr.ConfigureAwait(false)).Trim();
            if (!File.Exists(output))
                throw new InvalidOperationException(err.Length > 0 ? err : $"The generator wrote no result (exit code {p.ExitCode}).");
            return Parse(await File.ReadAllTextAsync(output, CancellationToken.None).ConfigureAwait(false));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Reads the Lua table the generator writes, in an interpreter without any library (no files, no programs).</summary>
    public static WfcResult Parse(string lua)
    {
        DynValue v;
        try { v = new Script(CoreModules.None).DoString(lua); }
        catch (InterpreterException ex) { throw new InvalidOperationException("The generator's result can't be read: " + (ex.DecoratedMessage ?? ex.Message)); }
        if (v.Type != DataType.Table) throw new InvalidOperationException("The generator's result isn't a table.");
        var root = v.Table;
        if (!root.Get("ok").CastToBool()) throw new InvalidOperationException(root.Get("error").CastToString() ?? "The generator failed.");

        static int Int(Table t, string key, int def = 0) => t.Get(key).CastToNumber() is { } n ? (int)n : def;
        static string Str(Table t, string key) => t.Get(key).CastToString() ?? "";
        var result = new WfcResult { Seed = Int(root, "seed") };
        if (root.Get("rooms").Type != DataType.Table) throw new InvalidOperationException("The generator's result has no rooms.");
        foreach (var rv in root.Get("rooms").Table.Values)
        {
            if (rv.Type != DataType.Table) throw new InvalidOperationException("A room in the generator's result isn't a table.");
            var t = rv.Table;
            var r = new WfcRoom
            {
                Name = Str(t, "name"), Kind = Str(t, "kind"), X = Int(t, "x"), Y = Int(t, "y"), W = Int(t, "w"), H = Int(t, "h"),
                Failed = t.Get("failed").CastToBool(), KirbyOnly = Str(t, "profile") == "kirby",
                SpawnX = Int(t, "spawnX", -1), SpawnY = Int(t, "spawnY", -1),
            };
            if (!r.Failed)
            {
                if (t.Get("rows").Type == DataType.Table) r.Rows = t.Get("rows").Table.Values.Select(x => x.CastToString() ?? "").ToArray();
                if (r.W <= 0 || r.H <= 0 || r.Rows.Length != r.H || r.Rows.Any(x => x.Length != r.W))
                    throw new InvalidOperationException($"Room {r.Name} in the generator's result isn't {r.W}x{r.H} tiles.");
            }
            result.Rooms.Add(r);
        }
        return result;
    }

    // ---- doors ----

    private static readonly Regex DoorList = new(@"^[WENS](:(auto|\d{1,4})(:\d{1,3})?)?(,[WENS](:(auto|\d{1,4})(:\d{1,3})?)?)*$", RegexOptions.CultureInvariant);

    /// <summary>Whether the text is a door list the generator understands: <c>side[:pos[:length]]</c>, comma separated, pos may be <c>auto</c>.</summary>
    public static bool IsDoorList(string text) => DoorList.IsMatch(text);

    /// <summary>
    /// Doors for filling a room: the openings drawn in its border, else one where each neighbour touches it (in the
    /// neighbour's own opening when that has one), else left and right. An open border is an empty room, not a doorway.
    /// </summary>
    public static string DoorsFor(MapBin map, BinElement level)
    {
        var room = new Room(level);
        var doors = new List<string>();
        foreach (char side in "WENS")
            foreach (var (pos, len) in Openings(room, side, 0, SideLength(room, side))) doors.Add($"{side}:{pos}:{len}");
        if (doors.Count > 0) return string.Join(",", doors);

        var levels = MapModel.Levels(map).Children;
        int me = levels.IndexOf(level);
        foreach (var p in WorldLayout.Passages(levels).Where(p => p.A == me || p.B == me))
        {
            // A is the left or upper room
            bool first = p.A == me;
            char side = p.Vertical ? (first ? 'S' : 'N') : (first ? 'E' : 'W');
            char facing = p.Vertical ? (first ? 'N' : 'S') : (first ? 'W' : 'E');
            var other = new Room(levels[first ? p.B : p.A]);
            int start = p.Vertical ? p.Gap.Left : p.Gap.Top, end = p.Vertical ? p.Gap.Right : p.Gap.Bottom;
            string axis = p.Vertical ? "x" : "y";
            int mine = level.Int(axis), shift = (int)Math.Round((mine - other.El.Int(axis)) / 8.0);
            // the shared wall in this room's tiles, without its corners
            int from = Math.Max((int)Math.Ceiling((start - mine) / 8.0), 1);
            int to = Math.Min((int)Math.Floor((end - mine) / 8.0), SideLength(room, side) - 1);
            if (to - from < 2) continue;
            var theirs = Openings(other, facing, from + shift, to + shift).ToList();
            if (theirs.Count > 0)
            {
                foreach (var (pos, n) in theirs) doors.Add($"{side}:{pos - shift}:{n}");
                continue;
            }
            int len = Math.Min(p.Vertical ? 4 : 3, to - from);
            doors.Add($"{side}:{from + (to - from - len) / 2}:{len}");
        }
        return doors.Count > 0 ? string.Join(",", doors) : "W:auto,E:auto";
    }

    private static int SideLength(Room r, char side) => side is 'W' or 'E' ? r.Rows : r.Cols;

    /// <summary>Openings of at least 2 tiles in [from, to) of a room's border, corners left out. None when most of that side is open.</summary>
    private static IEnumerable<(int Pos, int Len)> Openings(Room r, char side, int from, int to)
    {
        var g = r.Grid(true);
        int n = SideLength(r, side);
        bool Open(int i) => side switch { 'W' => g[0, i], 'E' => g[r.Cols - 1, i], 'N' => g[i, 0], _ => g[i, r.Rows - 1] } == '0';
        if (Enumerable.Range(0, n).Count(Open) > n * 2 / 3) yield break;
        from = Math.Max(from, 1);
        to = Math.Min(to, n - 1);
        for (int i = from; i < to; i++)
        {
            int start = i;
            while (i < to && Open(i)) i++;
            if (i - start >= 2) yield return (start, i - start);
        }
    }

    // ---- rooms → map ----

    /// <summary>Adds the generated rooms beside the map's rooms, keeping their arrangement. Returns the new levels; rooms the generator couldn't fill are left out.</summary>
    public static List<BinElement> AddToMap(MapBin map, WfcResult result, string prefix, char tile)
    {
        var added = new List<BinElement>();
        var rooms = result.Filled.ToList();
        if (rooms.Count == 0) return added;
        var origin = WorldLayout.OriginBeside(map);
        int minX = rooms.Min(r => r.X), minY = rooms.Min(r => r.Y), id = MapModel.NextId(map);
        foreach (var r in rooms)
        {
            string bare = r.Name.StartsWith("wfc_") ? r.Name[4..] : r.Name; // layout rooms are called wfc_column_row
            string name = MapModel.UniqueName(map, $"{(prefix.Length > 0 ? prefix : "wfc")}_{bare}");
            var level = MapModel.NewLevel(name, origin.X + (r.X - minX) * 8, origin.Y + (r.Y - minY) * 8, r.W * 8, r.H * 8, Solids(r, tile).Serialize());
            if (r.KirbyOnly) level.Set("c", 3);
            var entities = level.Child("entities")!.Children;
            foreach (var e in Spikes(r)) entities.Add(WithId(e, ref id));
            if (Spawn(r) is { } p) entities.Add(WithId(p, ref id));
            MapModel.Levels(map).Children.Add(level);
            added.Add(level);
        }
        return added;
    }

    /// <summary>
    /// Replaces a room's foreground tiles and plain spikes. Other entities stay; a spawn that no longer stands on free
    /// ground is removed, and the generated spawn is added when none is left. Returns how many spawns were removed and
    /// how many other entities now start inside a wall.
    /// </summary>
    public static (int SpawnsRemoved, int Buried) Fill(MapBin map, BinElement level, WfcRoom r, char tile)
    {
        var room = new Room(level);
        if (room.Cols != r.W || room.Rows != r.H) throw new InvalidOperationException($"The generated room is {r.W}x{r.H} tiles, the room is {room.Cols}x{room.Rows}.");
        int id = MapModel.NextId(map);
        var grid = room.Grid(true);
        var solids = Solids(r, tile);
        for (int y = 0; y < r.H; y++)
            for (int x = 0; x < r.W; x++) grid[x, y] = solids[x, y];
        room.CommitGrid(true);

        if (level.Child("entities") is not { } list) level.Children.Add(list = new BinElement("entities"));
        list.Children.RemoveAll(e => SpikeNames.Contains(e.Name));
        char At(int x, int y) => x < 0 || x >= r.W || y < 0 || y >= r.H ? '0' : r.Rows[y][x];
        static int Cell(int v) => (int)Math.Floor(v / 8.0);
        int removed = list.Children.RemoveAll(e =>
        {
            if (!MapModel.IsSpawn(e)) return false;
            int x = Cell(e.Int("x")), feet = Cell(e.Int("y") - 1);
            return At(x, feet) != '0' || At(x, feet - 1) != '0' || At(x, feet + 1) != '1';
        });
        int buried = list.Children.Count(e => !MapModel.IsSpawn(e) && At(Cell(e.Int("x")), Cell(e.Int("y"))) == '1');
        foreach (var e in Spikes(r)) list.Children.Add(WithId(e, ref id));
        if (!list.Children.Any(MapModel.IsSpawn) && Spawn(r) is { } p) list.Children.Add(WithId(p, ref id));
        return (removed, buried);
    }

    private static BinElement WithId(BinElement e, ref int id)
    {
        e.Set("id", id++);
        return e;
    }

    private static TileGrid Solids(WfcRoom r, char tile)
    {
        var g = new TileGrid(r.W, r.H);
        for (int y = 0; y < r.H; y++)
            for (int x = 0; x < r.W; x++) if (r.Rows[y][x] == '1') g[x, y] = tile;
        return g;
    }

    private static BinElement? Spawn(WfcRoom r)
    {
        if (Footing(r) is not var (x, y)) return null;
        var p = new BinElement("player");
        p.Set("x", x * 8 + 4);
        p.Set("y", (y + 1) * 8);
        return p;
    }

    /// <summary>
    /// Where the player can stand nearest to the generator's start, through open air. Its start is the entrance, and for a
    /// room entered from below that is the opening in the floor: a player who respawned there would fall out again.
    /// </summary>
    internal static (int X, int Y)? Footing(WfcRoom r)
    {
        char At(int x, int y) => x < 0 || x >= r.W || y < 0 || y >= r.H ? '1' : r.Rows[y][x];
        bool Spike(int x, int y) => At(x, y) is not ('0' or '1');
        if (At(r.SpawnX, r.SpawnY) == '1') return null;
        var seen = new HashSet<(int, int)> { (r.SpawnX, r.SpawnY) };
        var queue = new Queue<(int X, int Y)>(seen);
        while (queue.TryDequeue(out var t))
        {
            var (x, y) = t;
            if (y + 1 < r.H && At(x, y) == '0' && At(x, y - 1) == '0' && At(x, y + 1) == '1' && !Spike(x - 1, y) && !Spike(x + 1, y)) return t;
            foreach (var n in new[] { (x - 1, y), (x + 1, y), (x, y + 1), (x, y - 1) })
                if (At(n.Item1, n.Item2) == '0' && seen.Add(n)) queue.Enqueue(n);
        }
        return null;
    }

    /// <summary>Spike entities, one per straight run. A spike tile is the air tile in front of the wall; the entity sits on the wall's face.</summary>
    internal static List<BinElement> Spikes(WfcRoom r)
    {
        var list = new List<BinElement>();
        void Add(string name, int x, int y, string sizeKey, int tiles)
        {
            var s = new BinElement(name);
            s.Set("x", x * 8);
            s.Set("y", y * 8);
            s.Set(sizeKey, tiles * 8);
            s.Set("type", "default");
            list.Add(s);
        }
        for (int y = 0; y < r.H; y++)
            for (int x = 0; x < r.W; x++)
            {
                char c = r.Rows[y][x];
                if (c is not ('^' or 'v')) continue;
                int from = x;
                while (x + 1 < r.W && r.Rows[y][x + 1] == c) x++;
                if (c == '^') Add("spikesUp", from, y + 1, "width", x - from + 1);
                else Add("spikesDown", from, y, "width", x - from + 1);
            }
        for (int x = 0; x < r.W; x++)
            for (int y = 0; y < r.H; y++)
            {
                char c = r.Rows[y][x];
                if (c is not ('<' or '>')) continue;
                int from = y;
                while (y + 1 < r.H && r.Rows[y + 1][x] == c) y++;
                if (c == '<') Add("spikesLeft", x + 1, from, "height", y - from + 1);
                else Add("spikesRight", x, from, "height", y - from + 1);
            }
        return list;
    }

    /// <summary>A number as the generator reads it, whatever the Windows language.</summary>
    internal static string Num(decimal v) => v.ToString(CultureInfo.InvariantCulture);
}
