namespace CELMapViewer;

/// <summary>
/// Generates side-view terrain for a room around its doorways: a ground profile in one of several forms (hollow,
/// ridge, ravine, terraces, twin ridges, gallery, alcove, shaft), a roof, doorways where the room shares a wall with
/// a neighbour, jump-through flights up to raised doorways and ceiling openings, spikes in ravines on harder tiers,
/// and a player spawn by every doorway. The room forms follow Metroidvania Studio's room terrain generator (MIT,
/// Barimi); the traversal is Celeste's: jumps, wall climbs and jump-throughs instead of ladders.
/// Generated entities carry <c>topoTerrain</c> so regenerating replaces only them.
/// </summary>
public static class RoomTerrain
{
    public enum Form { Hollow, Ridge, Ravine, Shaft, Alcove, Terraces, TwinRidges, Gallery }

    public const int Wall = 2, DoorHeight = 4, DoorWidth = 4;
    public const string Mark = "topoTerrain";
    public static readonly string[] Difficulties = { "Easy", "Normal", "Hard", "Progressive" };

    /// <summary>A doorway in room tiles. Side L/R: rows A..B are open, B+1 is its floor. Side T/B: columns A..B are open.</summary>
    public readonly record struct Door(char Side, int A, int B);

    /// <summary>Highest jump between platforms per tier: easy needs no dash, normal and hard use one.</summary>
    public static int Rise(int tier) => tier switch { 0 => 3, 1 => 4, _ => 5 };

    // ---- doorways from the map layout ----

    /// <summary>Doorways of every room in <paramref name="levels"/>, from the walls it shares with any room of the map.</summary>
    public static Dictionary<BinElement, List<Door>> Doors(IReadOnlyList<BinElement> all)
    {
        var rects = all.Select(l => new Rectangle(l.Int("x"), l.Int("y"), l.Int("width"), l.Int("height"))).ToList();
        var doors = all.ToDictionary(l => l, _ => new List<Door>());
        foreach (var p in WorldLayout.Passages(rects))
        {
            Rectangle a = rects[p.A], b = rects[p.B];
            if (!p.Vertical)
            {
                int top = p.Gap.Top + Wall * 8, bottom = p.Gap.Bottom - Wall * 8;   // keep clear of both rooms' roofs and floors
                if (bottom - top < 16) continue;
                int floor = bottom, open = Math.Max(top, floor - DoorHeight * 8);
                foreach (var (i, r) in new[] { (p.A, a), (p.B, b) })
                    doors[all[i]].Add(new Door(r.Left == p.Gap.X ? 'L' : 'R', (open - r.Y) / 8, (floor - r.Y) / 8 - 1));
            }
            else
            {
                int left = p.Gap.Left + (Wall + 1) * 8, right = p.Gap.Right - (Wall + 1) * 8;
                if (right - left < 16) continue;
                int w = Math.Min(DoorWidth * 8, right - left);
                int x0 = Math.Clamp(MapModel.Snap8((p.Gap.Left + p.Gap.Right) / 2f - w / 2f), left, right - w);
                doors[all[p.A]].Add(new Door('B', (x0 - a.X) / 8, (x0 + w - a.X) / 8 - 1));   // A is above B
                doors[all[p.B]].Add(new Door('T', (x0 - b.X) / 8, (x0 + w - b.X) / 8 - 1));
            }
        }
        return doors;
    }

    /// <summary>Room tier per level: fixed, or with "progressive" (3) rising with the passage distance from the first room.</summary>
    public static Dictionary<BinElement, int> Tiers(IReadOnlyList<BinElement> all, IReadOnlyList<BinElement> levels, int difficulty)
    {
        if (difficulty < 3) return levels.ToDictionary(l => l, _ => Math.Clamp(difficulty, 0, 2));
        var rects = all.Select(l => new Rectangle(l.Int("x"), l.Int("y"), l.Int("width"), l.Int("height"))).ToList();
        var adj = all.Select(_ => new List<int>()).ToArray();
        foreach (var p in WorldLayout.Passages(rects)) { adj[p.A].Add(p.B); adj[p.B].Add(p.A); }
        int start = levels.Count > 0 ? Math.Max(0, IndexOf(all, levels[0])) : 0;
        var d = Enumerable.Repeat(-1, all.Count).ToArray();
        var q = new Queue<int>(); d[start] = 0; q.Enqueue(start);
        while (q.TryDequeue(out int r)) foreach (int o in adj[r]) if (d[o] < 0) { d[o] = d[r] + 1; q.Enqueue(o); }
        int far = Math.Max(1, levels.Max(l => d[IndexOf(all, l)]));
        return levels.ToDictionary(l => l, l => Math.Clamp(Math.Max(0, d[IndexOf(all, l)]) * 3 / (far + 1), 0, 2));
        static int IndexOf(IReadOnlyList<BinElement> list, BinElement e) { for (int i = 0; i < list.Count; i++) if (list[i] == e) return i; return -1; }
    }

    /// <summary>Generates terrain for <paramref name="levels"/>, using doorways to any room of <paramref name="map"/>. Returns the forms used.</summary>
    public static List<Form> Fill(MapBin map, IReadOnlyList<BinElement> levels, int difficulty, int seed, Func<BinElement, char> tileFor, char bg)
    {
        var all = MapModel.Levels(map).Children;
        var doors = Doors(all);
        var tiers = Tiers(all, levels, difficulty);
        var rng = new WorldLayout.Rng(seed);
        int id = MapModel.NextId(map);
        var forms = new List<Form>();
        foreach (var l in levels)
            forms.Add(Paint(l, doors[l], tiers[l], rng.Next(int.MaxValue), tileFor(l), bg, ref id));
        return forms;
    }

    /// <summary>Replaces the room's foreground tiles (and background, unless <paramref name="bg"/> is '0') and its generated entities.</summary>
    public static Form Paint(BinElement level, List<Door> doors, int tier, int seed, char tile, char bg, ref int nextId)
    {
        var room = new Room(level);
        var b = new Builder(room.Cols, room.Rows, doors, tier, new WorldLayout.Rng(seed));
        b.Build();
        var fg = room.Grid(true);
        for (int y = 0; y < room.Rows; y++)
            for (int x = 0; x < room.Cols; x++)
                fg[x, y] = b.Solid[x, y] ? tile : '0';
        room.CommitGrid(true);
        if (bg != '0')
        {
            var g = room.Grid(false);
            for (int y = 0; y < room.Rows; y++) for (int x = 0; x < room.Cols; x++) g[x, y] = bg;
            room.CommitGrid(false);
        }
        var ents = room.EntitiesEl.Children;
        ents.RemoveAll(e => e.Find(Mark) != null);
        foreach (var e in b.Entities())
        {
            e.Set("id", nextId++);
            e.Set(Mark, true);
            ents.Add(e);
        }
        return b.Shape;
    }

    // ---- one room ----

    private sealed class Builder
    {
        private readonly int _cols, _rows, _tier, _rise;
        private readonly List<Door> _doors;
        private readonly WorldLayout.Rng _rng;
        public readonly bool[,] Solid;
        private readonly bool[,] _keep;                  // must stay air (doorways, headroom over platforms)
        private readonly int[] _h;                       // ground height in tiles from the bottom
        private readonly List<(int X, int Row, int W)> _plats = new();
        private readonly List<(int X, int Row, int W)> _spikes = new();
        private readonly List<(int X, int Row)> _spawns = new();
        public Form Shape;
        private int _maxH, _relief, _focus, _span, _variation;

        public Builder(int cols, int rows, List<Door> doors, int tier, WorldLayout.Rng rng)
        {
            _cols = cols; _rows = rows; _doors = doors; _tier = tier; _rng = rng;
            _rise = Rise(tier);
            Solid = new bool[cols, rows];
            _keep = new bool[cols, rows];
            _h = new int[cols];
        }

        private int GroundRow(int x) => _rows - _h[Math.Clamp(x, 0, _cols - 1)];
        private bool In(int x, int y) => x >= 0 && y >= 0 && x < _cols && y < _rows;

        public void Build()
        {
            _maxH = Math.Max(Wall, _rows - 9);
            _relief = Math.Clamp(Math.Min(_maxH - Wall, _cols / 6), 0, 6);
            _focus = _cols / 3 + _rng.Next(Math.Max(1, _cols / 3));
            _span = Math.Max(3, Math.Min(_cols / 3, 5 + _rng.Next(6)));
            _variation = _rng.Next(3);
            Shape = Choose();
            Profile();
            var raised = Banks();
            Smooth();
            for (int x = 0; x < _cols; x++)
                for (int y = GroundRow(x); y < _rows; y++) Solid[x, y] = true;
            Roof();
            for (int y = 0; y < _rows; y++)
                for (int x = 0; x < Wall; x++) Solid[x, y] = Solid[_cols - 1 - x, y] = true;
            if (Shape == Form.Shaft) ShaftLedges();
            if (Shape == Form.Ravine) Ravine();
            if (Shape == Form.Gallery) Gallery();
            foreach (var d in raised) RaisedDoor(d);
            foreach (var d in _doors.Where(d => d.Side == 'T')) CeilingDoor(d);
            foreach (var d in _doors.Where(d => d.Side == 'B')) FloorDoor(d);
            foreach (var d in _doors.Where(d => d.Side is 'L' or 'R')) OpenSide(d);
            for (int y = 0; y < _rows; y++) for (int x = 0; x < _cols; x++) if (_keep[x, y]) Solid[x, y] = false;
            Spawns();
        }

        private Form Choose()
        {
            if (_rows >= _cols * 1.5) return Form.Shaft;
            int sides = _doors.Count;
            if (_cols < 24) return sides <= 1 ? Form.Alcove : Form.Hollow;
            if (sides <= 1 && _rng.Next(3) == 0) return Form.Alcove;
            return _rng.Next(7) switch
            {
                0 => Form.Hollow,
                1 => Form.Ravine,
                2 => Form.Ridge,
                3 => Form.Terraces,
                4 => Form.TwinRidges,
                5 when _cols >= 60 && _rows >= 34 => Form.Gallery,
                _ => sides <= 1 ? Form.Alcove : Form.Ridge,
            };
        }

        private void Profile()
        {
            int ridgeA = Math.Max(Wall + 3, _focus - _cols / 5), ridgeB = Math.Min(_cols - Wall - 4, _focus + _cols / 4);
            bool farRight = _doors.Any(d => d.Side == 'L') || !_doors.Any(d => d.Side == 'R');
            int baseH = Shape == Form.Ravine ? Math.Min(_maxH, _relief + Wall + 1) : Wall;
            for (int x = 0; x < _cols; x++)
            {
                int dist = Math.Abs(x - _focus);
                int rise = Shape switch
                {
                    Form.Ravine => -Math.Min(_relief, Math.Max(0, _span - dist)),
                    Form.Hollow => Math.Min(_relief, dist / 3),
                    Form.Alcove => Math.Clamp(((farRight ? x : _cols - 1 - x) - _cols / 3) / 3, 0, _relief),
                    Form.Shaft => Math.Min(2, dist / 3),
                    Form.Terraces => x < ridgeA ? _variation : x < ridgeB ? _relief : Math.Max(1, _relief - 3 - _variation),
                    Form.TwinRidges => Math.Max(0, Math.Max(_relief - Math.Abs(x - ridgeA), _relief - 1 - Math.Abs(x - ridgeB))),
                    Form.Gallery => Math.Min(2, dist / 4),
                    _ => Math.Min(_relief, Math.Max(0, (_span + 2 - dist) / 2)),
                };
                _h[x] = Math.Clamp(baseH + rise, Wall, _maxH);
            }
        }

        /// <summary>Blends the ground into low side doorways; returns the doorways too high to walk to.</summary>
        private List<Door> Banks()
        {
            var raised = new List<Door>();
            foreach (var d in _doors.Where(d => d.Side is 'L' or 'R'))
            {
                int target = _rows - (d.B + 1);
                if (target < Wall || target > _maxH || target > _h.Max() + 3) { if (target >= Wall) raised.Add(d); continue; }
                int edge = d.Side == 'L' ? 0 : _cols - 1, dir = d.Side == 'L' ? 1 : -1;
                int reach = Math.Min(_cols / 2, Wall + 3 + Math.Abs(target - _h[edge]));
                for (int i = 0; i < reach; i++)
                {
                    int x = edge + i * dir, slack = Math.Max(0, i - Wall - 1);
                    _h[x] = Math.Clamp(_h[x], target - slack, target + slack);
                }
            }
            return raised;
        }

        /// <summary>Neighbouring columns differ by at most two tiles: every step is a short hop.</summary>
        private void Smooth()
        {
            for (int x = 1; x < _cols; x++) _h[x] = Math.Min(_h[x], _h[x - 1] + 2);
            for (int x = _cols - 2; x >= 0; x--) _h[x] = Math.Min(_h[x], _h[x + 1] + 2);
        }

        private void Roof()
        {
            int roofFocus = _cols - 1 - _focus;
            for (int x = 0; x < _cols; x++)
            {
                int end = Math.Min(x, _cols - 1 - x);
                int eave = Math.Max(0, Math.Min(4, _cols / 8) - end + Wall);
                int vault = Shape == Form.Gallery ? 0 : Math.Max(0, (_span - Math.Abs(x - roofFocus)) / 3);
                int depth = Math.Min(Wall + Math.Max(eave - Wall, vault), GroundRow(x) - 7);
                for (int y = 0; y < Math.Max(Wall, depth); y++) Solid[x, y] = true;
            }
        }

        private int RoofBottom(int x) { int y = 0; while (y < _rows && Solid[x, y]) y++; return y; }

        private void ShaftLedges()
        {
            int row = GroundRow(_cols / 2) - 5 - _rng.Next(2), side = _rng.Next(2);
            int reach = Math.Clamp(_cols / 3, 3, 8);
            while (row > Wall + 6)
            {
                for (int dx = 0; dx < reach; dx++)
                {
                    int x = side == 0 ? Wall + dx : _cols - 1 - Wall - dx;
                    Solid[x, row] = true;
                    if (dx < reach / 2) Solid[x, row + 1] = true;
                }
                row -= _rise + 1 + _rng.Next(2);
                side ^= 1;
            }
        }

        private void Ravine()
        {
            int low = Enumerable.Range(Wall, _cols - 2 * Wall).Min(x => _h[x]);
            var floor = Enumerable.Range(Wall + 2, Math.Max(0, _cols - 2 * Wall - 4)).Where(x => _h[x] == low).ToList();
            if (floor.Count == 0 || _tier == 0) return;
            int w = Math.Min(floor.Count, _tier == 1 ? 4 : 6), x0 = floor[floor.Count / 2] - w / 2;
            x0 = Math.Clamp(x0, floor[0], floor[^1] - w + 1);
            _spikes.Add((x0, _rows - low, w));
            // the pit is walled by steps; a platform above lets a careful player cross on easy-ish terms
            if (_tier == 1) Platform(x0, _rows - low - 4, w);
        }

        private void Gallery()
        {
            int left = Math.Clamp(_cols / 5, Wall + 3, 12), right = _cols - 1 - left;
            int row = Math.Max(RoofBottom(_cols / 2) + 5, _rows - _h.Max() - 6 - _variation);
            Platform(left, row, right - left + 1);
            Flight(left - 2, row, -1);
            Flight(right + 2, row, 1);
        }

        private void RaisedDoor(Door d)
        {
            int row = d.B + 1, inner = d.Side == 'L' ? Wall : _cols - Wall - 7;
            for (int x = inner; x < inner + 7; x++)
                for (int y = row; y < Math.Min(_rows, row + 2); y++) Solid[x, y] = true;
            Flight(d.Side == 'L' ? inner + 7 : inner - 1, row, d.Side == 'L' ? 1 : -1);
            _spawns.Add((d.Side == 'L' ? Wall + 2 : _cols - Wall - 3, row));
        }

        private void CeilingDoor(Door d)
        {
            int roof = Enumerable.Range(d.A, d.B - d.A + 1).Max(RoofBottom);
            for (int x = d.A; x <= d.B; x++) for (int y = 0; y < roof + 2; y++) Keep(x, y);
            int row = roof + 3;
            if (row < GroundRow((d.A + d.B) / 2) - 1)
            {
                Platform(d.A - 1, row, d.B - d.A + 3);
                Flight(d.A - 1, row, (d.A + d.B) / 2 < _cols / 2 ? 1 : -1, under: true);
                _spawns.Add(((d.A + d.B) / 2, row));
            }
        }

        private void FloorDoor(Door d)
        {
            int top = Enumerable.Range(d.A, d.B - d.A + 1).Min(GroundRow);
            for (int x = d.A; x <= d.B; x++) for (int y = top - 3; y < _rows; y++) Keep(x, y);
            int sx = d.A - 3 >= Wall + 1 ? d.A - 3 : d.B + 3;
            _spawns.Add((sx, GroundRow(sx)));
        }

        private void OpenSide(Door d)
        {
            int x0 = d.Side == 'L' ? 0 : _cols - Wall - 3, x1 = d.Side == 'L' ? Wall + 3 : _cols;
            for (int y = Math.Max(0, d.A); y <= d.B && y < _rows; y++)
                for (int x = x0; x < x1; x++) Keep(x, y);
            for (int x = 0; x < Wall; x++)   // a floor under the doorway, in the wall
            {
                int fx = d.Side == 'L' ? x : _cols - 1 - x;
                if (In(fx, d.B + 1)) Solid[fx, d.B + 1] = true;
            }
            int sx = d.Side == 'L' ? Wall + 1 : _cols - Wall - 2;
            if (GroundRow(sx) == d.B + 1) _spawns.Add((sx, d.B + 1));
        }

        private void Keep(int x, int y) { if (In(x, y)) _keep[x, y] = true; }

        private void Platform(int x, int row, int w)
        {
            x = Math.Clamp(x, Wall, _cols - Wall - 1);
            w = Math.Min(w, _cols - Wall - x);
            if (w < 2 || row < 2 || row >= _rows) return;
            _plats.Add((x, row, w));
            for (int i = x; i < x + w; i++) for (int y = row - 3; y < row; y++) Keep(i, y);
        }

        /// <summary>
        /// Jump-through platforms from <paramref name="row"/> (a landing at column <paramref name="x"/>) down to the
        /// ground, each at most one jump above the next, zig-zagging along <paramref name="dir"/>.
        /// </summary>
        private void Flight(int x, int row, int dir, bool under = false)
        {
            int cx = Math.Clamp(x, Wall + 1, _cols - Wall - 5), r = row, side = dir;
            for (int guard = 0; guard < 64; guard++)
            {
                int ground = Enumerable.Range(cx, 4).Min(GroundRow);
                if (ground - r <= _rise) return;
                r += _rise;
                int nx = cx + side * (under && guard == 0 ? 3 : 4 + _rng.Next(2));
                if (nx < Wall + 1 || nx > _cols - Wall - 5) { side = -side; nx = cx + side * 4; }
                cx = Math.Clamp(nx, Wall + 1, _cols - Wall - 5);
                if (Enumerable.Range(cx, 4).Min(GroundRow) - r <= 1) return;
                Platform(cx, r, 4);
                side = -side;
            }
        }

        private void Spawns()
        {
            var ok = _spawns.Where(s => In(s.X, s.Row - 2) && !Solid[s.X, s.Row - 1] && !Solid[s.X, s.Row - 2]
                                        && !_spikes.Any(k => s.X >= k.X - 1 && s.X <= k.X + k.W && s.Row == k.Row)).Distinct().ToList();
            if (ok.Count == 0)
            {
                foreach (int x in Enumerable.Range(Wall + 1, Math.Max(1, _cols - 2 * Wall - 2)).OrderBy(x => Math.Abs(x - _cols / 2)))
                {
                    int r = GroundRow(x);
                    while (r > 2 && Solid[x, r - 1]) r--;
                    if (In(x, r - 2) && !Solid[x, r - 1] && !Solid[x, r - 2] && !_spikes.Any(k => x >= k.X - 1 && x <= k.X + k.W)) { ok.Add((x, r)); break; }
                }
            }
            _spawns.Clear();
            _spawns.AddRange(ok);
        }

        public IEnumerable<BinElement> Entities()
        {
            foreach (var (x, row) in _spawns)
            {
                var p = new BinElement("player");
                p.Set("x", x * 8 + 4);
                p.Set("y", row * 8);
                yield return p;
            }
            foreach (var (x, row, w) in _plats)
            {
                var j = new BinElement("jumpThru");
                j.Set("x", x * 8);
                j.Set("y", row * 8);
                j.Set("width", w * 8);
                j.Set("texture", "wood");
                j.Set("surfaceIndex", -1);
                yield return j;
            }
            foreach (var (x, row, w) in _spikes)
            {
                var s = new BinElement("spikesUp");
                s.Set("x", x * 8);
                s.Set("y", row * 8);
                s.Set("width", w * 8);
                s.Set("type", "default");
                yield return s;
            }
        }
    }

    // ---- tilesets per region ----

    private static readonly string[][] RegionTileHints =
    {
        new[] { "dirt" },
        new[] { "snow", "summit", "ice", "reflection" },
        new[] { "dirt", "rock", "cliffside" },
        new[] { "temple", "reflection", "stone" },
        new[] { "core", "rock", "cement" },
        new[] { "grass", "dirt" },
        new[] { "wood", "tower", "girder" },
    };

    /// <summary>A foreground tileset for each region colour, chosen by name from the map's tilesets; <paramref name="fallback"/> otherwise.</summary>
    public static Func<BinElement, char> RegionTiles(Autotiler? tiler, char fallback)
    {
        var sets = tiler?.Tilesets.ToList() ?? new();
        var pick = new char[RegionTileHints.Length];
        for (int i = 0; i < pick.Length; i++)
            pick[i] = RegionTileHints[i].Select(h => sets.FirstOrDefault(t => t.DisplayName.Contains(h, StringComparison.OrdinalIgnoreCase)))
                                        .FirstOrDefault(t => t != null)?.Id ?? fallback;
        return l => pick[Math.Clamp(l.Int("c"), 0, pick.Length - 1)];
    }
}
