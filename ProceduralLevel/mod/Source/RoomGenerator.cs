using System;
using System.Collections.Generic;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Celeste.Mod.ProceduralLevel;

// This file has no Celeste dependencies: it turns doorway masks into tile grids, so it can be
// tested outside the game (see ProceduralLevel/tests).

public enum DoorSide { Left, Right, Top, Bottom }

/// <summary>One contiguous opening on a room edge. Rows/columns are tile indices, End is exclusive.</summary>
public readonly record struct Door(DoorSide Side, int Start, int End)
{
    public int Length => End - Start;
}

public enum SpikeDirection { Up, Down, Left, Right }

/// <summary>A hazard tile, turned into a spike entity by the caller. X/Y are tile coordinates.</summary>
public readonly record struct Spike(int X, int Y, SpikeDirection Direction);

public sealed class GenerationOptions
{
    /// <summary>Tile character for the primary solid class (model class 1).</summary>
    public char PrimaryTile = '1';
    /// <summary>Tile character for the secondary solid class (model class 2).</summary>
    public char SecondaryTile = '3';
    /// <summary>Re-rolls of the noise channel before giving up.</summary>
    public int MaxAttempts = 10;
    /// <summary>Strength of the smooth random field added to the logits (0 = plain argmax).</summary>
    public float Variation = 1.5f;
    /// <summary>Size in tiles of the random field's cells; larger = bigger coherent changes.</summary>
    public int VariationScale = 4;
    /// <summary>Every exit must be reachable from the entrance (false: at least one).</summary>
    public bool RequireAllExits = true;
    /// <summary>Spawn hazards (spikes). False turns every hazard tile into air.</summary>
    public bool Hazards = true;
    public int? Seed;
}

public sealed class GenerationResult
{
    public char[,] Tiles = new char[0, 0];
    public List<Spike> Spikes = new();
    public List<Door> Doors = new();
    public Door? Entrance;
    public bool Reachable;
    public int Attempts;
}

/// <summary>
/// Runs celeste_room_gen.onnx on CPU with one persistent <see cref="InferenceSession"/> and
/// post-processes the result into a playable Celeste tile grid. Grids are indexed [row, column].
/// </summary>
public sealed class RoomGenerator : IDisposable
{
    public const int Air = 0, SolidPrimary = 1, SolidSecondary = 2, Hazard = 3, NumClasses = 4;
    public const int AnchorDepth = 3;   // matches ANCHOR_DEPTH in dataset.py
    public const int ThroatDepth = 2;   // tiles kept open inside each doorway

    private readonly InferenceSession session;
    private readonly string inputName, outputName;
    private readonly object gate = new();
    private Random rng;

    public RoomGenerator(byte[] model, int? seed = null)
    {
        var opts = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            InterOpNumThreads = 1,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
        };
        session = new InferenceSession(model, opts);
        inputName = "input";
        outputName = "logits";
        foreach (string n in session.InputMetadata.Keys) { inputName = n; break; }
        foreach (string n in session.OutputMetadata.Keys) { outputName = n; break; }
        rng = seed.HasValue ? new Random(seed.Value) : new Random();
    }

    public void Dispose() => session.Dispose();

    // ----------------------------------------------------------------------------------
    // Public API
    // ----------------------------------------------------------------------------------

    /// <summary>
    /// Generates a room. <paramref name="doorMask"/> marks open perimeter tiles; spawns are
    /// player feet positions (tile column, row) and become solid-floored, clear spots.
    /// If no attempt passes the reachability check, the result has Reachable = false and
    /// holds the last attempt; callers should then keep the authored room.
    /// </summary>
    public GenerationResult Generate(bool[,] doorMask, IReadOnlyList<(int X, int Y)> spawns, GenerationOptions options)
    {
        int h = doorMask.GetLength(0), w = doorMask.GetLength(1);
        if (h < 4 || w < 4) throw new ArgumentException("room is smaller than 4x4 tiles");

        lock (gate)
        {
            if (options.Seed.HasValue) rng = new Random(options.Seed.Value);
            var doors = FindDoors(doorMask);
            Door? entrance = PickEntrance(doors, spawns, h, w);
            bool[,] anchors = BuildAnchors(doorMask, doors, spawns, h, w);

            var result = new GenerationResult { Doors = doors, Entrance = entrance };
            int attempts = Math.Max(1, options.MaxAttempts);
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                float[] logits = RunModel(doorMask, anchors, h, w);
                int[,] cls = Decode(logits, h, w, options);
                PostProcess(cls, doorMask, doors, anchors, spawns, entrance, options);
                bool ok = CheckReachable(cls, doors, entrance, spawns, options.RequireAllExits);

                result.Attempts = attempt;
                result.Reachable = ok;
                result.Tiles = ToChars(cls, options);
                result.Spikes = ToSpikes(cls);
                if (ok) break;
            }
            return result;
        }
    }

    /// <summary>Doorway mask from an authored grid: air tiles ('0') on the perimeter.</summary>
    public static bool[,] DoorMaskFromTiles(char[,] tiles)
    {
        int h = tiles.GetLength(0), w = tiles.GetLength(1);
        var m = new bool[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if ((y == 0 || x == 0 || y == h - 1 || x == w - 1) && tiles[y, x] == '0')
                    m[y, x] = true;
        return m;
    }

    public static List<Door> FindDoors(bool[,] doorMask)
    {
        int h = doorMask.GetLength(0), w = doorMask.GetLength(1);
        var doors = new List<Door>();
        void Scan(DoorSide side, int length, Func<int, bool> open)
        {
            int start = -1;
            for (int i = 0; i <= length; i++)
            {
                bool o = i < length && open(i);
                if (o && start < 0) start = i;
                else if (!o && start >= 0) { doors.Add(new Door(side, start, i)); start = -1; }
            }
        }
        // Side doors skip the corner rows, which belong to the top/bottom edges.
        Scan(DoorSide.Left, h, y => y > 0 && y < h - 1 && doorMask[y, 0]);
        Scan(DoorSide.Right, h, y => y > 0 && y < h - 1 && doorMask[y, w - 1]);
        Scan(DoorSide.Top, w, x => doorMask[0, x]);
        Scan(DoorSide.Bottom, w, x => doorMask[h - 1, x]);
        return doors;
    }

    // ----------------------------------------------------------------------------------
    // Conditioning and inference
    // ----------------------------------------------------------------------------------

    /// <summary>Same rule as dataset.anchor_mask: floors under side doors and under spawns.</summary>
    public static bool[,] BuildAnchors(bool[,] doorMask, List<Door> doors, IReadOnlyList<(int X, int Y)> spawns, int h, int w)
    {
        var a = new bool[h, w];
        foreach (var d in doors)
        {
            if (d.Side is not (DoorSide.Left or DoorSide.Right)) continue;
            int row = d.End;
            if (row >= h) continue;
            for (int i = 0; i < AnchorDepth; i++)
                a[row, d.Side == DoorSide.Left ? i : w - 1 - i] = true;
        }
        foreach (var (x, y) in spawns)
            if (y >= 0 && y < h && x >= 0 && x < w) a[y, x] = true;
        return a;
    }

    private float[] RunModel(bool[,] doors, bool[,] anchors, int h, int w)
    {
        var input = new DenseTensor<float>(new[] { 1, 3, h, w });
        Span<float> buf = input.Buffer.Span;
        int plane = h * w;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                buf[i] = doors[y, x] ? 1f : 0f;
                buf[plane + i] = anchors[y, x] ? 1f : 0f;
                buf[2 * plane + i] = Gaussian();
            }

        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, input) }, new[] { outputName });
        Tensor<float> output = results[0].AsTensor<float>();
        var logits = new float[NumClasses * plane];
        if (output is DenseTensor<float> dense)
            dense.Buffer.Span.Slice(0, logits.Length).CopyTo(logits);
        else
            for (int c = 0; c < NumClasses; c++)
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        logits[c * plane + y * w + x] = output[0, c, y, x];
        return logits;
    }

    /// <summary>
    /// Argmax over the logits plus a smooth random field per class. A cross-entropy model
    /// largely learns to ignore its noise input, so this field is what makes re-rolls differ;
    /// it is coarse (VariationScale tiles) so changes come as whole platforms, not speckles.
    /// </summary>
    private int[,] Decode(float[] logits, int h, int w, GenerationOptions o)
    {
        int plane = h * w, s = Math.Max(1, o.VariationScale);
        int gh = h / s + 2, gw = w / s + 2;
        var field = new float[NumClasses, gh, gw];
        if (o.Variation > 0)
            for (int c = 0; c < NumClasses; c++)
                for (int y = 0; y < gh; y++)
                    for (int x = 0; x < gw; x++)
                        field[c, y, x] = Gaussian() * o.Variation;

        var cls = new int[h, w];
        for (int y = 0; y < h; y++)
        {
            float fy = (float)y / s; int y0 = (int)fy; float ty = fy - y0;
            for (int x = 0; x < w; x++)
            {
                float fx = (float)x / s; int x0 = (int)fx; float tx = fx - x0;
                int best = 0; float bestV = float.NegativeInfinity;
                for (int c = 0; c < NumClasses; c++)
                {
                    float n = 0;
                    if (o.Variation > 0)
                    {
                        float top = field[c, y0, x0] * (1 - tx) + field[c, y0, x0 + 1] * tx;
                        float bot = field[c, y0 + 1, x0] * (1 - tx) + field[c, y0 + 1, x0 + 1] * tx;
                        n = top * (1 - ty) + bot * ty;
                    }
                    float v = logits[c * plane + y * w + x] + n;
                    if (v > bestV) { bestV = v; best = c; }
                }
                cls[y, x] = best;
            }
        }
        return cls;
    }

    // ----------------------------------------------------------------------------------
    // Post-processing
    // ----------------------------------------------------------------------------------

    private static bool IsSolid(int c) => c == SolidPrimary || c == SolidSecondary;

    private static void PostProcess(int[,] cls, bool[,] doorMask, List<Door> doors, bool[,] anchors,
                                    IReadOnlyList<(int X, int Y)> spawns, Door? entrance, GenerationOptions o)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);

        // 1. Clean speckles: lone solid tiles become air, air pinholes walled in become solid.
        var copy = (int[,])cls.Clone();
        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w - 1; x++)
            {
                int n = (IsSolid(copy[y - 1, x]) ? 1 : 0) + (IsSolid(copy[y + 1, x]) ? 1 : 0)
                      + (IsSolid(copy[y, x - 1]) ? 1 : 0) + (IsSolid(copy[y, x + 1]) ? 1 : 0);
                if (IsSolid(copy[y, x]) && n == 0) cls[y, x] = Air;
                else if (copy[y, x] == Air && n == 4) cls[y, x] = DominantSolid(copy, y, x);
            }

        // 2. Seal the perimeter: walls everywhere except doorway openings.
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (y != 0 && x != 0 && y != h - 1 && x != w - 1) continue;
                if (doorMask[y, x]) cls[y, x] = Air;
                else if (!IsSolid(cls[y, x])) cls[y, x] = SolidPrimary;
            }

        // 3. Doorway throats stay open so the player can always step through.
        foreach (var d in doors)
            for (int i = d.Start; i < d.End; i++)
                for (int k = 1; k <= ThroatDepth; k++)
                {
                    var (y, x) = d.Side switch
                    {
                        DoorSide.Left => (i, k),
                        DoorSide.Right => (i, w - 1 - k),
                        DoorSide.Top => (k, i),
                        _ => (h - 1 - k, i),
                    };
                    if (y > 0 && y < h - 1 && x > 0 && x < w - 1) cls[y, x] = Air;
                }

        // 4. Anchors are solid floors; spawns get standing room (feet + head) above them.
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if (anchors[y, x] && !doorMask[y, x] && !IsSolid(cls[y, x])) cls[y, x] = SolidPrimary;
        foreach (var (sx, sy) in spawns)
            for (int dy = 1; dy <= 2; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int y = sy - dy, x = sx + dx;
                    if (y > 0 && y < h - 1 && x > 0 && x < w - 1) cls[y, x] = Air;
                }

        // 5. Hazards: none near the entrance or spawns, and every spike needs a surface.
        var safe = new List<(int X, int Y)>(spawns);
        if (entrance is Door e) safe.Add(DoorCenter(e, h, w));
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                if (cls[y, x] != Hazard) continue;
                bool nearSafe = false;
                foreach (var (px, py) in safe)
                    if (Math.Abs(px - x) <= 3 && Math.Abs(py - y) <= 3) { nearSafe = true; break; }
                if (!o.Hazards || nearSafe || SpikeDir(cls, x, y) == null) cls[y, x] = Air;
            }
    }

    private static int DominantSolid(int[,] cls, int y, int x)
    {
        int p = 0, s = 0;
        foreach (var (dy, dx) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) })
        {
            if (cls[y + dy, x + dx] == SolidPrimary) p++;
            else if (cls[y + dy, x + dx] == SolidSecondary) s++;
        }
        return s > p ? SolidSecondary : SolidPrimary;
    }

    private static (int X, int Y) DoorCenter(Door d, int h, int w)
    {
        int mid = (d.Start + d.End - 1) / 2;
        return d.Side switch
        {
            DoorSide.Left => (0, d.End - 1),
            DoorSide.Right => (w - 1, d.End - 1),
            DoorSide.Top => (mid, 0),
            _ => (mid, h - 1),
        };
    }

    private static SpikeDirection? SpikeDir(int[,] cls, int x, int y)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        bool S(int yy, int xx) => yy >= 0 && yy < h && xx >= 0 && xx < w && IsSolid(cls[yy, xx]);
        if (S(y + 1, x)) return SpikeDirection.Up;      // on a floor, pointing up
        if (S(y - 1, x)) return SpikeDirection.Down;    // under a ceiling
        if (S(y, x - 1)) return SpikeDirection.Right;   // on a wall to the left
        if (S(y, x + 1)) return SpikeDirection.Left;    // on a wall to the right
        return null;
    }

    private static char[,] ToChars(int[,] cls, GenerationOptions o)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        var t = new char[h, w];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                t[y, x] = cls[y, x] switch
                {
                    SolidPrimary => o.PrimaryTile,
                    SolidSecondary => o.SecondaryTile,
                    _ => '0',   // hazards are entities over air tiles
                };
        return t;
    }

    private static List<Spike> ToSpikes(int[,] cls)
    {
        var list = new List<Spike>();
        for (int y = 0; y < cls.GetLength(0); y++)
            for (int x = 0; x < cls.GetLength(1); x++)
                if (cls[y, x] == Hazard && SpikeDir(cls, x, y) is SpikeDirection d)
                    list.Add(new Spike(x, y, d));
        return list;
    }

    // ----------------------------------------------------------------------------------
    // Reachability: A* over a tile-level jump/dash movement model
    // ----------------------------------------------------------------------------------

    /// <summary>Tile-scale movement: a full jump rises ~3 tiles, a dash covers ~4 tiles in one
    /// of 8 directions, wall jumps are limited per airtime (stamina). The player is 1x2 tiles.</summary>
    public const int JumpRise = 3, DashLength = 4, MaxWallJumps = 3;

    private readonly record struct State(int X, int Y, int Rise, int Dash, int WallJumps);

    public static Door? PickEntrance(List<Door> doors, IReadOnlyList<(int X, int Y)> spawns, int h, int w)
    {
        if (doors.Count == 0) return null;
        if (spawns.Count > 0)
        {
            var (sx, sy) = spawns[0];
            Door best = doors[0]; int bestD = int.MaxValue;
            foreach (var d in doors)
            {
                var (cx, cy) = DoorCenter(d, h, w);
                int dist = Math.Abs(cx - sx) + Math.Abs(cy - sy);
                if (dist < bestD) { bestD = dist; best = d; }
            }
            return best;
        }
        foreach (var side in new[] { DoorSide.Left, DoorSide.Bottom, DoorSide.Top, DoorSide.Right })
            foreach (var d in doors)
                if (d.Side == side) return d;
        return doors[0];
    }

    public static bool CheckReachable(int[,] cls, List<Door> doors, Door? entrance,
                                      IReadOnlyList<(int X, int Y)> spawns, bool requireAll)
    {
        if (entrance is not Door start) return true;   // no doors: nothing to connect
        int h = cls.GetLength(0), w = cls.GetLength(1);
        var starts = StartStates(cls, start, h, w);
        foreach (var (x, y) in spawns)
            if (Clear(cls, x, y - 1) && Clear(cls, x, y - 2)) starts.Add(new State(x, y - 1, 0, 1, 0));
        if (starts.Count == 0) return false;

        int exits = 0, reached = 0;
        foreach (var d in doors)
        {
            if (d == start) continue;
            exits++;
            if (AStar(cls, starts, d, h, w)) reached++;
            else if (requireAll) return false;
        }
        return exits == 0 || reached > 0;
    }

    private static List<State> StartStates(int[,] cls, Door d, int h, int w)
    {
        var s = new List<State>();
        void Add(int x, int y, int rise) { if (Clear(cls, x, y) && Clear(cls, x, y - 1)) s.Add(new State(x, y, rise, 1, 0)); }
        switch (d.Side)
        {
            case DoorSide.Left: for (int y = d.Start; y < d.End; y++) Add(0, y, 0); break;
            case DoorSide.Right: for (int y = d.Start; y < d.End; y++) Add(w - 1, y, 0); break;
            case DoorSide.Top: for (int x = d.Start; x < d.End; x++) Add(x, 1, 0); break;      // dropping in
            case DoorSide.Bottom: for (int x = d.Start; x < d.End; x++) Add(x, h - 1, JumpRise); break; // upward transition boost
        }
        return s;
    }

    private static bool InDoor(Door d, int x, int y, int h, int w) => d.Side switch
    {
        DoorSide.Left => x == 0 && y >= d.Start && y < d.End,
        DoorSide.Right => x == w - 1 && y >= d.Start && y < d.End,
        DoorSide.Top => y == 0 && x >= d.Start && x < d.End,
        _ => y == h - 1 && x >= d.Start && x < d.End,
    };

    private static bool Clear(int[,] cls, int x, int y)
        => y >= 0 && y < cls.GetLength(0) && x >= 0 && x < cls.GetLength(1) && cls[y, x] == Air;

    /// <summary>Out of bounds counts as wall on the left, right and top; below the room is a pit.</summary>
    private static bool Wall(int[,] cls, int x, int y)
    {
        int h = cls.GetLength(0), w = cls.GetLength(1);
        if (y >= h) return false;
        if (y < 0 || x < 0 || x >= w) return true;
        return IsSolid(cls[y, x]);
    }

    private static bool Fits(int[,] cls, int x, int y) => Clear(cls, x, y) && (y - 1 < 0 ? Clear(cls, x, 0) : Clear(cls, x, y - 1));

    private static bool AStar(int[,] cls, List<State> starts, Door goal, int h, int w)
    {
        var (gx, gy) = DoorCenter(goal, h, w);
        int Heuristic(State s) => (Math.Max(Math.Abs(s.X - gx), Math.Abs(s.Y - gy)) + DashLength - 1) / DashLength;

        var open = new PriorityQueue<State, int>();
        var cost = new Dictionary<State, int>();
        foreach (var s in starts) { cost[s] = 0; open.Enqueue(s, Heuristic(s)); }

        var next = new List<State>(32);
        while (open.TryDequeue(out State cur, out _))
        {
            int g = cost[cur];
            if (InDoor(goal, cur.X, cur.Y, h, w) || InDoor(goal, cur.X, cur.Y - 1, h, w)) return true;
            next.Clear();
            Expand(cls, cur, next);
            foreach (var n in next)
            {
                if (cost.TryGetValue(n, out int old) && old <= g + 1) continue;
                cost[n] = g + 1;
                open.Enqueue(n, g + 1 + Heuristic(n));
            }
        }
        return false;
    }

    private static void Expand(int[,] cls, State s, List<State> next)
    {
        int x = s.X, y = s.Y;
        bool grounded = Wall(cls, x, y + 1);
        int dash = grounded ? 1 : s.Dash;
        int wj = grounded ? 0 : s.WallJumps;
        int rise = grounded ? 0 : s.Rise;

        void Try(int nx, int ny, int nRise, int nDash, int nWj)
        {
            if (Fits(cls, nx, ny)) next.Add(new State(nx, ny, nRise, nDash, nWj));
        }

        if (grounded)
        {
            Try(x - 1, y, 0, 1, 0);
            Try(x + 1, y, 0, 1, 0);
            for (int dx = -1; dx <= 1; dx++) Try(x + dx, y - 1, JumpRise - 1, 1, 0);   // jump
        }
        else if (rise > 0)
        {
            bool moved = false;
            for (int dx = -1; dx <= 1; dx++)
                if (Fits(cls, x + dx, y - 1)) { next.Add(new State(x + dx, y - 1, rise - 1, dash, wj)); moved = true; }
            if (!moved) next.Add(new State(x, y, 0, dash, wj));   // bonked a ceiling: start falling
        }
        else
        {
            for (int dx = -1; dx <= 1; dx++) Try(x + dx, y + 1, 0, dash, wj);       // fall with air control
            Try(x - 1, y, 0, dash, wj);                                              // drift at the apex
            Try(x + 1, y, 0, dash, wj);
        }

        // Wall jump / climb jump off an adjacent wall.
        if (!grounded && wj < MaxWallJumps)
        {
            bool wallL = Wall(cls, x - 1, y) || Wall(cls, x - 1, y - 1);
            bool wallR = Wall(cls, x + 1, y) || Wall(cls, x + 1, y - 1);
            if (wallL || wallR)
                for (int dx = -1; dx <= 1; dx++) Try(x + dx, y - 1, JumpRise - 1, dash, wj + 1);
        }

        // Dash in 8 directions, stopping at walls or hazards.
        if (dash > 0)
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int cx = x, cy = y;
                    for (int k = 0; k < DashLength && Fits(cls, cx + dx, cy + dy); k++) { cx += dx; cy += dy; }
                    if (cx != x || cy != y) next.Add(new State(cx, cy, 0, 0, wj));
                }
    }

    // ----------------------------------------------------------------------------------

    private float Gaussian()
    {
        double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
        return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
    }
}
