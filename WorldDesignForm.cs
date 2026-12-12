using System.Drawing.Drawing2D;

namespace CELMapViewer;

/// <summary>What the world design window needs from the main window.</summary>
public sealed class WorldDesignHost
{
    public required Func<MapBin?> Map;
    public required Action PushUndo;
    /// <summary>After an edit: rebuild the editor's rooms and mark the map dirty.</summary>
    public required Action Changed;
    public required Action<BinElement> OpenRoom;
    public required Action Undo, Redo, GenerateWorld;
    public required Func<BinElement?> SelectedRoom;
    public required Action<BinElement> GenerateTerrain;
    public required Action<string> Log;
}

/// <summary>
/// World design view: the whole map as region-coloured room blocks. Pick a chip (a room size in screens) and a
/// region colour, then click to place rooms; a new room snaps flush against its neighbours, and rooms that share
/// a wall are connected (white bars). Drag to move, Shift+click to recolour, double-click to open in the editor.
/// </summary>
public sealed class WorldDesignForm : Form
{
    private readonly WorldDesignHost _host;
    private readonly ListBox _chips = new() { Dock = DockStyle.Fill, IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 26, BorderStyle = BorderStyle.None };
    private readonly FlowLayoutPanel _swatches = new() { Dock = DockStyle.Top, Height = 64, Padding = new Padding(4) };
    private readonly CheckBox _names = new() { Text = "Room names", Checked = true, AutoSize = true };
    private readonly CheckBox _grid = new() { Text = "Screen grid", Checked = true, AutoSize = true };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, AutoSize = false, Height = 22, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(6, 0, 0, 0) };
    private readonly WorldView _view;
    private int _region = 1;

    public WorldDesignForm(WorldDesignHost host)
    {
        _host = host;
        Text = "World design — " + AppInfo.Title;
        Size = new Size(1100, 760);
        MinimumSize = new Size(640, 420);
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        Icon = AppInfo.LoadIcon() ?? SystemIcons.Application;

        _view = new WorldView(this) { Dock = DockStyle.Fill };

        _chips.Items.Add("Select / move");
        foreach (var (label, chips) in WorldLayout.ChipGroups)
            foreach (var c in chips) _chips.Items.Add(new ChipEntry(label, c));
        _chips.SelectedIndex = 1;
        _chips.DrawItem += DrawChip;
        _chips.SelectedIndexChanged += (_, _) => { _view.Invalidate(); _view.Focus(); };

        for (int i = 0; i < WorldLayout.RegionColors.Length; i++)
        {
            int idx = i;
            var b = new Swatch(WorldLayout.RegionColors[i], () => _region == idx) { Width = 24, Height = 24, Margin = new Padding(2) };
            new ToolTip().SetToolTip(b, $"{WorldLayout.RegionNames[i]} region (room colour {i})");
            b.Click += (_, _) => { _region = idx; foreach (Control s in _swatches.Controls) s.Invalidate(); _chips.Invalidate(); _view.Focus(); };
            _swatches.Controls.Add(b);
        }

        var fit = new Button { Text = "Fit map", Dock = DockStyle.Top, Height = 28 };
        fit.Click += (_, _) => { _view.Fit(); _view.Focus(); };
        var gen = new Button { Text = "Generate world…", Dock = DockStyle.Top, Height = 28 };
        gen.Click += (_, _) => _host.GenerateWorld();
        _names.CheckedChanged += (_, _) => _view.Invalidate();
        _grid.CheckedChanged += (_, _) => _view.Invalidate();
        var toggles = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 48, FlowDirection = FlowDirection.TopDown, Padding = new Padding(4) };
        toggles.Controls.AddRange(new Control[] { _names, _grid });
        var help = new Label
        {
            Dock = DockStyle.Bottom, AutoSize = false, Height = 150, Padding = new Padding(6), ForeColor = SystemColors.GrayText,
            Text = "Click: place the chip (it snaps against nearby rooms; a shared wall of 3+ tiles is a passage).\n" +
                   "Drag a room: move it. Alt: no snapping.\nShift+click: recolour to the region.\n" +
                   "Double-click: open in the editor.\nDel: delete room. Esc: select / move.\n" +
                   "Wheel: zoom. Middle or right drag: pan.",
        };
        var left = new Panel { Dock = DockStyle.Left, Width = 210 };
        left.Controls.Add(_chips);
        left.Controls.Add(new Label { Text = "Room chip (screens)", Dock = DockStyle.Top, Height = 20, Padding = new Padding(4, 4, 0, 0) });
        left.Controls.Add(_swatches);
        left.Controls.Add(new Label { Text = "Region colour", Dock = DockStyle.Top, Height = 20, Padding = new Padding(4, 4, 0, 0) });
        left.Controls.Add(toggles);
        left.Controls.Add(gen);
        left.Controls.Add(fit);
        left.Controls.Add(help);
        Controls.Add(_view);
        Controls.Add(left);
        Controls.Add(_status);

        KeyDown += OnKeys;
        Shown += (_, _) => { _view.Fit(); _view.Focus(); };
    }

    /// <summary>A colour swatch that paints its own colour (the theme recolours buttons).</summary>
    private sealed class Swatch : Control
    {
        private readonly Color _color;
        private readonly Func<bool> _selected;
        public Swatch(Color color, Func<bool> selected) { _color = color; _selected = selected; DoubleBuffered = true; Cursor = Cursors.Hand; }
        protected override void OnPaint(PaintEventArgs e)
        {
            using var b = new SolidBrush(_color);
            e.Graphics.FillRectangle(b, ClientRectangle);
            bool sel = _selected();
            using var p = new Pen(sel ? Color.White : Color.FromArgb(90, 0, 0, 0), sel ? 3 : 1);
            e.Graphics.DrawRectangle(p, sel ? 1 : 0, sel ? 1 : 0, Width - (sel ? 3 : 1), Height - (sel ? 3 : 1));
        }
    }

    private sealed record ChipEntry(string Group, WorldLayout.Chip Chip);

    private WorldLayout.Chip? CurrentChip => (_chips.SelectedItem as ChipEntry)?.Chip;

    /// <summary>The main window's map changed (undo, edits, another map).</summary>
    public void MapChanged() => _view.Invalidate();

    /// <summary>Frames the whole map (after a world was generated).</summary>
    public void FitView() => _view.Fit();

    private void SetStatus(string s) => _status.Text = s;

    private void OnKeys(object? sender, KeyEventArgs e)
    {
        if (_chips.Focused && e.KeyCode is Keys.Up or Keys.Down) return;
        switch (e.KeyCode)
        {
            case Keys.Z when e.Control: _host.Undo(); break;
            case Keys.Y when e.Control: _host.Redo(); break;
            case Keys.Escape: _chips.SelectedIndex = 0; break;
            case Keys.Delete: _view.DeleteSelected(); break;
            case Keys.D0 when e.Control: _view.Fit(); break;
            default: return;
        }
        e.Handled = e.SuppressKeyPress = true;
    }

    private void DrawChip(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        e.DrawBackground();
        var item = _chips.Items[e.Index];
        using var fore = new SolidBrush(e.ForeColor);
        if (item is ChipEntry c)
        {
            float u = 5;
            var r = new RectangleF(e.Bounds.X + 6, e.Bounds.Y + (e.Bounds.Height - c.Chip.H * u * 0.575f) / 2, c.Chip.W * u, c.Chip.H * u * 0.575f);
            using var b = new SolidBrush(WorldLayout.RegionColors[_region]);
            e.Graphics.FillRectangle(b, r);
            e.Graphics.DrawString($"{c.Chip}  {c.Group[..^1].ToLowerInvariant()}  ({c.Chip.W * 40}×{c.Chip.H * 23})", e.Font!, fore, e.Bounds.X + 40, e.Bounds.Y + 5);
        }
        else e.Graphics.DrawString(item.ToString(), e.Font!, fore, e.Bounds.X + 6, e.Bounds.Y + 5);
        e.DrawFocusRectangle();
    }

    // ---- the view ----

    private sealed class WorldView : Control
    {
        private readonly WorldDesignForm _f;
        private float _scale = 0.05f;        // screen px per world px
        private PointF _origin;              // world point at the top-left
        private Point _down, _last;
        private bool _panning, _moved;
        private BinElement? _drag, _selected;
        private Point _dragStart, _dragOffset;
        private PointF? _hover;

        public WorldView(WorldDesignForm f)
        {
            _f = f;
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = Color.FromArgb(22, 24, 30);
        }

        private MapBin? Map => _f._host.Map();
        private List<BinElement> Levels => Map is { } m ? MapModel.Levels(m).Children : new();
        private static Rectangle RectOf(BinElement l) => new(l.Int("x"), l.Int("y"), l.Int("width"), l.Int("height"));
        private PointF ToWorld(Point p) => new(_origin.X + p.X / _scale, _origin.Y + p.Y / _scale);
        private RectangleF ToScreen(Rectangle r) => new((r.X - _origin.X) * _scale, (r.Y - _origin.Y) * _scale, r.Width * _scale, r.Height * _scale);
        private BinElement? LevelAt(PointF w) => Levels.LastOrDefault(l => RectOf(l).Contains(Point.Truncate(w)));
        private int SnapPx => Math.Max(16, (int)(14 / _scale));

        public void Fit()
        {
            var levels = Levels;
            var u = levels.Count == 0 ? new Rectangle(0, 0, 8 * WorldLayout.ScreenW, 6 * WorldLayout.ScreenH) : levels.Select(RectOf).Aggregate(Rectangle.Union);
            u.Inflate(WorldLayout.ScreenW, WorldLayout.ScreenH);
            _scale = Math.Clamp(Math.Min(Width / (float)u.Width, Height / (float)u.Height), 0.002f, 1f);
            _origin = new PointF(u.X + u.Width / 2f - Width / 2f / _scale, u.Y + u.Height / 2f - Height / 2f / _scale);
            Invalidate();
        }

        /// <summary>Where the current chip would go with the mouse at <paramref name="w"/>: snapped to the screen grid, then to nearby rooms.</summary>
        private Rectangle? Ghost(PointF w)
        {
            if (_f.CurrentChip is not { } chip) return null;
            var size = chip.Pixels;
            var r = new Rectangle(MapModel.Snap8(w.X - size.Width / 2f), MapModel.Snap8(w.Y - size.Height / 2f), size.Width, size.Height);
            if ((ModifierKeys & Keys.Alt) == 0)
            {
                var at = WorldLayout.SnapToEdges(r, Levels.Select(RectOf), SnapPx);
                r.Location = new Point(MapModel.Snap8(at.X), MapModel.Snap8(at.Y));
            }
            return r;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var before = ToWorld(e.Location);
            _scale = Math.Clamp(_scale * (e.Delta > 0 ? 1.2f : 1 / 1.2f), 0.002f, 1f);
            _origin = new PointF(before.X - e.X / _scale, before.Y - e.Y / _scale);
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            _down = _last = e.Location;
            _moved = false;
            if (e.Button is MouseButtons.Middle or MouseButtons.Right) { _panning = true; return; }
            if (e.Button != MouseButtons.Left || Map is not { } map) return;
            var w = ToWorld(e.Location);
            var hit = LevelAt(w);
            if (hit != null && (ModifierKeys & Keys.Shift) != 0)
            {
                _f._host.PushUndo();
                hit.Set("c", _f._region);
                hit.Remove("color");
                _f._host.Changed();
                Invalidate();
                return;
            }
            if (hit != null)
            {
                _selected = _drag = hit;
                _dragStart = Point.Truncate(w);
                _dragOffset = Point.Empty;
                _f.SetStatus($"{ShortName(hit)}: {hit.Int("width") / 8}×{hit.Int("height") / 8} tiles, region {WorldLayout.RegionNames[Math.Clamp(hit.Int("c"), 0, 6)]}, " +
                             $"{Passages(hit).Count} passage(s)");
                Invalidate();
                return;
            }
            if (Ghost(w) is { } g)
            {
                if (Levels.Select(RectOf).Any(o => o.IntersectsWith(g))) { _f.SetStatus("That spot overlaps a room."); return; }
                _f._host.PushUndo();
                string prefix = WorldLayout.RegionNames[_f._region].ToLowerInvariant();
                var level = MapModel.NewLevel(NextName(map, prefix), g.X, g.Y, g.Width, g.Height);
                level.Set("c", _f._region);
                MapModel.Levels(map).Children.Add(level);
                _selected = level;
                _f._host.Changed();
                _f.SetStatus($"Placed {ShortName(level)} ({g.Width / 8}×{g.Height / 8} tiles) with {Passages(level).Count} passage(s).");
                Invalidate();
            }
            else { _selected = null; Invalidate(); }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var w = ToWorld(e.Location);
            if (Math.Abs(e.X - _down.X) + Math.Abs(e.Y - _down.Y) > 3) _moved = true;
            if (_panning)
            {
                _origin = new PointF(_origin.X - (e.X - _last.X) / _scale, _origin.Y - (e.Y - _last.Y) / _scale);
                _last = e.Location;
                Invalidate();
                return;
            }
            if (_drag != null && _moved)
            {
                var b = RectOf(_drag);
                var r = new Rectangle(b.X + MapModel.Snap8(w.X - _dragStart.X), b.Y + MapModel.Snap8(w.Y - _dragStart.Y), b.Width, b.Height);
                if ((ModifierKeys & Keys.Alt) == 0)
                {
                    var at = WorldLayout.SnapToEdges(r, Levels.Where(l => l != _drag).Select(RectOf), SnapPx);
                    r.Location = new Point(MapModel.Snap8(at.X), MapModel.Snap8(at.Y));
                }
                _dragOffset = new Point(r.X - b.X, r.Y - b.Y);
                Invalidate();
                return;
            }
            _hover = w;
            Cursor = LevelAt(w) != null ? Cursors.Hand : _f.CurrentChip != null ? Cursors.Cross : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_panning)
            {
                _panning = false;
                if (!_moved && e.Button == MouseButtons.Right) ShowMenu(e.Location);
                return;
            }
            if (_drag != null && _moved && _dragOffset != Point.Empty)
            {
                var b = RectOf(_drag); b.Offset(_dragOffset);
                var drag = _drag;
                if ((ModifierKeys & Keys.Alt) == 0 && Levels.Any(l => l != drag && RectOf(l).IntersectsWith(b) && !RectOf(l).IntersectsWith(RectOf(drag))))
                    _f.SetStatus("Rooms can't overlap there (hold Alt to drop it anyway).");
                else
                {
                    _f._host.PushUndo();
                    drag.Set("x", b.X);
                    drag.Set("y", b.Y);
                    _f._host.Changed();
                    _f.SetStatus($"Moved {ShortName(drag)}; {Passages(drag).Count} passage(s).");
                }
            }
            _drag = null;
            _dragOffset = Point.Empty;
            Invalidate();
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && LevelAt(ToWorld(e.Location)) is { } l) _f._host.OpenRoom(l);
        }

        protected override void OnMouseLeave(EventArgs e) { _hover = null; Invalidate(); }

        private void ShowMenu(Point at)
        {
            var l = LevelAt(ToWorld(at));
            if (l == null) return;
            _selected = l;
            var m = new ContextMenuStrip();
            m.Items.Add("Open in editor", null, (_, _) => _f._host.OpenRoom(l));
            m.Items.Add($"Set region to {WorldLayout.RegionNames[_f._region]}", null, (_, _) =>
            {
                _f._host.PushUndo(); l.Set("c", _f._region); l.Remove("color"); _f._host.Changed(); Invalidate();
            });
            m.Items.Add("Generate terrain…", null, (_, _) => { _f._host.GenerateTerrain(l); Invalidate(); });
            var walled = Levels.Where(o => o != l && WorldLayout.IsSealed(l, o)).ToList();
            if (walled.Count > 0)
            {
                var open = new ToolStripMenuItem("Allow a doorway to");
                foreach (var o in walled)
                    open.DropDownItems.Add(ShortName(o), null, (_, _) =>
                    {
                        _f._host.PushUndo(); WorldLayout.Unseal(l, o); _f._host.Changed(); Invalidate();
                        _f.SetStatus($"{ShortName(l)} and {ShortName(o)} may connect now; generate their terrain again (or carve it) to open the wall.");
                    });
                m.Items.Add(open);
            }
            m.Items.Add("Delete room…", null, (_, _) => DeleteSelected());
            m.Show(this, at);
        }

        public void DeleteSelected()
        {
            if (_selected is not { } l || Map is not { } map) return;
            int stuff = (l.Child("entities")?.Children.Count ?? 0) + (l.Child("triggers")?.Children.Count ?? 0) + (new Room(l).Grid(true).Serialize().Length > 0 ? 1 : 0);
            if (stuff > 0 && MessageBox.Show(this, $"Delete {ShortName(l)} and everything in it? (Ctrl+Z undoes it.)", AppInfo.Title,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _f._host.PushUndo();
            MapModel.Levels(map).Children.Remove(l);
            _selected = null;
            _f._host.Changed();
            Invalidate();
        }

        private readonly Dictionary<BinElement, (string Text, Bitmap? Image)> _terrain = new();

        /// <summary>One pixel per foreground tile, cached until the room's tiles change.</summary>
        private Bitmap? Terrain(BinElement l)
        {
            string text = l.Child("solids")?.Str("innerText") ?? "";
            if (_terrain.TryGetValue(l, out var c) && ReferenceEquals(c.Text, text)) return c.Image;
            c.Image?.Dispose();
            var img = new Room(l).QuickFg;
            _terrain[l] = (text, img);
            if (_terrain.Count > 4096) { foreach (var v in _terrain.Values) v.Image?.Dispose(); _terrain.Clear(); }
            return img;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) foreach (var v in _terrain.Values) v.Image?.Dispose();
            base.Dispose(disposing);
        }

        private static string ShortName(BinElement l) { string n = l.Str("name"); return n.StartsWith("lvl_") ? n[4..] : n; }

        private static string NextName(MapBin map, string prefix)
        {
            var names = MapModel.Levels(map).Children.Select(ShortName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; ; i++)
                if (!names.Contains($"{prefix}-{i:00}")) return MapModel.UniqueName(map, $"{prefix}-{i:00}");
        }

        private List<WorldLayout.Passage> Passages(BinElement l)
        {
            var b = RectOf(l);
            return Levels.Where(o => o != l && !WorldLayout.IsSealed(l, o)).Select(o => WorldLayout.Contact(b, RectOf(o))).OfType<WorldLayout.Passage>().ToList();
        }

        protected override void OnPaint(PaintEventArgs pe)
        {
            var g = pe.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            var levels = Levels;
            var view = new RectangleF(_origin.X, _origin.Y, Width / _scale, Height / _scale);

            if (_f._grid.Checked && WorldLayout.ScreenW * _scale >= 6)
            {
                using var gp = new Pen(Color.FromArgb(34, 38, 46));
                float x0 = MathF.Floor(view.Left / WorldLayout.ScreenW) * WorldLayout.ScreenW;
                for (float x = x0; x < view.Right; x += WorldLayout.ScreenW) g.DrawLine(gp, (x - _origin.X) * _scale, 0, (x - _origin.X) * _scale, Height);
                float y0 = MathF.Floor(view.Top / WorldLayout.ScreenH) * WorldLayout.ScreenH;
                for (float y = y0; y < view.Bottom; y += WorldLayout.ScreenH) g.DrawLine(gp, 0, (y - _origin.Y) * _scale, Width, (y - _origin.Y) * _scale);
            }

            var rects = levels.Select(RectOf).ToList();
            var dragIndex = _drag != null ? levels.IndexOf(_drag) : -1;
            if (dragIndex >= 0) { var d = rects[dragIndex]; d.Offset(_dragOffset); rects[dragIndex] = d; }
            var editorRoom = _f._host.SelectedRoom();
            using var edge = new Pen(Color.FromArgb(18, 20, 24));
            for (int i = 0; i < levels.Count; i++)
            {
                var r = ToScreen(rects[i]);
                if (!r.IntersectsWith(ClientRectangle)) continue;
                var col = WorldLayout.RegionOf(levels[i]);
                using var b = new SolidBrush(i == dragIndex ? Color.FromArgb(170, col) : col);
                g.FillRectangle(b, r);
                // a hint of the room's terrain when zoomed in
                if (r.Width > 120 && Terrain(levels[i]) is { } q)
                {
                    using var ia = new System.Drawing.Imaging.ImageAttributes();
                    ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix00 = 0, Matrix11 = 0, Matrix22 = 0, Matrix33 = 0.35f });
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.DrawImage(q, Rectangle.Round(r), 0, 0, q.Width, q.Height, GraphicsUnit.Pixel, ia);
                }
                g.DrawRectangle(edge, r.X, r.Y, r.Width, r.Height);
            }

            float bar = Math.Max(2, 24 * _scale);
            using var gap = new Pen(Color.FromArgb(235, 255, 255, 255), bar);
            foreach (var p in WorldLayout.Passages(rects))
            {
                if (WorldLayout.IsSealed(levels[p.A], levels[p.B])) continue;
                float len = Math.Min((p.Vertical ? p.Gap.Width : p.Gap.Height) * _scale, Math.Max(8, 48 * _scale));
                float mx = (p.Gap.Left + p.Gap.Right) / 2f, my = (p.Gap.Top + p.Gap.Bottom) / 2f;
                var s = new PointF((mx - _origin.X) * _scale, (my - _origin.Y) * _scale);
                if (p.Vertical) g.DrawLine(gap, s.X - len / 2, s.Y, s.X + len / 2, s.Y);
                else g.DrawLine(gap, s.X, s.Y - len / 2, s.X, s.Y + len / 2);
            }

            using var sel = new Pen(Color.White, 2);
            using var ed = new Pen(Color.Gold, 2) { DashStyle = DashStyle.Dash };
            for (int i = 0; i < levels.Count; i++)
            {
                if (levels[i] == _selected) { var r = ToScreen(rects[i]); g.DrawRectangle(sel, r.X, r.Y, r.Width, r.Height); }
                if (levels[i] == editorRoom) { var r = ToScreen(rects[i]); r.Inflate(3, 3); g.DrawRectangle(ed, r.X, r.Y, r.Width, r.Height); }
            }

            if (_f._names.Checked)
            {
                using var font = new Font("Segoe UI", 8f);
                using var shadow = new SolidBrush(Color.FromArgb(160, 0, 0, 0));
                for (int i = 0; i < levels.Count; i++)
                {
                    var r = ToScreen(rects[i]);
                    string n = ShortName(levels[i]);
                    var sz = g.MeasureString(n, font);
                    if (sz.Width > r.Width - 4 || sz.Height > r.Height - 2 || !r.IntersectsWith(ClientRectangle)) continue;
                    g.DrawString(n, font, shadow, r.X + 3, r.Y + 3);
                    g.DrawString(n, font, Brushes.White, r.X + 2, r.Y + 2);
                }
            }

            if (_drag == null && _hover is { } h && LevelAt(h) == null && Ghost(h) is { } ghost)
            {
                bool bad = levels.Select(RectOf).Any(o => o.IntersectsWith(ghost));
                var r = ToScreen(ghost);
                var c = bad ? Color.IndianRed : WorldLayout.RegionColors[_f._region];
                using var b = new SolidBrush(Color.FromArgb(110, c));
                using var p = new Pen(Color.FromArgb(230, c), 2) { DashStyle = DashStyle.Dash };
                g.FillRectangle(b, r);
                g.DrawRectangle(p, r.X, r.Y, r.Width, r.Height);
                if (!bad)
                    foreach (var o in levels.Select(RectOf))
                        if (WorldLayout.Contact(ghost, o) is { } pa)
                        {
                            var a = new PointF((pa.Gap.Left - _origin.X) * _scale, (pa.Gap.Top - _origin.Y) * _scale);
                            var z = new PointF((pa.Gap.Right - _origin.X) * _scale, (pa.Gap.Bottom - _origin.Y) * _scale);
                            g.DrawLine(gap, a, z);
                        }
            }

            if (levels.Count == 0)
                TextRenderer.DrawText(g, Map == null ? "Open a map first." : "Pick a chip and click to place the first room, or use Generate world…",
                    Font, ClientRectangle, Color.Gainsboro, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }
}
