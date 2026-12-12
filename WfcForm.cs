namespace CELMapViewer;

/// <summary>
/// Front-end for the external WFC generator (see <see cref="WfcGenerator"/>): fill the selected room, or make a layout or
/// a one-way path of rooms. On OK, <see cref="Result"/> holds the rooms to write; nothing is changed before that.
/// </summary>
public sealed class WfcForm : Form
{
    private const int FillMode = 0, LayoutMode = 1, PathMode = 2;

    public WfcResult? Result { get; private set; }
    /// <summary>The result fills the selected room instead of adding rooms.</summary>
    public bool FillsRoom => _resultMode == FillMode;
    public string Prefix => _prefix.Text.Trim();
    public char Tile => (_tile.SelectedItem as Autotiler.Tileset)?.Id ?? '1';

    private readonly string _exe;
    private readonly bool _hasRoom;
    private readonly Size _roomTiles;
    private int _resultMode = -1;
    private CancellationTokenSource? _work;

    private readonly ComboBox _mode = Drop(320);
    private readonly TextBox _samples = new() { Width = 260 };
    private readonly ComboBox _tile = Drop(200);
    private readonly TextBox _prefix = new() { Width = 120 };
    private readonly NumericUpDown _seed = new() { Minimum = 1, Maximum = int.MaxValue, Width = 110 };
    private readonly CheckBox _randomSeed = new() { Text = "New seed each time", AutoSize = true, Checked = true };
    private readonly CheckBox _madeline = new() { Text = "Madeline only (no rooms that need Kirby's float)", AutoSize = true };
    private readonly TextBox _doors = new() { Width = 320 };
    private readonly NumericUpDown _gridW = Num(1, 12, 6), _gridH = Num(1, 12, 5), _minRooms = Num(2, 60, 10), _maxRooms = Num(2, 60, 16), _roomW = Num(20, 120, 40), _roomH = Num(15, 90, 23);
    private readonly CheckBox _loops = new() { Text = "Loops between rooms", AutoSize = true, Checked = true };
    private readonly NumericUpDown _count = Num(1, 60, 20);
    private readonly NumericUpDown _climb = new() { Minimum = 0, Maximum = 1, DecimalPlaces = 2, Increment = 0.05m, Value = 0.35m, Width = 60 };
    private static readonly string[] Kinds = { "room", "corridor", "shaft", "large" };
    private readonly NumericUpDown[] _weights = { Num(0, 20, 4), Num(0, 20, 3), Num(0, 20, 2), Num(0, 20, 1) };
    private readonly List<(Func<int, bool> For, Control[] Controls)> _modeRows = new();

    private readonly Button _go = new() { Text = "Generate", Width = 100 };
    private readonly Button _stop = new() { Text = "Stop", Width = 80, Enabled = false };
    private readonly Button _use = new() { Width = 110, Enabled = false, DialogResult = DialogResult.OK };
    private readonly Label _status = new() { AutoSize = true, Dock = DockStyle.Bottom, Padding = new Padding(6) };
    private readonly Panel _preview = new() { Dock = DockStyle.Fill, BackColor = Color.FromArgb(24, 26, 32) };
    private readonly TableLayoutPanel _grid = new() { Dock = DockStyle.Left, Width = 480, ColumnCount = 2, Padding = new Padding(8), AutoScroll = true };

    private static NumericUpDown Num(int min, int max, int v) => new() { Minimum = min, Maximum = max, Value = v, Width = 60 };
    private static ComboBox Drop(int width) => new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = width };

    /// <param name="roomName">The selected room, or null: filling a room is then not offered.</param>
    /// <param name="doors">Doors found for the selected room.</param>
    public WfcForm(string exe, string? samples, Autotiler? tiler, string? roomName, Size roomTiles, string doors)
    {
        _exe = exe;
        _hasRoom = roomName != null;
        _roomTiles = roomTiles;
        Text = "Generate with WFC (DeBroglieRoomGen)";
        Size = new Size(1120, 640);
        MinimumSize = new Size(760, 480);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        typeof(Panel).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(_preview, true);

        _mode.Items.AddRange(new object[]
        {
            _hasRoom ? $"Fill room {roomName} ({roomTiles.Width}×{roomTiles.Height} tiles)" : "Fill a room (select one in the map first)",
            "Layout: connected rooms on a grid",
            "Path: one route of rooms, like a chapter",
        });
        _samples.Text = samples ?? "";
        _doors.Text = doors;
        _tile.Format += (_, e) => { if (e.ListItem is Autotiler.Tileset t) e.Value = $"{t.Id}  {t.DisplayName}"; };
        var tilesets = tiler?.Tilesets.OrderBy(t => t.Id).ToList() ?? new();
        foreach (var t in tilesets) _tile.Items.Add(t);
        if (tilesets.Count > 0) _tile.SelectedIndex = Math.Max(0, tilesets.FindIndex(t => t.Id == '1'));
        _seed.Value = Random.Shared.Next(1, int.MaxValue);

        BuildSettings();
        _mode.SelectedIndexChanged += (_, _) =>
        {
            if (Prefix is "" or "wfc" or "path") _prefix.Text = _mode.SelectedIndex == PathMode ? "path" : "wfc";
            ShowMode();
        };
        _mode.SelectedIndex = _hasRoom ? FillMode : PathMode;

        var close = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 90 };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(6) };
        buttons.Controls.AddRange(new Control[] { close, _use, _stop, _go });
        CancelButton = close;

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(_preview);
        right.Controls.Add(_status);
        right.Resize += (_, _) => _status.MaximumSize = new Size(right.Width, 0); // wrap long lines
        Controls.Add(right);
        Controls.Add(_grid);
        Controls.Add(buttons);

        _status.Text = "Generate shows the rooms here first. The map changes only when you use them.";
        _preview.Paint += (_, e) => DrawPreview(e.Graphics);
        _preview.Resize += (_, _) => _preview.Invalidate();
        _go.Click += async (_, _) => await GenerateAsync();
        _stop.Click += (_, _) => _work?.Cancel();
        FormClosing += (_, _) => _work?.Cancel();
    }

    private void BuildSettings()
    {
        _grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var browse = new Button { Text = "…", Width = 30 };
        browse.Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { Description = "Folder of sample rooms (.txt)", UseDescriptionForTitle = true, SelectedPath = _samples.Text };
            if (d.ShowDialog(this) == DialogResult.OK) _samples.Text = d.SelectedPath;
        };
        static Label Text(string s) => new() { Text = s, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) };
        void Row(string label, Control c, Func<int, bool>? onlyFor = null)
        {
            var l = Text(label);
            _grid.Controls.Add(l);
            _grid.Controls.Add(c);
            if (onlyFor != null) _modeRows.Add((onlyFor, new[] { l, c }));
        }
        static FlowLayoutPanel Flow(params Control[] parts)
        {
            var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            f.Controls.AddRange(parts);
            return f;
        }
        static bool Fill(int m) => m == FillMode;
        static bool Layout(int m) => m == LayoutMode;
        static bool Path(int m) => m == PathMode;

        Row("Make", _mode);
        Row("Sample rooms", Flow(_samples, browse));
        Row("Tileset", _tile);
        Row("Doors", _doors, Fill);
        Row("", new Label
        {
            AutoSize = true, MaximumSize = new Size(320, 0), ForeColor = SystemColors.GrayText,
            Text = "Side:first tile:length, such as W:15:3,E:auto (sides W, E, N, S). Taken from the openings in the room's border, " +
                   "else from the rooms next to it. Filling replaces the room's foreground tiles and spikes.",
        }, Fill);
        Row("Grid", Flow(_gridW, Text("×"), _gridH), Layout);
        Row("Rooms", Flow(_minRooms, Text("to"), _maxRooms), Layout);
        Row("Room size (tiles)", Flow(_roomW, Text("×"), _roomH), Layout);
        Row("", _loops, Layout);
        Row("Rooms", _count, Path);
        Row("Climb (0 to 1)", _climb, Path);
        Row("How common", Flow(Text("rooms"), _weights[0], Text("corridors"), _weights[1]), Path);
        Row("", Flow(Text("shafts"), _weights[2], Text("large rooms"), _weights[3]), Path);
        Row("", _madeline);
        Row("Seed", Flow(_seed, _randomSeed));
        Row("Room name prefix", _prefix, m => !Fill(m));
        Row("", new Label { AutoSize = true }); // the last row takes the space that is left
    }

    /// <summary>Shows the settings of the chosen mode. A result stays usable only in the mode it was made in.</summary>
    private void ShowMode()
    {
        int m = _mode.SelectedIndex;
        _grid.SuspendLayout();
        foreach (var (shown, controls) in _modeRows)
            foreach (var c in controls) c.Visible = shown(m);
        _grid.ResumeLayout();
        _grid.Enabled = _work == null;
        _stop.Enabled = _work != null;
        _go.Enabled = _work == null && (m != FillMode || _hasRoom);
        _use.Text = m == FillMode ? "Fill room" : "Add to map";
        _use.Enabled = _work == null && Result != null && _resultMode == m;
    }

    /// <summary>The command and its arguments for the current settings. Throws <see cref="ArgumentException"/> when a setting is unusable.</summary>
    private (string Command, List<string> Args) Command()
    {
        string samples = _samples.Text.Trim();
        if (!Directory.Exists(samples)) throw new ArgumentException("Choose the folder of sample rooms.");
        var a = new List<string> { "--samples", samples, "--seed", WfcGenerator.Num(_seed.Value) };
        if (_madeline.Checked) a.Add("--madeline-only");
        switch (_mode.SelectedIndex)
        {
            case FillMode:
                string doors = _doors.Text.ToUpperInvariant().Replace("AUTO", "auto").Replace(" ", "");
                if (!WfcGenerator.IsDoorList(doors)) throw new ArgumentException("Doors look like W:15:3,E:auto. Sides are W, E, N and S.");
                a.AddRange(new[] { "--width", $"{_roomTiles.Width}", "--height", $"{_roomTiles.Height}", "--doors", doors });
                return ("room", a);
            case LayoutMode:
                if (_minRooms.Value > _maxRooms.Value) throw new ArgumentException("The smallest number of rooms is above the largest.");
                if (_minRooms.Value > _gridW.Value * _gridH.Value) throw new ArgumentException($"A {_gridW.Value}×{_gridH.Value} grid can't hold {_minRooms.Value} rooms.");
                a.AddRange(new[] { "--grid", $"{_gridW.Value}x{_gridH.Value}", "--rooms", $"{_minRooms.Value}-{_maxRooms.Value}", "--room", $"{_roomW.Value}x{_roomH.Value}" });
                if (!_loops.Checked) a.Add("--no-loops");
                return ("layout", a);
            default:
                if (_weights.All(w => w.Value == 0)) throw new ArgumentException("Make at least one kind of room more common than 0.");
                a.AddRange(new[] { "--count", $"{_count.Value}", "--climb", WfcGenerator.Num(_climb.Value),
                                   "--weights", string.Join(",", Kinds.Select((k, i) => $"{k}={_weights[i].Value}")) });
                return ("path", a);
        }
    }

    private async Task GenerateAsync()
    {
        if (_work != null) return;
        if (_randomSeed.Checked && Result != null) _seed.Value = Random.Shared.Next(1, int.MaxValue);
        (string Command, List<string> Args) cmd;
        try { cmd = Command(); }
        catch (ArgumentException ex) { _status.Text = ex.Message; return; }

        using var work = new CancellationTokenSource();
        _work = work;
        int mode = _mode.SelectedIndex;
        Result = null;
        ShowMode();
        _status.Text = "Generating… Long paths can take a minute.";
        _preview.Invalidate();
        string message;
        try
        {
            var r = await WfcGenerator.RunAsync(_exe, cmd.Command, cmd.Args, work.Token);
            int filled = r.Filled.Count(), failed = r.Rooms.Count - filled, kirby = r.Filled.Count(x => x.KirbyOnly);
            if (filled > 0) { Result = r; _resultMode = mode; }
            message = $"{filled} room{(filled == 1 ? "" : "s")}, seed {r.Seed}." +
                      (kirby > 0 ? $" {kirby} can only be finished with Kirby's float (blue)." : "") +
                      (mode == PathMode && filled < _count.Value ? $" The path stopped early: {_count.Value} were asked for."
                       : failed > 0 ? $" {failed} couldn't be filled and will be left out, so a door may lead nowhere." : "");
        }
        catch (OperationCanceledException) { message = "Stopped."; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            message = ex.Message;
        }
        finally { _work = null; }
        if (IsDisposed) return;
        ShowMode();
        _status.Text = message;
        _preview.Invalidate();
    }

    private void DrawPreview(Graphics g)
    {
        if (Result == null) return;
        var rooms = Result.Filled.ToList();
        var u = rooms.Select(r => new Rectangle(r.X, r.Y, r.W, r.H)).Aggregate(Rectangle.Union);
        float s = Math.Min((_preview.Width - 20f) / u.Width, (_preview.Height - 20f) / u.Height);
        if (s <= 0) return;
        float ox = (_preview.Width - u.Width * s) / 2 - u.X * s, oy = (_preview.Height - u.Height * s) / 2 - u.Y * s;
        using var air = new SolidBrush(Color.FromArgb(52, 56, 68));
        using var kirbyAir = new SolidBrush(Color.FromArgb(38, 74, 120));
        using var solid = new SolidBrush(Color.FromArgb(196, 200, 210));
        using var spike = new SolidBrush(Color.FromArgb(240, 90, 90));
        using var spawn = new SolidBrush(Color.FromArgb(110, 230, 130));
        using var edge = new Pen(Color.FromArgb(24, 26, 32));
        foreach (var r in rooms)
        {
            g.FillRectangle(r.KirbyOnly ? kirbyAir : air, ox + r.X * s, oy + r.Y * s, r.W * s, r.H * s);
            for (int y = 0; y < r.H; y++)
                for (int x = 0; x < r.W; x++)
                {
                    char c = r.Rows[y][x];
                    if (c == '0') continue;
                    int from = x;
                    while (x + 1 < r.W && r.Rows[y][x + 1] == c) x++;
                    g.FillRectangle(c == '1' ? solid : spike, ox + (r.X + from) * s, oy + (r.Y + y) * s, (x - from + 1) * s + 0.5f, s + 0.5f);
                }
            g.DrawRectangle(edge, ox + r.X * s, oy + r.Y * s, r.W * s, r.H * s);
            float d = Math.Max(4, s * 1.5f);
            if (WfcGenerator.Footing(r) is var (px, py)) g.FillEllipse(spawn, ox + (r.X + px + 0.5f) * s - d / 2, oy + (r.Y + py + 0.5f) * s - d / 2, d, d);
        }
    }
}
