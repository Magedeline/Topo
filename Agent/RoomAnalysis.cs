using System.Text.Json.Nodes;

namespace CELMapViewer.Agent;

/// <summary>Movement budget the analyzer assumes of the player.</summary>
public enum Tech
{
    /// <summary>Jump, fall, climb and wall-jump only (a dashless room).</summary>
    NoDash = 0,
    /// <summary>One dash per airtime, refilled on landing: the baseline every Celeste room is built for.</summary>
    Basic = 1,
    /// <summary>Hypers, supers, wavedashes, demodashes, long climbs: what advanced+ collab rooms expect.</summary>
    Advanced = 2
}

/// <summary>What a tile cell is to the player.</summary>
public enum CellKind : byte { Air, Solid, Platform, Hazard, Water, Dream, Breakable, Phase }

/// <summary>An opening in a room's border: a run of passable border cells on one side.</summary>
public sealed class RoomExit
{
    public string Side = "";
    /// <summary>Inclusive cell range along the edge (rows for left/right, columns for top/bottom).</summary>
    public int From, To;
    public bool Reached;
    public Tech? MinTech;

    public IEnumerable<(int X, int Y)> Cells(int cols, int rows)
    {
        for (int i = From; i <= To; i++)
            yield return Side switch { "left" => (0, i), "right" => (cols - 1, i), "top" => (i, 0), _ => (i, rows - 1) };
    }

    public string Label => $"{Side} {From}-{To}";
}

/// <summary>
/// Tile-level reachability analysis of one room with an approximate Celeste movement model: standing, walking,
/// jump/fall arcs, one dash (Basic), wall climbing with stamina, wall jumps, swimming, springs/boosters/bumpers/
/// feathers as launch zones, spikes/spinners/lightning as lethal cells, jump-throughs as one-way platforms.
/// It answers "which exits, items and areas can the player reach from the spawn (or an entry), and what does it take":
/// the verifier that lets an agent check a room it just built. Envelopes are conservative approximations of
/// Celeste physics (jump ~ 3 tiles up / 6 across, dash ~ +4 tiles, stamina ~ 10 tiles of climbing), not a simulation.
/// </summary>
public sealed class RoomAnalysis
{
    /// <summary>World rectangle to room-local coordinates.</summary>
    internal static RectangleF Local(Room r, RectangleF world) => new(world.X - r.X, world.Y - r.Y, world.Width, world.Height);

    public readonly int Cols, Rows;
    public readonly CellKind[,] Grid;
    public readonly List<RoomExit> Exits = new();
    public readonly List<(int X, int Y, string Kind, int Radius)> Launchers = new();
    public readonly List<(string Name, int Id, int X, int Y, bool Reachable)> Items = new();
    /// <summary>Moving blocks/platforms with nodes: standing on the block at its start carries the player to the top of its node positions.</summary>
    public readonly List<(string Name, List<(int X, int Y)> From, List<(int X, int Y)> To)> Rides = new();
    /// <summary>Badeline orbs: touching the orb throws the player to its node positions (then they fall/dash from there).</summary>
    public readonly List<(int X, int Y, List<(int X, int Y)> Nodes)> Orbs = new();
    private readonly HashSet<int> _orbsUsed = new();
    private readonly HashSet<int> _ridden = new();
    /// <summary>Theo's jellyfish (gliders): picking one up lets the player glide far sideways while sinking slowly.</summary>
    public readonly List<(int X, int Y)> Gliders = new();
    private readonly HashSet<int> _glidersUsed = new();
    /// <summary>Launcher indices of refills that give two dashes (twoDash).</summary>
    private readonly HashSet<int> _twoDash = new();
    /// <summary>Cells of lock blocks: solid until a key in the room is reached, then open.</summary>
    private readonly List<(int X, int Y)> _lockCells = new();
    private bool _locksOpen;
    private bool _hasDream;
    private readonly HashSet<(int X, int Y, int Dir)> _dreamTried = new();
    private readonly HashSet<(int X, int Y)> _dreamExits = new();
    public (int X, int Y)? Spawn;
    public Tech Tech;
    public readonly List<string> Notes = new();

    private readonly bool[,] _ground, _air;
    private readonly (int X, int Y)[,] _origin;   // where the move that first touched a cell started (-1,-1 = a start)
    private readonly string?[,] _move;
    private readonly bool[,,] _wall;
    private readonly Queue<(int X, int Y, int Side, int Stam, bool Dash)> _queue = new();
    // Climb chains: stamina (rows of climbing left) and the dash only come back on landing (or from a refill/launcher),
    // so a wall reached from another wall carries what is left. _wallBest keeps the best (stamina, dash) seen per wall cell.
    private readonly int[,,] _wallBest;
    private int _stam;
    private bool _dash = true;
    private readonly HashSet<int> _launched = new();
    private Envelope _env = Envelope.For(Tech.Basic);

    public int GroundCount, AirCount, PassableCells, HazardCells, HazardNearRoute, LongestJump, LongestClimb, Dashes;

    private RoomAnalysis(int cols, int rows)
    {
        Cols = cols; Rows = rows;
        Grid = new CellKind[cols, rows];
        _ground = new bool[cols, rows];
        _air = new bool[cols, rows];
        _origin = new (int, int)[cols, rows];
        _move = new string?[cols, rows];
        _wall = new bool[cols, rows, 2];
        _wallBest = new int[cols, rows, 2];
    }

    // ---- movement envelopes ----

    private sealed record Envelope(Tech Tech, int MaxUp, int MaxClimb, int WallDx, bool Duck, bool Dash)
    {
        /// <summary>Farthest horizontal landing (in tiles) for a height difference dy (negative = landing higher).</summary>
        public int MaxDx(int dy) => Tech switch
        {
            Tech.NoDash => dy switch { < -3 => 0, -3 => 2, -2 => 4, -1 => 5, 0 or 1 => 6, >= 2 and <= 5 => 7, _ => 8 },
            // jump (~28px) + an up-dash at the apex (36px dash + ~15px carry) peaks near 10 rows; 8 keeps a margin
            Tech.Basic => dy switch { < -8 => 0, -8 => 2, -7 => 3, -6 => 3, -5 => 4, -4 => 5, -3 => 6, -2 => 8, -1 => 9, 0 or 1 => 10, >= 2 and <= 5 => 11, _ => 12 },
            _ => dy switch { < -9 => 0, -9 => 2, -8 => 3, -7 => 3, -6 => 4, -5 => 5, -4 => 6, -3 => 8, -2 => 11, -1 => 13, 0 => 14, >= 1 and <= 3 => 15, _ => 16 },
        };

        public int MaxDxAny => Tech switch { Tech.NoDash => 8, Tech.Basic => 12, _ => 16 };

        public static Envelope For(Tech t) => t switch
        {
            Tech.NoDash => new(t, 3, 10, 4, false, false),
            Tech.Basic => new(t, 8, 10, 7, false, true),
            _ => new(t, 9, 14, 10, true, true),
        };
    }

    // ---- building the cell grid from a room ----

    /// <summary>Classifies the room's tiles and entities into cells, finds border openings, spawn and launchers. No movement yet.</summary>
    /// <param name="disabled">Mechanics to switch off, for "is this mechanic required?" checks: a launcher kind
    /// ("spring", "booster", "red booster", "bumper", "feather", "cloud", "refill"), "ride" (moving blocks keep their solid but carry
    /// no one), "dream" (dream blocks become plain solids) or "glider" (jellyfish are ignored).</param>
    public static RoomAnalysis Build(Room room, ISet<string>? disabled = null)
    {
        bool Off(string k) => disabled != null && disabled.Contains(k);
        var a = new RoomAnalysis(room.Cols, room.Rows);
        var fg = room.Grid(true);
        for (int y = 0; y < a.Rows; y++)
            for (int x = 0; x < a.Cols; x++)
                a.Grid[x, y] = fg[x, y] != '0' ? CellKind.Solid : CellKind.Air;

        var hazards = new List<RectangleF>();
        var solids = new List<RectangleF>();
        var platforms = new List<RectangleF>();
        var waters = new List<RectangleF>();
        var dreams = new List<RectangleF>();
        var breakables = new List<RectangleF>();
        var phases = new List<RectangleF>();
        var sliders = new List<(string Name, RectangleF Box, List<(int Dx, int Dy)> Dirs)>();
        var locks = new List<RectangleF>();
        foreach (var e in room.EntitiesEl.Children)
        {
            if (MapModel.IsSpawn(e))
            {
                a.Spawn ??= (Math.Clamp((int)Math.Floor(e.Num("x") / 8f), 0, a.Cols - 1), Math.Clamp((int)Math.Floor((e.Num("y") - 1) / 8f), 0, a.Rows - 1));
                continue;
            }
            // Sprite sizes are loaded now: in the background they could arrive between two analyses of the same room,
            // which then disagreed (a regenerated room lost its exits to suddenly bigger spinner boxes).
            var box = Local(room, MapModel.Box(room, e, false, loadSprites: true));
            string n = Short(e.Name);
            string? cat = ReferenceMaps.Category(e.Name);
            if (n.Contains("bumper") || n.Contains("bigspinner")) { if (!Off("bumper")) a.Launchers.Add((Cx(box), Cy(box), "bumper", 7)); continue; } // before hazards: a bumper bounces, it doesn't kill
            if (n.Contains("puffer")) { if (!Off("spring")) a.Launchers.Add((Cx(box), Cy(box), "spring", 6)); continue; } // a puffer's burst throws the player up
            if (n == "glider") { if (!Off("glider")) a.Gliders.Add((Cx(box), Cy(box))); continue; }
            if (n == "bounceblock")
            {
                // core block: solid, and dashing into it bounces the player away (drawn as a bumper on its top)
                solids.Add(box);
                if (!Off("bumper")) a.Launchers.Add((Cx(box), (int)Math.Floor((box.Top + 2) / 8f) - 1, "bumper", 8));
                continue;
            }
            if (n.Contains("lockblock")) { locks.Add(box.Width > 0 ? box : new RectangleF(box.X, box.Y, 32, 32)); continue; }
            if (n.StartsWith("triggerspikes")) continue; // they only kill a player who stays on them; touching is fine
            if (n.EndsWith("spinner") || n.Contains("dustspinner") || n.Contains("staticspinner"))
            {
                // spinners kill through a ~6px circle around their position, much smaller than their sprite (track and
                // rotating spinners are taken where they are placed, like before sprites were used for their size)
                float sx = e.Num("x"), sy = e.Num("y");
                hazards.Add(new RectangleF(sx - 6, sy - 6, 12, 12));
                continue;
            }
            if (EntityVisuals.SpikeDir(e.Name) != null || cat is "spikes" or "spinners" or "other_hazards") { hazards.Add(box); continue; }
            if (n == "exitblock" || n == "templegate") continue; // passable until the player has left it / opened by the room's switch
            if (n.Contains("cassetteblock") || n.Contains("wonkycassette")) { phases.Add(box); continue; } // solid on its beat, gone off it
            if (n == "templecrackedblock") { breakables.Add(box); continue; }
            if (n.Contains("crumble")) // crumble blocks store no height; they hold the player briefly, then fall away
            {
                phases.Add(box.Height < 8 ? new RectangleF(box.X, box.Y, box.Width, 8) : box);
                continue;
            }
            if (n.Contains("dashblock") || n == "dashswitchv" || n == "dashswitchh") { if (n.Contains("dashblock")) breakables.Add(box); continue; }
            if (n.Contains("badelineboost"))
            {
                var nodes = e.Children.Where(c => c.Name == "node")
                    .Select(node => (X: (int)Math.Floor(node.Num("x") / 8f), Y: (int)Math.Floor(node.Num("y") / 8f))).ToList();
                if (!Off("orb")) a.Orbs.Add((Cx(box), Cy(box), nodes));
                continue;
            }
            if (n.StartsWith("wallspring"))
            {
                // wallSpringLeft sits on a left wall and throws the player right (and up); wallSpringRight throws left
                if (!Off("spring")) a.Launchers.Add((Cx(box), Cy(box), n.EndsWith("left") ? "wall spring right" : "wall spring left", 8));
                continue;
            }
            if (n == "water" || n.EndsWith("/water")) { waters.Add(box); continue; }
            if (n.Contains("dreamblock")) { (Off("dream") ? solids : dreams).Add(box); continue; }
            if (n.Contains("spring")) { if (!Off("spring")) a.Launchers.Add((Cx(box), Cy(box), "spring", 7)); continue; }
            if (n.Contains("booster"))
            {
                bool red = e.Str("red").Equals("true", StringComparison.OrdinalIgnoreCase);
                if (!Off(red ? "red booster" : "booster")) a.Launchers.Add((Cx(box), Cy(box), red ? "red booster" : "booster", red ? 16 : 9));
                continue;
            }
            if (n.Contains("bumper") || n.Contains("bigspinner")) { if (!Off("bumper")) a.Launchers.Add((Cx(box), Cy(box), "bumper", 7)); continue; }
            if (n.Contains("infinitestar") || n.Contains("feather")) { if (!Off("feather")) a.Launchers.Add((Cx(box), Cy(box), "feather", 40)); continue; }
            if (n.Contains("cloud")) { if (!Off("cloud")) a.Launchers.Add((Cx(box), Cy(box), "cloud", 7)); continue; }
            bool sized = e.Num("width") > 0 && (e.Num("height") > 0 || n.Contains("crumble"));
            var nodeBoxes = e.Children.Where(c => c.Name == "node")
                .Select(node => new RectangleF(box.X + node.Num("x") - e.Num("x"), box.Y + node.Num("y") - e.Num("y"), box.Width, box.Height)).ToList();
            if (n.Contains("jumpthru") || (n.Contains("platform") && !n.Contains("controller")))
            {
                platforms.Add(box);
                if (nodeBoxes.Count > 0 && n.Contains("platform")) { platforms.AddRange(nodeBoxes); if (!Off("ride")) a.AddRide(e.Name, box, nodeBoxes); }
                continue;
            }
            if (sized && (n == "moveblock" || n == "crushblock"))
            {
                solids.Add(box);
                var dirs = new List<(int, int)>();
                if (n == "moveblock")
                    dirs.Add(e.Str("direction").ToLowerInvariant() switch { "left" => (-1, 0), "up" => (0, -1), "down" => (0, 1), _ => (1, 0) });
                else
                {
                    string axes = e.Str("axes", "both").ToLowerInvariant();
                    if (axes != "vertical") { dirs.Add((-1, 0)); dirs.Add((1, 0)); }
                    if (axes != "horizontal") { dirs.Add((0, -1)); dirs.Add((0, 1)); }
                }
                if (!Off("ride")) sliders.Add((e.Name, box, dirs));
                continue;
            }
            if (sized && IsSolidName(n))
            {
                solids.Add(box);
                if (nodeBoxes.Count > 0 && (n.Contains("zip") || n.Contains("swap") || n.Contains("tracked") || n.Contains("moving")))
                {
                    solids.AddRange(nodeBoxes);
                    if (!Off("ride")) a.AddRide(e.Name, box, nodeBoxes);
                }
                continue;
            }
            if (n.Contains("refill") && !n.Contains("wall") && !Off("refill"))
            {
                if (e.Str("twoDash").Equals("true", StringComparison.OrdinalIgnoreCase)) a._twoDash.Add(a.Launchers.Count);
                a.Launchers.Add((Cx(box), Cy(box), "refill", 4));
            }
            if (cat is "refills" or "collectibles" || n.Contains("key") || n.Contains("berry") || n.Contains("gem") || n.Contains("heart") || n.Contains("cassette") || n.Contains("refill"))
                a.Items.Add((e.Name, e.Int("id"), Cx(box), Cy(box), false));
        }
        // sliding blocks (move blocks, kevins) travel until the tiles stop them; riding one carries the player to that end
        foreach (var (name, box, dirs) in sliders)
        {
            var ends = new List<RectangleF>();
            foreach (var (dx, dy) in dirs)
            {
                var b = box;
                for (int step = 0; step < 200; step++)
                {
                    var next = new RectangleF(b.X + dx * 8, b.Y + dy * 8, b.Width, b.Height);
                    if (next.Left < 0 || next.Top < 0 || next.Right > a.Cols * 8 || next.Bottom > a.Rows * 8 || a.TilesHit(next)) break;
                    b = next;
                }
                if (b != box) ends.Add(b);
            }
            if (ends.Count > 0) a.AddRide(name, box, ends, sides: true);
        }
        foreach (var r in solids) a.Paint(r, CellKind.Solid);
        foreach (var r in platforms) a.Paint(r, CellKind.Platform, onlyAir: true);
        foreach (var r in dreams) a.Paint(r, CellKind.Dream);
        foreach (var r in breakables) a.Paint(r, CellKind.Breakable);
        foreach (var r in phases) a.Paint(r, CellKind.Phase);
        foreach (var r in waters) a.Paint(r, CellKind.Water, onlyAir: true);
        foreach (var r in hazards) a.Paint(r, CellKind.Hazard, onlyAir: true);
        for (int y = 0; y < a.Rows && !a._hasDream; y++)
            for (int x = 0; x < a.Cols; x++)
                if (a.Grid[x, y] == CellKind.Dream) { a._hasDream = true; break; }

        for (int y = 0; y < a.Rows; y++)
            for (int x = 0; x < a.Cols; x++)
            {
                if (a.Grid[x, y] == CellKind.Hazard) a.HazardCells++;
                if (a.Grid[x, y] is CellKind.Air or CellKind.Water) a.PassableCells++;
            }
        a.FindExits(); // before the locks shut: an opening behind a lock block is still an opening
        // a lock block with no key in its room is opened by a key carried in from elsewhere: leave it open
        bool keyHere = room.EntitiesEl.Children.Any(e => Short(e.Name) == "key");
        foreach (var r in keyHere ? locks : new List<RectangleF>())
            foreach (var c in a.CellsOf(r))
                if (a.Grid[c.X, c.Y] == CellKind.Air) { a.Grid[c.X, c.Y] = CellKind.Solid; a._lockCells.Add(c); }
        return a;
    }

    private static string Short(string name)
    {
        int slash = name.LastIndexOf('/');
        return (slash >= 0 ? name[(slash + 1)..] : name).ToLowerInvariant();
    }

    private static bool IsSolidName(string n)
    {
        if (n.Contains("fake") || n.Contains("trigger") || n.Contains("controller") || n.Contains("seekerbarrier") || n.Contains("switch") || n.Contains("spawner") || n.Contains("lightning"))
            return false;
        foreach (string w in new[] { "block", "wall", "barrier", "zipmover", "zip", "crush", "kevin", "crumble", "coverup", "glass", "cassette", "clutter", "temple", "crusher", "floaty", "starjump" })
            if (n.Contains(w)) return true;
        return false;
    }

    private static int Cx(RectangleF r) => (int)Math.Floor((r.X + r.Width / 2) / 8f);
    private static int Cy(RectangleF r) => (int)Math.Floor((r.Y + r.Height / 2) / 8f);

    /// <summary>The cells a player stands in on top of a block.</summary>
    private static List<(int X, int Y)> TopCells(RectangleF box)
    {
        int x0 = (int)Math.Floor((box.Left + 2) / 8f), x1 = (int)Math.Ceiling((box.Right - 2) / 8f) - 1, y = (int)Math.Floor((box.Top + 2) / 8f) - 1;
        var cells = new List<(int, int)>();
        for (int x = x0; x <= x1; x++) cells.Add((x, y));
        return cells;
    }

    private void AddRide(string name, RectangleF start, List<RectangleF> nodes, bool sides = false)
    {
        var to = new List<(int X, int Y)>();
        foreach (var nb in nodes) { to.AddRange(TopCells(nb)); if (sides) to.AddRange(SideCells(nb)); }
        var from = TopCells(start);
        if (sides) from.AddRange(SideCells(start));
        Rides.Add((name, from, to));
    }

    /// <summary>The cells beside a block where a player clings to it.</summary>
    private static List<(int X, int Y)> SideCells(RectangleF box)
    {
        int y0 = (int)Math.Floor((box.Top + 2) / 8f), y1 = (int)Math.Ceiling((box.Bottom - 2) / 8f) - 1;
        int xl = (int)Math.Floor((box.Left + 2) / 8f) - 1, xr = (int)Math.Ceiling((box.Right - 2) / 8f);
        var cells = new List<(int, int)>();
        for (int y = y0; y <= y1; y++) { cells.Add((xl, y)); cells.Add((xr, y)); }
        return cells;
    }

    /// <summary>Does a box overlap solid fg tiles (by more than 2px)?</summary>
    private bool TilesHit(RectangleF r)
    {
        int x0 = (int)Math.Floor((r.Left + 2) / 8f), x1 = (int)Math.Ceiling((r.Right - 2) / 8f) - 1;
        int y0 = (int)Math.Floor((r.Top + 2) / 8f), y1 = (int)Math.Ceiling((r.Bottom - 2) / 8f) - 1;
        for (int y = Math.Max(0, y0); y <= Math.Min(Rows - 1, y1); y++)
            for (int x = Math.Max(0, x0); x <= Math.Min(Cols - 1, x1); x++)
                if (Grid[x, y] == CellKind.Solid) return true;
        return false;
    }

    /// <summary>Moving blocks the player has stood on carry them to their node positions; run once per ride.</summary>
    private bool TriggerRides()
    {
        Fresh();
        bool any = false;
        for (int i = 0; i < Rides.Count; i++)
        {
            if (_ridden.Contains(i)) continue;
            var (name, from, to) = Rides[i];
            (int X, int Y) boarded = from.FirstOrDefault(c => ReachedGround(c.X, c.Y) || (_wall[Math.Clamp(c.X, 0, Cols - 1), Math.Clamp(c.Y, 0, Rows - 1), 0] && InBounds(c.X, c.Y)) || (InBounds(c.X, c.Y) && _wall[c.X, c.Y, 1]), (X: -1, Y: -1));
            if (boarded.X < 0) continue;
            _ridden.Add(i);
            // a block that travels sideways flings the player off with its momentum: a longer jump in the travel direction
            int travel = to.Count > 0 ? to[0].X - from[0].X : 0;
            int fling = Math.Abs(travel) >= 4 ? 6 : 0;
            // a zip mover that shoots upward launches the player well above its end with a jump at the stop
            int rise = to.Count > 0 && from.Count > 0 ? from[0].Y - to[0].Y : 0;
            if (name.Contains("zip", StringComparison.OrdinalIgnoreCase) && rise >= 3 && to.Count > 0)
            {
                var (mx, my) = to[to.Count / 2];
                if (InBounds(mx, my) && Pass(mx, my)) { MarkAir(mx, my, boarded, "ride " + Short(name)); AirOrigin(mx, my, boarded, "ride zip launch", 6); }
            }
            foreach (var (x, y) in to)
            {
                if (!InBounds(x, y)) continue;
                MarkAir(x, y, boarded, "ride " + Short(name));
                if (CanStand(x, y))
                {
                    AddGround(x, y, boarded, "ride " + Short(name));
                    if (fling > 0)
                    {
                        int apex = 0;
                        while (apex < 3 && Pass(x, y - apex - 1) && y - apex - 1 >= -1) apex++;
                        Sweep(x, y, Math.Min(apex, y), Math.Sign(travel), _env.MaxDxAny, (x, y), "fling off " + Short(name), fling);
                    }
                }
                GrabIfWall(x, y, boarded, "ride " + Short(name));
                any = true;
            }
        }
        return any;
    }

    /// <summary>The in-room cells a box covers by at least 2px in each direction.</summary>
    private IEnumerable<(int X, int Y)> CellsOf(RectangleF r)
    {
        int x0 = (int)Math.Floor((r.Left + 2) / 8f), x1 = (int)Math.Ceiling((r.Right - 2) / 8f) - 1;
        int y0 = (int)Math.Floor((r.Top + 2) / 8f), y1 = (int)Math.Ceiling((r.Bottom - 2) / 8f) - 1;
        for (int y = Math.Max(0, y0); y <= Math.Min(Rows - 1, y1); y++)
            for (int x = Math.Max(0, x0); x <= Math.Min(Cols - 1, x1); x++)
                yield return (x, y);
    }

    /// <summary>Marks the cells a box covers by at least 2px in each direction.</summary>
    private void Paint(RectangleF r, CellKind kind, bool onlyAir = false)
    {
        int x0 = (int)Math.Floor((r.Left + 2) / 8f), x1 = (int)Math.Ceiling((r.Right - 2) / 8f) - 1;
        int y0 = (int)Math.Floor((r.Top + 2) / 8f), y1 = (int)Math.Ceiling((r.Bottom - 2) / 8f) - 1;
        for (int y = Math.Max(0, y0); y <= Math.Min(Rows - 1, y1); y++)
            for (int x = Math.Max(0, x0); x <= Math.Min(Cols - 1, x1); x++)
                if (!onlyAir || Grid[x, y] != CellKind.Solid) Grid[x, y] = kind;
    }

    private void FindExits()
    {
        void Scan(string side, int len, Func<int, (int X, int Y)> cell)
        {
            int start = -1;
            for (int i = 0; i <= len; i++)
            {
                bool open = i < len && Grid[cell(i).X, cell(i).Y] is CellKind.Air or CellKind.Water;
                if (open && start < 0) start = i;
                else if (!open && start >= 0)
                {
                    Exits.Add(new RoomExit { Side = side, From = start, To = i - 1 });
                    start = -1;
                }
            }
        }
        Scan("left", Rows, i => (0, i));
        Scan("right", Rows, i => (Cols - 1, i));
        Scan("top", Cols, i => (i, 0));
        Scan("bottom", Cols, i => (i, Rows - 1));
        // A one-cell slit in a side wall is not an opening the player fits through.
        Exits.RemoveAll(e => e.Side is "left" or "right" && e.To == e.From);
    }

    // ---- analysis ----

    /// <summary>Runs the movement search from the spawn (or <paramref name="starts"/>) with a tech budget.</summary>
    public static RoomAnalysis Analyze(Room room, Tech tech, IEnumerable<(int X, int Y)>? starts = null, ISet<string>? disabled = null)
    {
        var a = Build(room, disabled);
        a.Run(tech, starts);
        return a;
    }

    public void Run(Tech tech, IEnumerable<(int X, int Y)>? starts = null)
    {
        Tech = tech;
        _env = Envelope.For(tech);
        Array.Clear(_ground); Array.Clear(_air); Array.Clear(_wall); Array.Clear(_move);
        for (int i = 0; i < Cols; i++) for (int j = 0; j < Rows; j++) { _wallBest[i, j, 0] = -1; _wallBest[i, j, 1] = -1; }
        for (int y = 0; y < Rows; y++) for (int x = 0; x < Cols; x++) _origin[x, y] = (-1, -1);
        _launched.Clear(); _ridden.Clear(); _orbsUsed.Clear(); _queue.Clear();
        _glidersUsed.Clear(); _dreamTried.Clear(); _dreamExits.Clear();
        foreach (var (lx, ly) in _lockCells) Grid[lx, ly] = CellKind.Solid; // a previous run may have opened them
        _locksOpen = false;
        GroundCount = AirCount = HazardNearRoute = LongestJump = LongestClimb = Dashes = 0;
        Notes.Clear();
        foreach (var e in Exits) e.Reached = false;

        var startList = (starts ?? (Spawn is { } s ? new[] { s } : Array.Empty<(int, int)>())).ToList();
        if (startList.Count == 0) Notes.Add("No player spawn in the room (and no entry given): nothing to analyze from.");
        Fresh();
        foreach (var (sx, sy) in startList)
        {
            if (!InBounds(sx, sy)) { Notes.Add($"Start ({sx},{sy}) is outside the room."); continue; }
            if (!Pass(sx, sy)) { Notes.Add($"Start ({sx},{sy}) is inside a {Grid[sx, sy].ToString().ToLowerInvariant()} cell; the player would be stuck or die."); continue; }
            Drop(sx, sy, (-1, -1), "start");
        }

        while (true)
        {
            while (_queue.Count > 0)
            {
                var (x, y, side, stam, dash) = _queue.Dequeue();
                if (side == 0) { Fresh(); ExpandGround(x, y); }
                else ExpandWall(x, y, side, stam, dash);
            }
            bool more = TriggerLaunchers();
            more |= TriggerRides();
            more |= TriggerOrbs();
            more |= TriggerDreams();
            more |= TriggerGliders();
            more |= OpenLocks();
            if (!more) break;
        }

        foreach (var e in Exits)
            e.Reached = e.Cells(Cols, Rows).Any(c => _air[c.X, c.Y] || _ground[c.X, c.Y]);
        for (int i = 0; i < Items.Count; i++)
        {
            var it = Items[i];
            bool r = false;
            for (int dy = -1; dy <= 1 && !r; dy++)
                for (int dx = -1; dx <= 1 && !r; dx++)
                    if (ReachedAir(it.X + dx, it.Y + dy)) r = true;
            Items[i] = (it.Name, it.Id, it.X, it.Y, r);
        }
        for (int y = 0; y < Rows; y++)
            for (int x = 0; x < Cols; x++)
            {
                if (_ground[x, y]) GroundCount++;
                else if (_air[x, y]) AirCount++;
                if (Grid[x, y] != CellKind.Hazard) continue;
                bool near = false;
                for (int dy = -1; dy <= 1 && !near; dy++)
                    for (int dx = -1; dx <= 1 && !near; dx++)
                        if (ReachedAir(x + dx, y + dy)) near = true;
                if (near) HazardNearRoute++;
            }
    }

    public bool ReachedGround(int x, int y) => InBounds(x, y) && _ground[x, y];
    public bool ReachedAir(int x, int y) => InBounds(x, y) && (_air[x, y] || _ground[x, y]);

    private bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Cols && y < Rows;

    /// <summary>Can the player's body occupy this cell? Rows above the room count as open (the way out of the top).</summary>
    private bool Pass(int x, int y)
    {
        if (x < 0 || x >= Cols || y >= Rows) return false;
        if (y < 0) return true;
        return Grid[x, y] switch
        {
            CellKind.Air or CellKind.Water or CellKind.Platform or CellKind.Phase => true,
            // a dash breaks a breakable; a dream block lets a dash in (the long straight dash-through is TriggerDreams)
            CellKind.Dream or CellKind.Breakable => _env.Dash,
            _ => false
        };
    }

    private bool IsWall(int x, int y) => InBounds(x, y) && Grid[x, y] is CellKind.Solid or CellKind.Dream or CellKind.Breakable or CellKind.Phase;

    private bool Supports(int x, int y) => InBounds(x, y) && Grid[x, y] is CellKind.Solid or CellKind.Platform or CellKind.Dream or CellKind.Breakable or CellKind.Phase;

    private bool CanStand(int x, int y)
    {
        if (!InBounds(x, y) || !Pass(x, y) || Grid[x, y] == CellKind.Platform) return false;
        if (Grid[x, y] == CellKind.Water) return true;
        if (!_env.Duck && !Pass(x, y - 1)) return false;
        return Supports(x, y + 1);
    }

    private void MarkAir(int x, int y, (int X, int Y) from, string move)
    {
        if (!InBounds(x, y) || _air[x, y] || _ground[x, y]) return;
        _air[x, y] = true;
        _origin[x, y] = from;
        _move[x, y] = move;
    }

    private void AddGround(int x, int y, (int X, int Y) from, string move)
    {
        if (!InBounds(x, y) || _ground[x, y]) return;
        _ground[x, y] = true;
        _origin[x, y] = from;
        _move[x, y] = move;
        _queue.Enqueue((x, y, 0, 0, true));
    }

    private void AddWall(int x, int y, int side, (int X, int Y) from, string move)
    {
        int s = side < 0 ? 0 : 1;
        if (!InBounds(x, y)) return;
        int score = _stam * 2 + (_dash ? 1 : 0);
        if (_wallBest[x, y, s] >= score) return;
        _wallBest[x, y, s] = score;
        _wall[x, y, s] = true;
        MarkAir(x, y, from, move);
        _queue.Enqueue((x, y, side, _stam, _dash));
    }

    /// <summary>Falls straight down from an air cell until landing, dying or leaving through the bottom.</summary>
    private void Drop(int x, int y, (int X, int Y) from, string move)
    {
        for (int r = y; ; r++)
        {
            if (r >= Rows) return;
            if (!Pass(x, r)) return;
            if (CanStand(x, r)) { AddGround(x, r, from, move); return; }
            MarkAir(x, r, from, move);
            GrabIfWall(x, r, from, move);
        }
    }

    /// <summary>A wall is grabbable beside the body, or beside the head when the head cell itself is open (a ceiling is not a wall).</summary>
    private bool Grabbable(int x, int y, int side) =>
        IsWall(x + side, y) || (Pass(x, y - 1) && IsWall(x + side, y - 1));

    private void GrabIfWall(int x, int y, (int X, int Y) from, string move)
    {
        if (Grabbable(x, y, -1)) AddWall(x, y, -1, from, move + ", grab wall");
        if (Grabbable(x, y, +1)) AddWall(x, y, +1, from, move + ", grab wall");
    }

    private void ExpandGround(int x, int y)
    {
        var from = (x, y);
        int apexMax = 0;
        while (apexMax < _env.MaxUp && Pass(x, y - apexMax - 1) && y - apexMax - 1 >= -1) apexMax++;
        apexMax = Math.Min(apexMax, y); // the body row stays inside the room; the head may poke out of the top
        for (int a = 0; a <= apexMax; a++) MarkAir(x, y - a, from, "jump");
        Sweep(x, y, apexMax, -1, _env.MaxDxAny, from, "jump");
        Sweep(x, y, apexMax, +1, _env.MaxDxAny, from, "jump");

        // swimming: water is traversable in every direction
        if (Grid[x, y] == CellKind.Water)
            foreach (var (nx, ny) in new[] { (x, y - 1), (x, y + 1), (x - 1, y), (x + 1, y) })
                if (InBounds(nx, ny) && Grid[nx, ny] == CellKind.Water) AddGround(nx, ny, from, "swim");

        // a wall right beside the player: grab and climb
        GrabIfWall(x, y, from, "grab wall");
    }

    /// <summary>
    /// Jump/fall arcs as "rise to an apex row, travel sideways while the body fits, then fall": every column the player
    /// can drift into is descended to its first landing, and the landing is accepted when the horizontal distance is within
    /// the envelope for that height difference. Lower apexes are tried too, so the player can go under overhangs.
    /// </summary>
    private void Sweep(int x, int y, int apexMax, int dir, int maxDx, (int X, int Y) from, string kind, int bonusDx = 0)
    {
        // a >= 0: rise a rows, then travel sideways; a < 0: drop straight first (off a ledge, out of a launch), then drift
        // sideways under whatever overhangs, which Celeste's air control allows
        // the drop happens in the first column the player moves into (stepping off a ledge, or straight down when airborne)
        int dropMax = 0, dc = x + dir;
        if (Pass(dc, y) && (_env.Duck || Pass(dc, y - 1)))
            while (dropMax < 10 && Pass(dc, y + dropMax + 1) && !CanStand(dc, y + dropMax)) dropMax++;
        for (int a = apexMax; a >= -dropMax; a--)
        {
            int r0 = y - a;
            for (int dx = 1; dx <= maxDx + bonusDx; dx++)
            {
                int cx = x + dir * dx;
                if (cx < 0 || cx >= Cols) break;
                if (!Pass(cx, r0)) break;
                if (!_env.Duck && !Pass(cx, r0 - 1)) break;
                MarkAir(cx, r0, from, kind);
                for (int r = r0; ; r++)
                {
                    if (r >= Rows) break;
                    if (!Pass(cx, r)) break;
                    MarkAir(cx, r, from, kind);
                    int gdy = r - y;
                    if (dx <= _env.MaxDx(gdy) + (gdy >= -1 ? bonusDx : 0) || dx <= _env.WallDx)
                    {
                        bool saved = _dash;
                        if (_dash && dx > Envelope.For(Tech.NoDash).MaxDx(gdy) && dx > Envelope.For(Tech.NoDash).WallDx) _dash = false;
                        GrabIfWall(cx, r, from, $"{kind} {Dir(dir)} {dx}");
                        _dash = saved;
                    }
                    if (CanStand(cx, r))
                    {
                        int dy = r - y;
                        if (dx <= _env.MaxDx(dy) + (dy >= -1 ? bonusDx : 0))
                        {
                            bool dash = _env.Dash && dx > Envelope.For(Tech.NoDash).MaxDx(dy);
                            if (!_ground[cx, r]) { LongestJump = Math.Max(LongestJump, dx); if (dash) Dashes++; }
                            AddGround(cx, r, from, $"{kind} {Dir(dir)} {dx}{(dy != 0 ? $" {(dy < 0 ? "up" : "down")} {Math.Abs(dy)}" : "")}{(dash ? " (dash)" : "")}");
                        }
                        break;
                    }
                }
            }
        }
    }

    private static string Dir(int d) => d < 0 ? "left" : "right";

    /// <summary>Climb the wall at <paramref name="side"/> from a grab cell: up while stamina and the wall last, onto its top, or jump away.</summary>
    /// <summary>Full stamina and the dash: on the ground, at the start, after a launcher/refill/ride.</summary>
    private void Fresh() { _stam = _env.MaxClimb; _dash = true; }

    private void ExpandWall(int x, int y, int side, int stam, bool dash)
    {
        var from = (x, y);
        int wx = x + side;
        var env = _env;
        for (int k = 0; k <= Math.Min(_env.MaxClimb, stam); k++)
        {
            int ry = y - k;
            if (ry < 0) break;
            if (k > 0 && !Pass(x, ry)) break;
            if (!Grabbable(x, ry, side))
            {
                // the wall ended below the hands: mantle onto its top
                if (CanStand(wx, ry)) { LongestClimb = Math.Max(LongestClimb, k); AddGround(wx, ry, from, $"climb {k} onto ledge"); }
                break;
            }
            MarkAir(x, ry, from, $"climb {k}");
            if (k > 0) LongestClimb = Math.Max(LongestClimb, k);
            if (IsWall(wx, ry) && !IsWall(wx, ry - 1) && CanStand(wx, ry - 1))
                AddGround(wx, ry - 1, from, $"climb {k} onto ledge");
            int apex = 0;
            while (apex < 2 && ry - apex - 1 >= 0 && Pass(x, ry - apex - 1)) apex++;
            // a wall-jump costs no stamina; without the dash it only reaches the no-dash distances
            _stam = stam - k; _dash = dash;
            if (!dash) _env = Envelope.For(Tech.NoDash) with { MaxClimb = env.MaxClimb };
            Sweep(x, ry, apex, -side, _env.WallDx, from, "wall-jump");
            _env = env;
        }
        _stam = stam; _dash = dash;
        Drop(x, y + 1, from, "drop");
    }

    /// <summary>Springs, boosters, bumpers and feathers the player has touched throw them into a zone; run once per launcher.</summary>
    private bool TriggerLaunchers()
    {
        Fresh();
        bool any = false;
        for (int i = 0; i < Launchers.Count; i++)
        {
            if (_launched.Contains(i)) continue;
            var (lx, ly, kind, radius) = Launchers[i];
            bool touched = false;
            for (int dy = -1; dy <= 1 && !touched; dy++)
                for (int dx = -1; dx <= 1 && !touched; dx++)
                    if (ReachedAir(lx + dx, ly + dy)) touched = true;
            if (!touched) continue;
            _launched.Add(i);
            any = true;
            var from = (lx, ly);
            // a refill also gives a straight dash in any direction from it (two chained for a two-dash refill), on top of the
            // calibrated reach zone below
            if (kind == "refill" && (_env.Dash || _twoDash.Contains(i))) RefillDash(lx, ly, _twoDash.Contains(i) ? 2 : 1, from);
            var zone = new List<(int X, int Y)>();
            var seen = new HashSet<(int, int)> { (lx, ly) };
            var q = new Queue<(int X, int Y, int D)>();
            q.Enqueue((lx, ly, 0));
            while (q.Count > 0)
            {
                var (cx, cy, d) = q.Dequeue();
                if (InBounds(cx, cy))
                {
                    MarkAir(cx, cy, from, kind);
                    if (CanStand(cx, cy)) AddGround(cx, cy, from, kind);
                    GrabIfWall(cx, cy, from, kind);
                    zone.Add((cx, cy));
                }
                if (d >= radius) continue;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = cx + dx, ny = cy + dy;
                        if ((dx == 0 && dy == 0) || !InBounds(nx, ny) || !Pass(nx, ny) || !seen.Add((nx, ny))) continue;
                        if (kind is "spring" or "cloud" && ny > ly + 1) continue; // springs only throw upward
                        if (kind == "wall spring right" && (nx < lx || ny > ly + 1)) continue;
                        if (kind == "wall spring left" && (nx > lx || ny > ly + 1)) continue;
                        q.Enqueue((nx, ny, d + 1));
                    }
            }
            // Leaving the zone: every launcher and refill gives the dash back, so the player can still fall, drift and dash out of it.
            int up = kind == "refill" ? 3 : 0;
            foreach (var (zx, zy) in zone) AirOrigin(zx, zy, (lx, ly), kind, up);
        }
        return any;
    }

    private bool TriggerOrbs()
    {
        Fresh();
        bool any = false;
        for (int i = 0; i < Orbs.Count; i++)
        {
            if (_orbsUsed.Contains(i)) continue;
            var (ox, oy, nodes) = Orbs[i];
            bool touched = false;
            for (int dy = -1; dy <= 1 && !touched; dy++)
                for (int dx = -1; dx <= 1 && !touched; dx++)
                    if (ReachedAir(ox + dx, oy + dy)) touched = true;
            if (!touched) continue;
            _orbsUsed.Add(i);
            any = true;
            // the orb flings the player to its last node, which leaves them airborne above it with the dash back
            foreach (var (nx, ny) in nodes.Count > 0 ? nodes.Skip(nodes.Count - 1) : Enumerable.Empty<(int, int)>())
                for (int up = 0; up <= 4; up++)
                    if (InBounds(nx, ny - up) && Pass(nx, ny - up)) { MarkAir(nx, ny - up, (ox, oy), "badeline orb"); AirOrigin(nx, ny - up, (ox, oy), "badeline orb", 0); }
        }
        return any;
    }

    private static readonly (int Dx, int Dy)[] Dirs8 = { (1, 0), (-1, 0), (0, -1), (0, 1), (1, -1), (-1, -1), (1, 1), (-1, 1) };

    /// <summary>Dash length in tiles for the tech budget (an advanced player carries more speed out of it).</summary>
    private int DashTiles => _env.Tech == Tech.Advanced ? 6 : 5;

    /// <summary>
    /// A refill touched mid-air gives the dash back: dash in any of 8 directions from it, then drift and fall without a dash.
    /// A two-dash refill gives a second dash from wherever the first one ended.
    /// </summary>
    private void RefillDash(int x, int y, int dashes, (int X, int Y) from)
    {
        var env = _env;
        foreach (var (dx, dy) in Dirs8)
        {
            int cx = x, cy = y;
            _stam = env.MaxClimb; _dash = false;
            for (int k = 1; k <= DashTiles; k++)
            {
                int nx = cx + dx, ny = cy + dy;
                if (!InBounds(nx, ny) || !Pass(nx, ny)) break;
                cx = nx; cy = ny;
                MarkAir(cx, cy, from, "refill dash");
                if (CanStand(cx, cy)) AddGround(cx, cy, from, "refill dash");
                GrabIfWall(cx, cy, from, "refill dash");
            }
            if (cx == x && cy == y) continue;
            if (dashes > 1) { RefillDash(cx, cy, dashes - 1, from); continue; }
            _env = Envelope.For(Tech.NoDash) with { MaxClimb = env.MaxClimb };
            _dash = false;
            AirOrigin(cx, cy, from, "refill dash", 0);
            _env = env;
        }
        Fresh();
    }

    /// <summary>
    /// Dream blocks: from any reached cell, a straight dash (8 directions, up to a dash length of approach) that enters a dream
    /// block carries the player through to the far side, where they come out with the dash back.
    /// </summary>
    private bool TriggerDreams()
    {
        if (!_hasDream || !_env.Dash) return false;
        bool any = false;
        for (int y = 0; y < Rows; y++)
            for (int x = 0; x < Cols; x++)
            {
                if (!ReachedAir(x, y)) continue;
                for (int d = 0; d < Dirs8.Length; d++)
                {
                    if (!_dreamTried.Add((x, y, d))) continue;
                    var (dx, dy) = Dirs8[d];
                    int cx = x, cy = y, k = 0;
                    bool blocked = false;
                    while (k < DashTiles)
                    {
                        int nx = cx + dx, ny = cy + dy;
                        if (!InBounds(nx, ny) || Grid[nx, ny] == CellKind.Dream) break;
                        if (!Pass(nx, ny)) { blocked = true; break; }
                        cx = nx; cy = ny; k++;
                    }
                    int ex = cx + dx, ey = cy + dy;
                    if (blocked || !InBounds(ex, ey) || Grid[ex, ey] != CellKind.Dream) continue;
                    var path = new List<(int X, int Y)>();
                    while (InBounds(ex, ey) && Grid[ex, ey] == CellKind.Dream) { path.Add((ex, ey)); ex += dx; ey += dy; }
                    if (!InBounds(ex, ey) || !Pass(ex, ey)) continue; // into a wall: the player bounces back (or dies), no way through
                    foreach (var (px, py) in path) MarkAir(px, py, (x, y), "dream dash");
                    if (!_dreamExits.Add((ex, ey))) continue;
                    any = true;
                    Fresh();
                    MarkAir(ex, ey, (x, y), "dream dash");
                    if (CanStand(ex, ey)) AddGround(ex, ey, (x, y), "dream dash");
                    GrabIfWall(ex, ey, (x, y), "dream dash");
                    AirOrigin(ex, ey, (x, y), "dream dash", 0);
                }
            }
        return any;
    }

    /// <summary>Jellyfish: carried from where it rests (with a hop), the player glides up to ~28 tiles, sinking a row every 3, and can let go anywhere.</summary>
    private bool TriggerGliders()
    {
        bool any = false;
        for (int i = 0; i < Gliders.Count; i++)
        {
            if (_glidersUsed.Contains(i)) continue;
            var (gx, gy) = Gliders[i];
            bool touched = false;
            for (int dy = -1; dy <= 1 && !touched; dy++)
                for (int dx = -1; dx <= 1 && !touched; dx++)
                    if (ReachedAir(gx + dx, gy + dy)) touched = true;
            if (!touched) continue;
            _glidersUsed.Add(i);
            any = true;
            Fresh();
            var from = (gx, gy);
            int top = gy;
            for (int up = 1; up <= 3 && Pass(gx, gy - up) && gy - up >= 0; up++) top = gy - up;
            for (int r = top; r <= gy; r++) MarkAir(gx, r, from, "glide");
            foreach (int dir in new[] { -1, 1 })
                for (int dx = 1; dx <= 28; dx++)
                {
                    int cx = gx + dir * dx, row = top + dx / 3;
                    if (cx < 0 || cx >= Cols || row >= Rows || !Pass(cx, row) || (!_env.Duck && row > 0 && !Pass(cx, row - 1))) break;
                    MarkAir(cx, row, from, "glide");
                    if (CanStand(cx, row)) { AddGround(cx, row, from, "glide"); break; }
                    GrabIfWall(cx, row, from, "glide");
                    Drop(cx, row, from, "glide, let go");
                }
        }
        return any;
    }

    /// <summary>Lock blocks open once a key in the room has been reached; everything reached so far moves on from there.</summary>
    private bool OpenLocks()
    {
        if (_locksOpen || _lockCells.Count == 0) return false;
        bool key = false;
        foreach (var it in Items)
        {
            if (Short(it.Name) != "key") continue;
            for (int dy = -1; dy <= 1 && !key; dy++)
                for (int dx = -1; dx <= 1 && !key; dx++)
                    if (ReachedAir(it.X + dx, it.Y + dy)) key = true;
            if (key) break;
        }
        if (!key) return false;
        _locksOpen = true;
        foreach (var (lx, ly) in _lockCells) Grid[lx, ly] = CellKind.Air;
        Notes.Add("A key is reachable, so the lock blocks count as open.");
        for (int y = 0; y < Rows; y++)
            for (int x = 0; x < Cols; x++)
                if (_ground[x, y]) _queue.Enqueue((x, y, 0, 0, true));
                else if (_air[x, y] && _lockCells.Any(c => Math.Abs(c.X - x) <= 1 && Math.Abs(c.Y - y) <= 1)) { Fresh(); AirOrigin(x, y, (x, y), "through the lock", 0); }
        return true;
    }

    public bool GliderUsed(int i) => _glidersUsed.Contains(i);

    /// <summary>Movement out of an airborne point with the dash available: fall straight, or travel sideways (optionally after rising) and fall.</summary>
    private void AirOrigin(int x, int y, (int X, int Y) from, string kind, int up)
    {
        int apex = 0;
        while (apex < up && Pass(x, y - apex - 1) && y - apex - 1 >= 0) apex++;
        for (int a = 1; a <= apex; a++) MarkAir(x, y - a, from, kind);
        Drop(x, y, from, kind);
        Sweep(x, y, apex, -1, _env.MaxDxAny, from, kind + " then");
        Sweep(x, y, apex, +1, _env.MaxDxAny, from, kind + " then");
    }

    // ---- reporting ----

    /// <summary>The chain of moves that first reached a cell, oldest first.</summary>
    public List<string> RouteTo(int x, int y)
    {
        var steps = new List<string>();
        var seen = new HashSet<(int, int)>();
        var cur = (X: x, Y: y);
        while (InBounds(cur.X, cur.Y) && seen.Add(cur) && steps.Count < 60)
        {
            var o = _origin[cur.X, cur.Y];
            string m = _move[cur.X, cur.Y] ?? "";
            if (o.X < 0) { steps.Add($"start ({cur.X},{cur.Y})"); break; }
            steps.Add($"{m} -> ({cur.X},{cur.Y})");
            cur = o;
        }
        steps.Reverse();
        return steps;
    }

    /// <summary>The moves that first reached a cell, oldest first, as (cell landed in, move, cell it started from); the start itself is left out.</summary>
    public List<(int X, int Y, string Move, int FromX, int FromY)> HopsTo(int x, int y)
    {
        var hops = new List<(int, int, string, int, int)>();
        var seen = new HashSet<(int, int)>();
        var cur = (X: x, Y: y);
        while (InBounds(cur.X, cur.Y) && seen.Add(cur) && hops.Count < 400)
        {
            var o = _origin[cur.X, cur.Y];
            if (o.X < 0) break;
            hops.Add((cur.X, cur.Y, _move[cur.X, cur.Y] ?? "", o.X, o.Y));
            cur = o;
        }
        hops.Reverse();
        return hops;
    }

    /// <summary>Was the launcher (by index) touched, or the ride boarded, in the last run?</summary>
    public bool LauncherUsed(int i) => _launched.Contains(i);
    public bool RideUsed(int i) => _ridden.Contains(i);

    /// <summary>Nearest reached cell to a cell, as (distance, cell).</summary>
    public (int Dist, int X, int Y)? Nearest(int tx, int ty)
    {
        (int Dist, int X, int Y)? best = null;
        for (int y = 0; y < Rows; y++)
            for (int x = 0; x < Cols; x++)
                if (_ground[x, y] || _air[x, y])
                {
                    int d = Math.Max(Math.Abs(x - tx), Math.Abs(y - ty));
                    if (best == null || d < best.Value.Dist) best = (d, x, y);
                }
        return best;
    }

    public double HazardPressure => GroundCount + AirCount > 0 ? HazardNearRoute / (double)(GroundCount + AirCount) : 0;

    public JsonObject ToJson(bool includeRoutes = true)
    {
        var o = new JsonObject
        {
            ["tech"] = Tech.ToString().ToLowerInvariant(),
            ["cols"] = Cols, ["rows"] = Rows,
            ["spawn"] = Spawn is { } s ? new JsonArray(s.X, s.Y) : null,
            ["reached"] = new JsonObject
            {
                ["standing_cells"] = GroundCount, ["air_cells"] = AirCount,
                ["coverage"] = PassableCells > 0 ? Math.Round((GroundCount + AirCount) / (double)PassableCells, 3) : 0,
                ["longest_jump_tiles"] = LongestJump, ["longest_climb_tiles"] = LongestClimb, ["dash_moves"] = Dashes
            },
            ["hazards"] = new JsonObject
            {
                ["cells"] = HazardCells, ["touching_route"] = HazardNearRoute, ["pressure"] = Math.Round(HazardPressure, 3)
            },
        };
        var exits = new JsonArray();
        foreach (var e in Exits)
        {
            var ej = new JsonObject { ["side"] = e.Side, ["from"] = e.From, ["to"] = e.To, ["reached"] = e.Reached };
            if (e.MinTech is { } mt) ej["min_tech"] = mt.ToString().ToLowerInvariant();
            else if (!e.Reached) ej["min_tech"] = "unreachable";
            if (!e.Reached && (GroundCount + AirCount) > 0)
            {
                var mid = e.Cells(Cols, Rows).Skip((e.To - e.From) / 2).First();
                if (Nearest(mid.X, mid.Y) is { } n) ej["closest_reached"] = $"({n.X},{n.Y}): {Math.Abs(mid.X - n.X)} tiles across, {Math.Abs(mid.Y - n.Y)} tiles up/down from the exit";
            }
            if (includeRoutes && e.Reached)
            {
                var c = e.Cells(Cols, Rows).First(c => _air[c.X, c.Y] || _ground[c.X, c.Y]);
                ej["route"] = string.Join("; ", RouteTo(c.X, c.Y));
            }
            exits.Add(ej);
        }
        o["exits"] = exits;
        if (Items.Count > 0)
        {
            o["items"] = new JsonObject
            {
                ["reachable"] = Items.Count(i => i.Reachable),
                ["unreachable"] = new JsonArray(Items.Where(i => !i.Reachable).Take(30).Select(i => (JsonNode)$"{i.Name} #{i.Id} at cell ({i.X},{i.Y})").ToArray())
            };
        }
        if (Launchers.Count > 0) o["launchers"] = string.Join(", ", Launchers.Select((l, i) => $"{l.Kind} ({l.X},{l.Y}){(_launched.Contains(i) ? "" : " untouched")}"));
        if (Rides.Count > 0) o["rides"] = string.Join(", ", Rides.Select((r, i) => $"{Short(r.Name)} from ({r.From[0].X},{r.From[0].Y}){(_ridden.Contains(i) ? " ridden" : " not boarded")}"));
        if (Notes.Count > 0) o["notes"] = new JsonArray(Notes.Select(n => (JsonNode)n).ToArray());
        return o;
    }

    /// <summary>
    /// Full report: the Basic analysis plus the minimum tech each exit needs (none / basic / advanced / unreachable) and
    /// plain-language hints about what blocks the player.
    /// </summary>
    public static (RoomAnalysis Basic, JsonObject Report) Report(Room room, IEnumerable<(int X, int Y)>? starts = null)
    {
        var startList = starts?.ToList();
        var no = Analyze(room, Tech.NoDash, startList);
        var basic = Analyze(room, Tech.Basic, startList);
        var adv = Analyze(room, Tech.Advanced, startList);
        for (int i = 0; i < basic.Exits.Count; i++)
            basic.Exits[i].MinTech = no.Exits[i].Reached ? Tech.NoDash : basic.Exits[i].Reached ? Tech.Basic : adv.Exits[i].Reached ? Tech.Advanced : null;
        var json = basic.ToJson();
        var hints = new List<string>();
        if (basic.Spawn == null && startList == null) hints.Add("Add a player spawn (add_entity name='player') before judging the room.");
        if (basic.Exits.Count == 0) hints.Add("The room has no openings in its border: carve exits (draw_tiles op 'exit' or connect_rooms).");
        foreach (var e in basic.Exits)
            hints.Add(e.MinTech switch
            {
                Tech.NoDash => $"Exit {e.Label}: reachable without a dash.",
                Tech.Basic => $"Exit {e.Label}: needs a dash.",
                Tech.Advanced => $"Exit {e.Label}: only with advanced tech (hyper/wavedash/demo or a long climb): fine for expert+, too hard below.",
                _ => $"Exit {e.Label}: UNREACHABLE even with advanced tech; shorten the gap, add a platform/ledge or a spring/booster."
            });
        if (basic.Items.Any(i => !i.Reachable)) hints.Add($"{basic.Items.Count(i => !i.Reachable)} item(s) can't be reached (see items.unreachable).");
        hints.Add(basic.HazardPressure switch
        {
            < 0.03 => "Hazard pressure is very low (relaxed / beginner feel).",
            < 0.08 => "Hazard pressure is light (beginner to intermediate).",
            < 0.16 => "Hazard pressure is moderate (intermediate to advanced).",
            < 0.28 => "Hazard pressure is high (advanced to expert).",
            _ => "Hazard pressure is extreme (expert to grandmaster)."
        });
        if (basic.PassableCells > 0 && (basic.GroundCount + basic.AirCount) / (double)basic.PassableCells < 0.35 && basic.Exits.Any(e => e.Reached))
            hints.Add("Less than a third of the open space is reachable: large unused pockets. Fill them, use them, or shrink the room.");
        json["hints"] = new JsonArray(hints.Select(h => (JsonNode)h).ToArray());
        json["required_tech"] = basic.Exits.Count == 0 ? "n/a"
            : basic.Exits.All(e => e.MinTech == Tech.NoDash) ? "none"
            : basic.Exits.All(e => e.MinTech is Tech.NoDash or Tech.Basic) ? "dash"
            : basic.Exits.All(e => e.MinTech != null) ? "advanced" : "unreachable exits";
        return (basic, json);
    }

    /// <summary>Color per cell for the overlay renderer (ARGB), or 0 for nothing.</summary>
    public int OverlayColor(int x, int y)
    {
        if (Grid[x, y] == CellKind.Hazard) return unchecked((int)0x70FF3030);
        if (_ground[x, y]) return unchecked((int)0x6030FF60);
        if (_air[x, y]) return unchecked((int)0x3040C0FF);
        return 0;
    }
}
