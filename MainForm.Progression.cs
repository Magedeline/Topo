using CELMapViewer.Agent;

namespace CELMapViewer;

/// <summary>
/// Metroidvania progression in the editor: gates and items drawn over the map, right-click tagging of openings and rooms,
/// and View ▸ Progression ▸ Check. Tags are the same <c>&lt;map&gt;.progression.json</c> the agent's progression tool uses.
/// </summary>
public sealed partial class MainForm
{
    private ToolStripMenuItem _progToggle = null!;
    private bool _progShow;
    private Progression.Result? _prog;
    private ProgressionSpec _progSpec = new();
    private readonly System.Windows.Forms.Timer _progTimer = new() { Interval = 400 };
    private static readonly Font ProgFont = new("Segoe UI", 8f, FontStyle.Bold);

    private ToolStripMenuItem BuildProgressionMenu()
    {
        var m = new ToolStripMenuItem("&Progression (metroidvania)");
        _progToggle = Toggle("Show &overlay (gates, items, spheres)", false, v => { _progShow = v; ProgressionChanged(); });
        m.DropDownItems.Add(_progToggle);
        m.DropDownItems.Add(new ToolStripMenuItem("&Check progression", null, (_, _) => CheckProgression(), Keys.Control | Keys.Shift | Keys.M));
        m.DropDownItems.Add(new ToolStripSeparator());
        m.DropDownItems.Add(new ToolStripMenuItem("Clear all progression &tags…", null, (_, _) => ClearProgressionTags()));
        return m;
    }

    private void InitProgression()
    {
        _canvas.ScreenOverlay = DrawProgression;
        _progTimer.Tick += (_, _) => { _progTimer.Stop(); RecomputeProgression(); _canvas.Invalidate(); };
        void onChanged()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(ProgressionChanged); } catch (InvalidOperationException) { }
        }
        ProgressionStore.Changed += onChanged;
        FormClosed += (_, _) => { ProgressionStore.Changed -= onChanged; _progTimer.Dispose(); };
    }

    /// <summary>The map or the tags changed: recompute shortly (edits come in bursts).</summary>
    private void ProgressionChanged()
    {
        if (!_progShow) { _prog = null; _canvas.Invalidate(); return; }
        _progTimer.Stop();
        _progTimer.Start();
    }

    private void RecomputeProgression()
    {
        _prog = null;
        if (_map == null || !_progShow) return;
        try
        {
            _progSpec = ProgressionStore.Load(_path);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _prog = Progression.Analyze(_map, _progSpec);
            if (sw.ElapsedMilliseconds > 1500) _status.Text = $"Progression check took {sw.ElapsedMilliseconds} ms";
        }
        catch (InvalidDataException ex) { Log(ex.Message); }
    }

    private void ShowProgressionOverlay()
    {
        if (!_progToggle.Checked) _progToggle.Checked = true; // runs ProgressionChanged through the toggle
        else ProgressionChanged();
    }

    private void CheckProgression()
    {
        if (_map == null) { Log("Open a map first."); return; }
        _progShow = true;
        if (!_progToggle.Checked) _progToggle.Checked = true;
        _progTimer.Stop();
        RecomputeProgression();
        _canvas.Invalidate();
        if (_prog is not { } p) return;
        var lines = new List<string>
        {
            $"Progression: {p.RoomSphere.Count}/{p.Graph.Rooms.Count} rooms reached from {p.Start?.Name ?? "(no start)"}, " +
            (p.Goals.Count == 0 ? "no goal set" : p.GoalReached ? "goal reachable" : "GOAL NOT REACHABLE") +
            $"; {_progSpec.Items.Count} item tag(s), {_progSpec.Gates.Count} gate tag(s)."
        };
        foreach (var (s, gained, rooms) in p.Spheres.Where(x => x.Sphere > 0 && x.Gained.Count > 0))
            lines.Add($"  Sphere {s}: {string.Join(", ", gained.Distinct())} opens {rooms.Count} room(s){(rooms.Count > 0 ? ": " + string.Join(", ", rooms.Take(8).Select(r => r.Name)) + (rooms.Count > 8 ? "…" : "") : "")}");
        foreach (var x in p.Stranded.Take(10)) lines.Add("  Stranded: " + x);
        foreach (var (item, room, why) in p.Unreachable.Take(10)) lines.Add($"  Unreachable item {item} in {room}: {why}");
        foreach (var x in p.Issues.Take(15)) lines.Add("  " + x);
        foreach (var x in p.Suggestions.Take(5)) lines.Add("  Hint: " + x);
        foreach (var l in lines) Log(l);
        _status.Text = lines[0];
    }

    private void ClearProgressionTags()
    {
        if (MessageBox.Show(this, "Remove every progression tag (items, gates, goals) of this map?", AppInfo.Title, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        ProgressionStore.Save(_path, new ProgressionSpec());
        Log("Progression tags cleared.");
    }

    // ---- right-click ----

    /// <summary>The opening of <paramref name="room"/> nearest the click (world px), if the click is close to one.</summary>
    private RoomExit? OpeningNear(Room room, PointF world)
    {
        var exits = RoomAnalysis.Build(room).Exits;
        float reach = Math.Max(24, 24 / _canvas.Zoom);
        RoomExit? best = null;
        float bestD = float.MaxValue;
        foreach (var e in exits)
        {
            var (a, b) = ExitSegment(room, e);
            float d = DistToSegment(world, a, b);
            if (d < bestD) { bestD = d; best = e; }
        }
        return bestD <= reach ? best : null;
    }

    private static (PointF A, PointF B) ExitSegment(Room room, RoomExit e) => e.Side switch
    {
        "left" => (new PointF(room.X, room.Y + e.From * 8), new PointF(room.X, room.Y + (e.To + 1) * 8)),
        "right" => (new PointF(room.X + room.W, room.Y + e.From * 8), new PointF(room.X + room.W, room.Y + (e.To + 1) * 8)),
        "top" => (new PointF(room.X + e.From * 8, room.Y), new PointF(room.X + (e.To + 1) * 8, room.Y)),
        _ => (new PointF(room.X + e.From * 8, room.Y + room.H), new PointF(room.X + (e.To + 1) * 8, room.Y + room.H)),
    };

    private static float DistToSegment(PointF p, PointF a, PointF b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float len = dx * dx + dy * dy;
        float t = len == 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len, 0, 1);
        float x = a.X + t * dx - p.X, y = a.Y + t * dy - p.Y;
        return MathF.Sqrt(x * x + y * y);
    }

    private static bool GateOn(ProgressionSpec.Gate g, Room room, RoomExit e) =>
        g.Room.Equals(room.Name, StringComparison.OrdinalIgnoreCase) && g.Side == e.Side && (g.At == null || (e.From <= g.At && g.At <= e.To));

    private void AddProgressionMenu(ContextMenuStrip menu, Room room, PointF world)
    {
        ProgressionSpec spec;
        try { spec = ProgressionStore.Load(_path); }
        catch (InvalidDataException ex) { Log(ex.Message); return; }
        var sub = new ToolStripMenuItem("Progression (metroidvania)");
        void change(string log, Action<ProgressionSpec> f)
        {
            try { ProgressionStore.Update(_path, f); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { Log("Could not save progression tags: " + ex.Message); return; }
            Log(log);
            ShowProgressionOverlay();
        }

        if (OpeningNear(room, world) is { } exit)
        {
            string where = $"{room.Name} {exit.Side} opening (cells {exit.From}-{exit.To})";
            int at = (exit.From + exit.To) / 2;
            var mine = spec.Gates.Where(g => GateOn(g, room, exit)).ToList();
            sub.DropDownItems.Add(new ToolStripMenuItem(where) { Enabled = false });
            foreach (var g in mine)
                sub.DropDownItems.Add(new ToolStripMenuItem("  " + GateText(g)) { Enabled = false });
            sub.DropDownItems.Add("Gate: needs items to pass…", null, (_, _) =>
            {
                string old = string.Join(", ", mine.FirstOrDefault(g => g.Dir == "both")?.Needs ?? new List<string>());
                if (Prompt("Items needed to pass, comma separated (a|b = either, key>=2 = a count):", old) is not { } text) return;
                var needs = ProgressionSpec.ParseNeeds(System.Text.Json.Nodes.JsonValue.Create(text));
                if (needs.Count == 0) return;
                change($"Gate on {where} needs {string.Join(" + ", needs)}.", s =>
                {
                    s.Gates.RemoveAll(g => GateOn(g, room, exit) && g.Dir == "both");
                    s.Gates.Add(new ProgressionSpec.Gate(room.Name, exit.Side, at, needs, "both", null));
                });
            });
            sub.DropDownItems.Add("One-way: exit only (can't come in here)", null, (_, _) => change($"{where} is exit-only.", s =>
            {
                s.Gates.RemoveAll(g => GateOn(g, room, exit) && g.Dir == "in");
                s.Gates.Add(new ProgressionSpec.Gate(room.Name, exit.Side, at, new List<string> { "never" }, "in", null));
            }));
            sub.DropDownItems.Add("One-way: entry only (can't leave here)", null, (_, _) => change($"{where} is entry-only.", s =>
            {
                s.Gates.RemoveAll(g => GateOn(g, room, exit) && g.Dir == "out");
                s.Gates.Add(new ProgressionSpec.Gate(room.Name, exit.Side, at, new List<string> { "never" }, "out", null));
            }));
            if (mine.Count > 0)
                sub.DropDownItems.Add("Remove gates on this opening", null, (_, _) => change($"Gates on {where} removed.", s => s.Gates.RemoveAll(g => GateOn(g, room, exit))));
            sub.DropDownItems.Add(new ToolStripSeparator());
        }
        else sub.DropDownItems.Add(new ToolStripMenuItem("(right-click near an opening in the border to gate it)") { Enabled = false });

        sub.DropDownItems.Add($"Add item picked up in {room.Name}…", null, (_, _) =>
        {
            if (Prompt($"Item the player gets in {room.Name} (an ability, key, upgrade…):", "") is not { Length: > 0 } name) return;
            name = name.Trim();
            change($"Item '{name}' tagged in {room.Name}.", s => s.Items.Add(new ProgressionSpec.Item(name, room.Name, null)));
        });
        foreach (var it in spec.Items.Where(i => i.Room.Equals(room.Name, StringComparison.OrdinalIgnoreCase)).Select(i => i.Name).Distinct().ToList())
            sub.DropDownItems.Add($"Remove item '{it}'", null, (_, _) => change($"Item '{it}' removed from {room.Name}.",
                s => s.Items.RemoveAll(i => i.Name == it && i.Room.Equals(room.Name, StringComparison.OrdinalIgnoreCase))));
        bool isGoal = spec.Goals.Any(g => g.Equals(room.Name, StringComparison.OrdinalIgnoreCase));
        sub.DropDownItems.Add(new ToolStripMenuItem($"Goal room (finishing here completes the map)", null, (_, _) => change(
            isGoal ? $"{room.Name} is no longer a goal." : $"{room.Name} is a goal.",
            s => { if (isGoal) s.Goals.RemoveAll(g => g.Equals(room.Name, StringComparison.OrdinalIgnoreCase)); else s.Goals.Add(room.Name); })) { Checked = isGoal });
        sub.DropDownItems.Add(new ToolStripSeparator());
        sub.DropDownItems.Add("Check progression", null, (_, _) => CheckProgression());
        menu.Items.Add(sub);
    }

    private static string GateText(ProgressionSpec.Gate g)
    {
        bool never = g.Needs.Count == 1 && g.Needs[0].Equals("never", StringComparison.OrdinalIgnoreCase);
        if (never) return g.Dir == "in" ? "exit only" : g.Dir == "out" ? "entry only" : "closed";
        string needs = string.Join(" + ", g.Needs);
        return g.Dir switch { "in" => needs + " (to enter)", "out" => needs + " (to leave)", _ => needs };
    }

    // ---- overlay ----

    private void DrawProgression(Graphics g, RectangleF view)
    {
        if (!_progShow || _prog is not { } p) return;
        var reachedFill = new Dictionary<int, Color>();
        using var unreached = new System.Drawing.Drawing2D.HatchBrush(System.Drawing.Drawing2D.HatchStyle.BackwardDiagonal, Color.FromArgb(150, 220, 40, 40), Color.FromArgb(40, 120, 0, 0));
        using var strandPen = new Pen(Color.FromArgb(230, 255, 150, 0), 3) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
        using var goalPen = new Pen(Color.Gold, 3);
        using var shadow = new SolidBrush(Color.FromArgb(190, 0, 0, 0));
        RectangleF Screen(Rectangle r)
        {
            var a = _canvas.ToScreen(new PointF(r.X, r.Y));
            var b = _canvas.ToScreen(new PointF(r.Right, r.Bottom));
            return RectangleF.FromLTRB(a.X, a.Y, b.X, b.Y);
        }
        void Tag(string text, float x, float y, Color color)
        {
            var size = g.MeasureString(text, ProgFont);
            g.FillRectangle(shadow, x, y, size.Width, size.Height);
            using var b = new SolidBrush(color);
            g.DrawString(text, ProgFont, b, x, y);
        }

        int maxSphere = p.RoomSphere.Count > 0 ? p.RoomSphere.Values.Max() : 0;
        foreach (var room in p.Graph.Rooms)
        {
            if (!view.IntersectsWith(room.Bounds)) continue;
            var r = Screen(room.Bounds);
            if (!p.RoomSphere.TryGetValue(room, out int sphere)) g.FillRectangle(unreached, r);
            if (p.StrandedRooms.Contains(room)) g.DrawRectangle(strandPen, r.X + 2, r.Y + 2, r.Width - 4, r.Height - 4);
            if (p.Goals.Contains(room)) g.DrawRectangle(goalPen, r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2);
            if (r.Width < 30) continue;
            float y = r.Y + 16;
            if (!p.RoomSphere.ContainsKey(room)) { Tag("UNREACHED", r.X + 2, y, Color.FromArgb(255, 120, 120)); y += 14; }
            else if (maxSphere > 0) { Tag($"S{sphere}", r.Right - 24, r.Y + 2, SphereColor(sphere, maxSphere)); }
            if (p.StrandedRooms.Contains(room)) { Tag("STRANDS", r.X + 2, y, Color.Orange); y += 14; }
            if (p.Goals.Contains(room)) { Tag("GOAL", r.X + 2, y, Color.Gold); y += 14; }
            foreach (var it in p.ItemList.Where(i => i.Room == room).GroupBy(i => i.Name))
            {
                Tag("◆ " + it.Key + (it.Count() > 1 ? " x" + it.Count() : ""), r.X + 2, y, it.First().Auto ? Color.LightSkyBlue : Color.Aquamarine);
                y += 14;
                if (y > r.Bottom - 12) break;
            }
        }

        foreach (var (o, gate) in p.GateMarks)
        {
            var room = o.Room;
            if (!view.IntersectsWith(Rectangle.Inflate(room.Bounds, 16, 16))) continue;
            var (a, b) = ExitSegment(room, o.Exit);
            var sa = _canvas.ToScreen(a); var sb = _canvas.ToScreen(b);
            bool never = gate.Needs.Any(n => n.Equals("never", StringComparison.OrdinalIgnoreCase));
            bool open = !never && Progression.Meets(gate.Needs, p.FinalInventory);
            var color = never ? Color.FromArgb(240, 255, 150, 0) : open ? Color.FromArgb(240, 80, 220, 255) : Color.FromArgb(240, 255, 70, 70);
            using var pen = new Pen(color, 6) { StartCap = System.Drawing.Drawing2D.LineCap.Flat, EndCap = System.Drawing.Drawing2D.LineCap.Flat };
            g.DrawLine(pen, sa, sb);
            if (never) DrawOneWayArrow(g, room, o.Exit, gate.Dir, sa, sb, color);
            string label = GateText(gate) + (o.Status != "connected" ? $" ({o.Status})" : "");
            float lx = (sa.X + sb.X) / 2, ly = (sa.Y + sb.Y) / 2;
            var size = g.MeasureString(label, ProgFont);
            // put the label inside the room, beside the opening
            (lx, ly) = o.Exit.Side switch
            {
                "left" => (lx + 6, ly - size.Height / 2),
                "right" => (lx - size.Width - 6, ly - size.Height / 2),
                "top" => (lx - size.Width / 2, ly + 6),
                _ => (lx - size.Width / 2, ly - size.Height - 6),
            };
            Tag(label, lx, ly, color);
        }
    }

    /// <summary>An arrow across a one-way opening pointing the way the player can go.</summary>
    private static void DrawOneWayArrow(Graphics g, Room room, RoomExit exit, string dir, PointF sa, PointF sb, Color color)
    {
        var mid = new PointF((sa.X + sb.X) / 2, (sa.Y + sb.Y) / 2);
        // outward normal of the side
        var (nx, ny) = exit.Side switch { "left" => (-1f, 0f), "right" => (1f, 0f), "top" => (0f, -1f), _ => (0f, 1f) };
        if (dir == "out") { nx = -nx; ny = -ny; } // entry only: the arrow points into the room
        const float len = 18;
        var from = new PointF(mid.X - nx * len, mid.Y - ny * len);
        var to = new PointF(mid.X + nx * len, mid.Y + ny * len);
        using var pen = new Pen(color, 3) { CustomEndCap = new System.Drawing.Drawing2D.AdjustableArrowCap(4, 4) };
        g.DrawLine(pen, from, to);
    }

    private static Color SphereColor(int sphere, int max)
    {
        if (max <= 0) return Color.White;
        float t = sphere / (float)max;
        return Color.FromArgb(255, (int)(120 + 135 * t), (int)(230 - 80 * t), (int)(140 - 60 * t));
    }
}
