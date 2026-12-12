namespace CELMapViewer;

/// <summary>Settings for the world layout generator, with a live preview of the layout the seed gives.</summary>
public sealed class WorldGenForm : Form
{
    public WorldLayout.World? World { get; private set; }
    public string Prefix => _prefix.Text.Trim().Length > 0 ? _prefix.Text.Trim() : "world";
    /// <summary>0 empty rooms, 1 walls and doorways, 2 generated terrain.</summary>
    public int Terrain => _terrain.SelectedIndex;
    public readonly TerrainOptions Options;
    public char Tile => (Options.Tile.SelectedItem as Autotiler.Tileset)?.Id ?? '1';
    public bool Replace => _replace.Checked;

    private readonly NumericUpDown _count = new() { Minimum = 1, Maximum = WorldLayout.MaxRooms, Value = 24, Width = 70 };
    private readonly NumericUpDown _seed = new() { Minimum = 0, Maximum = int.MaxValue, Width = 110 };
    private readonly CheckBox _randomSeed = new() { Text = "Random seed", AutoSize = true, Checked = true };
    private readonly Button _reroll = new() { Text = "↻", Width = 30 };
    private readonly ComboBox _layout = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly TextBox _abilities = new() { Width = 300, Text = string.Join(", ", Metroidvania.DefaultAbilities) };
    private readonly CheckBox _shortcuts = new() { Text = "Shortcuts back to each area's start", AutoSize = true, Checked = true };
    private readonly CheckBox _challenges = new() { Text = "Optional challenge paths", AutoSize = true, Checked = true };
    private readonly Label _regionsLabel = new() { Text = "Regions", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) };
    private readonly Label _help = new() { AutoSize = true, MaximumSize = new Size(440, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 10, 3, 3) };
    private readonly Button _ok = new() { Text = "Generate", DialogResult = DialogResult.OK, Width = 100 };
    private CancellationTokenSource? _work;
    private bool IsMetroidvania => _layout.SelectedIndex == 1;
    private readonly ComboBox _regions = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly CheckedListBox _chips = new() { CheckOnClick = true, MultiColumn = true, ColumnWidth = 110, Height = 96, Width = 460, BorderStyle = BorderStyle.FixedSingle };
    private readonly ComboBox _terrain = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly TextBox _prefix = new() { Text = "world", Width = 110 };
    private readonly RadioButton _beside = new() { Text = "Add beside the map's rooms", AutoSize = true, Checked = true };
    private readonly RadioButton _replace = new() { Text = "Replace all rooms", AutoSize = true };
    private readonly Panel _preview = new() { Dock = DockStyle.Fill, BackColor = Color.FromArgb(24, 26, 32) };
    private readonly Label _info = new() { AutoSize = true, Dock = DockStyle.Bottom, Padding = new Padding(6) };

    public WorldGenForm(Autotiler? fgTiler, Autotiler? bgTiler, int savedSeed, bool mapHasRooms)
    {
        Text = "Generate world layout";
        Size = new Size(1180, 720);
        MinimumSize = new Size(760, 520);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        typeof(Panel).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(_preview, true);

        _layout.Items.AddRange(new object[] { "Open world (routes, branches, shortcuts)", "Metroidvania (areas, locks, abilities, bosses)" });
        _layout.SelectedIndex = 0;
        _regions.Items.Add("Auto");
        for (int i = 1; i <= 6; i++) _regions.Items.Add(i.ToString());
        _regions.SelectedIndex = 0;
        foreach (var (label, chips) in WorldLayout.ChipGroups)
            foreach (var c in chips) _chips.Items.Add(new ChipItem(label, c), true);
        Options = new TerrainOptions(fgTiler, bgTiler);
        _terrain.Items.AddRange(new object[] { "Empty rooms", "Walls, doorways and spawns (blockout)", "Generated terrain (ground, ledges, hazards)" });
        _terrain.SelectedIndex = 2;
        void Enable() { Options.Difficulty.Enabled = Options.Bg.Enabled = _terrain.SelectedIndex == 2;
#if TOPO_AI
            Options.UseMl.Enabled = _terrain.SelectedIndex == 2; Options.MlStyle.Enabled = Options.UseMl.Enabled && Options.UseMl.Checked;
#endif
            Options.Tile.Enabled = _terrain.SelectedIndex > 0; }
        _terrain.SelectedIndexChanged += (_, _) => Enable();
        Enable();
        _seed.Value = Math.Max(0, savedSeed);
        _replace.Enabled = mapHasRooms;

        var grid = new TableLayoutPanel { Dock = DockStyle.Left, Width = 480, ColumnCount = 2, Padding = new Padding(8), AutoScroll = true };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Row(string label, Control c)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) });
            grid.Controls.Add(c);
        }
        var seedRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        seedRow.Controls.AddRange(new Control[] { _seed, _reroll, _randomSeed });
        Row("Layout", _layout);
        Row("Rooms", _count);
        Row("Seed", seedRow);
        grid.Controls.Add(_regionsLabel);
        grid.Controls.Add(_regions);
        var abilitiesLabel = new Label { Text = "Abilities, in order", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) };
        var extrasLabel = new Label { Text = "Extras", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) };
        var extras = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = Padding.Empty };
        extras.Controls.AddRange(new Control[] { _shortcuts, _challenges });
        grid.Controls.Add(abilitiesLabel);
        grid.Controls.Add(_abilities);
        grid.Controls.Add(extrasLabel);
        grid.Controls.Add(extras);
        grid.Controls.Add(new Label { Text = "Chips (in screens of 40×23 tiles)", AutoSize = true, Margin = new Padding(3, 10, 3, 3) });
        grid.SetColumnSpan(grid.Controls[^1], 2);
        grid.Controls.Add(_chips);
        grid.SetColumnSpan(_chips, 2);
        Row("Terrain", _terrain);
        Row("Difficulty", Options.Difficulty);
        Row("Tileset", Options.Tile);
        Row("Background", Options.Bg);
#if TOPO_AI
        Row("Generator", Options.UseMl);
        Row("Terrain style", Options.MlStyle);
#endif
        Row("Room name prefix", _prefix);
        var place = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = Padding.Empty };
        place.Controls.AddRange(new Control[] { _beside, _replace });
        Row("Placement", place);
        grid.Controls.Add(_help);
        grid.SetColumnSpan(_help, 2);

        void ShowLayout()
        {
            bool m = IsMetroidvania;
            foreach (Control c in new Control[] { abilitiesLabel, _abilities, extrasLabel, extras }) c.Visible = m;
            _regionsLabel.Text = m ? "Areas" : "Regions";
            _count.Minimum = m ? Metroidvania.MinRooms : 1; // raises the value when it is too low
            _count.Maximum = m ? Metroidvania.MaxRooms : WorldLayout.MaxRooms;
            _help.Text = m
                ? "Each area leads to an ability; the ability opens the way to the area's boss, and the way on needs the ability or a key the boss guards. " +
                  "All bosses beaten opens the goal. Locks, one-way doors, abilities and bosses are written to the map as progression tags " +
                  "(View ▸ Progression shows them): they are the plan for your own gates and pickups, the generated rooms don't block the player. " +
                  "Rooms that touch without a planned door stay walled off."
                : "Routes alternate between corridors, stairways, switchbacks and branch clusters; now and then a room bridges two " +
                  "rooms far apart on the route as a shortcut. Regions grow from spread-out centres and set each room's colour. " +
                  "The same seed, room count, chips and regions give the same world. Rooms that share at least 3 tiles of wall are connected.";
        }
        ShowLayout();

        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 90 };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(6) };
        buttons.Controls.AddRange(new Control[] { cancel, _ok });
        AcceptButton = _ok; CancelButton = cancel;

        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(_preview);
        right.Controls.Add(_info);
        right.Resize += (_, _) => _info.MaximumSize = new Size(right.Width, 0); // wrap long lines
        Controls.Add(right);
        Controls.Add(grid);
        Controls.Add(buttons);

        _preview.Paint += (_, e) => DrawPreview(e.Graphics);
        _preview.Resize += (_, _) => _preview.Invalidate();
        _reroll.Click += (_, _) => { _seed.Value = Random.Shared.Next(1, int.MaxValue); };
        _randomSeed.CheckedChanged += (_, _) => { if (_randomSeed.Checked) _seed.Value = Random.Shared.Next(1, int.MaxValue); };
        _seed.ValueChanged += (_, _) => Regenerate();
        _count.ValueChanged += (_, _) => Regenerate();
        _regions.SelectedIndexChanged += (_, _) => Regenerate();
        _chips.ItemCheck += (_, _) => BeginInvoke(Regenerate);
        _layout.SelectedIndexChanged += (_, _) => { ShowLayout(); Regenerate(); };
        _abilities.TextChanged += (_, _) => { if (IsMetroidvania) Regenerate(); };
        _shortcuts.CheckedChanged += (_, _) => Regenerate();
        _challenges.CheckedChanged += (_, _) => Regenerate();
        _ok.Click += (_, e) => { if (World == null) DialogResult = DialogResult.None; };
        FormClosed += (_, _) => _work?.Cancel();
        if (_randomSeed.Checked) _seed.Value = Random.Shared.Next(1, int.MaxValue);
        Regenerate();
    }

    public int Seed => (int)_seed.Value;

    private sealed record ChipItem(string Group, WorldLayout.Chip Chip)
    {
        public override string ToString() => $"{Chip} {Group[..^1].ToLowerInvariant()}";
    }

    private async void Regenerate()
    {
        _work?.Cancel();
        var chips = _chips.CheckedItems.Cast<ChipItem>().Select(c => c.Chip).ToList();
        try
        {
            if (IsMetroidvania)
            {
                // seconds for a big world, so in the background; the last change wins
                var work = _work = new CancellationTokenSource();
                World = null;
                _ok.Enabled = false;
                _info.Text = "Laying out the world…";
                _preview.Invalidate();
                var options = new Metroidvania.Options
                {
                    Rooms = (int)_count.Value, Areas = _regions.SelectedIndex, Abilities = Metroidvania.ParseAbilities(_abilities.Text),
                    Shortcuts = _shortcuts.Checked, Challenges = _challenges.Checked, Chips = chips, Seed = Seed,
                };
                WorldLayout.World world;
                try
                {
                    await Task.Delay(150, work.Token); // typing
                    world = await Task.Run(() => Metroidvania.Generate(options, work.Token), work.Token);
                }
                catch (Exception) when (work.IsCancellationRequested) { return; }
                if (work.IsCancellationRequested || IsDisposed) return;
                World = world;
                var plan = world.Plan!;
                _info.Text = $"{world.Rooms.Count} rooms, {plan.Links.Count} doors ({plan.Links.Count(l => l.Needs != null)} locked, {plan.Links.Count(l => l.OneWay)} one-way). Seed {Seed}.\n" +
                             string.Join("\n", Metroidvania.Describe(plan)) + "\n" +
                             "● start   ★ ability   ✖ boss   ◆ treasure   • strawberry   ♥ goal      Doors: white open, orange locked, blue one-way";
            }
            else
            {
                World = WorldLayout.Generate((int)_count.Value, chips, _regions.SelectedIndex, Seed);
                var rects = Enumerable.Range(0, World.Rooms.Count).Select(i => World.Pixels(i, Point.Empty)).ToList();
                _info.Text = $"{World.Rooms.Count} rooms, {World.Doorways().Count} passages, {World.Rooms.Select(r => r.Region).Distinct().Count()} regions, " +
                             $"{rects.Sum(r => r.Width / 8 * (r.Height / 8)):N0} tiles. Seed {Seed}.";
            }
        }
        catch (Exception ex)
        {
            World = null;
            _info.Text = ex.Message;
        }
        _ok.Enabled = World != null;
        _preview.Invalidate();
    }

    private void DrawPreview(Graphics g)
    {
        if (World == null || World.Rooms.Count == 0) return;
        var rects = Enumerable.Range(0, World.Rooms.Count).Select(i => World.Pixels(i, Point.Empty)).ToList();
        var u = rects.Aggregate(Rectangle.Union);
        float s = Math.Min((_preview.Width - 20f) / u.Width, (_preview.Height - 20f) / u.Height);
        float ox = (_preview.Width - u.Width * s) / 2 - u.X * s, oy = (_preview.Height - u.Height * s) / 2 - u.Y * s;
        RectangleF Map(Rectangle r) => new(ox + r.X * s, oy + r.Y * s, r.Width * s, r.Height * s);
        using var edge = new Pen(Color.FromArgb(30, 30, 36), 1);
        for (int i = 0; i < rects.Count; i++)
        {
            using var b = new SolidBrush(WorldLayout.RegionColors[World.Rooms[i].Region]);
            var r = Map(rects[i]);
            g.FillRectangle(b, r);
            g.DrawRectangle(edge, r.X, r.Y, r.Width, r.Height);
        }
        float bar = Math.Max(1.5f, 2.5f * s * 40);
        using Pen gap = new(Color.White, bar), locked = new(Color.FromArgb(255, 150, 40), bar + 1), oneWay = new(Color.FromArgb(90, 200, 255), bar + 1);
        foreach (var p in World.Doorways())
        {
            var link = World.Plan?.Links.Find(l => (l.A == p.A && l.B == p.B) || (l.A == p.B && l.B == p.A));
            var pen = link == null ? gap : link.Needs != null ? locked : link.OneWay ? oneWay : gap;
            var a = new PointF(ox + p.Gap.Left * s, oy + p.Gap.Top * s);
            var c = new PointF(ox + p.Gap.Right * s, oy + p.Gap.Bottom * s);
            // a short bar in the middle of the shared wall
            var m = new PointF((a.X + c.X) / 2, (a.Y + c.Y) / 2);
            float len = Math.Min(p.Vertical ? c.X - a.X : c.Y - a.Y, 6);
            if (pen != gap) len = Math.Min(p.Vertical ? c.X - a.X : c.Y - a.Y, 10);
            if (p.Vertical) g.DrawLine(pen, m.X - len / 2, m.Y, m.X + len / 2, m.Y);
            else g.DrawLine(pen, m.X, m.Y - len / 2, m.X, m.Y + len / 2);
        }
        if (World.Plan is { } plan)
        {
            using var font = new Font("Segoe UI Symbol", Math.Clamp(WorldLayout.ScreenH * s * 0.8f, 13, 26), GraphicsUnit.Pixel);
            using var centre = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip };
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            for (int i = 0; i < rects.Count; i++)
            {
                string mark = plan.Rooms[i].Role switch
                {
                    Metroidvania.Role.Start => "●", Metroidvania.Role.Ability => "★", Metroidvania.Role.Boss => "✖",
                    Metroidvania.Role.Treasure => "◆", Metroidvania.Role.Goal => "♥", _ => plan.Rooms[i].Berry ? "•" : "",
                };
                if (mark.Length == 0) continue;
                var r = Map(rects[i]);
                var at = new PointF(r.X + r.Width / 2, r.Y + r.Height / 2);
                g.DrawString(mark, font, Brushes.Black, at.X + 1, at.Y + 1, centre);
                g.DrawString(mark, font, Brushes.White, at.X, at.Y, centre);
            }
            return;
        }
        using var start = new SolidBrush(Color.White);
        var r0 = Map(rects[0]);
        g.FillEllipse(start, r0.X + r0.Width / 2 - 3, r0.Y + r0.Height / 2 - 3, 6, 6);
    }
}

/// <summary>Shared terrain settings: difficulty, foreground tileset (or one per region colour) and background fill.</summary>
public sealed class TerrainOptions
{
    public readonly ComboBox Difficulty = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
    public readonly ComboBox Tile = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
    public readonly ComboBox Bg = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
#if TOPO_AI
    /// <summary>Use the trained terrain model (ProceduralLevel's ONNX room generator) instead of the rule-based generator.</summary>
    public readonly CheckBox UseMl = new() { Text = "Trained model (ONNX, AI edition)", AutoSize = true };
    /// <summary>Terrain style the trained model draws: Auto takes it from the tileset, as ProceduralLevel does.</summary>
    public readonly ComboBox MlStyle = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180, DropDownWidth = 300, Enabled = false };
    /// <summary>-1 = Auto, else 0 Indoor, 1 Outdoor, 2 Open space.</summary>
    public int MlStyleIndex => MlStyle.SelectedIndex - 1;
#endif
    private const string ByRegion = "Match region colour", NoBg = "None (keep background)";
    private readonly Autotiler? _fg;

    public TerrainOptions(Autotiler? fg, Autotiler? bg)
    {
        _fg = fg;
        Difficulty.Items.AddRange(RoomTerrain.Difficulties);
        Difficulty.SelectedIndex = 1;
        Tile.Items.Add(ByRegion);
        if (fg != null) foreach (var t in fg.Tilesets.OrderBy(t => t.Id)) Tile.Items.Add(t);
        Tile.SelectedIndex = 0;
#if TOPO_AI
        MlStyle.Items.AddRange(new object[] { "Auto (from the tileset)", "Indoor (City, Old Site, Resort, Temple, Core)", "Outdoor (Prologue, Cliffside, Reflection)", "Open space (Summit, Farewell)" });
        MlStyle.SelectedIndex = 0;
        UseMl.CheckedChanged += (_, _) => MlStyle.Enabled = UseMl.Checked;
#endif
        Bg.Items.Add(NoBg);
        if (bg != null) foreach (var t in bg.Tilesets.OrderBy(t => t.Id)) Bg.Items.Add(t);
        Bg.SelectedIndex = 0;
        foreach (var c in new[] { Tile, Bg })
            c.Format += (_, e) => { if (e.ListItem is Autotiler.Tileset t) e.Value = $"{t.Id}  {t.DisplayName}"; };
    }

    public int Level => Difficulty.SelectedIndex;
    public char BgTile => (Bg.SelectedItem as Autotiler.Tileset)?.Id ?? '0';
    public string TileLabel => Tile.SelectedItem is Autotiler.Tileset t ? $"tileset {t.DisplayName}" : "tilesets by region";
    public Func<BinElement, char> TileFor => Tile.SelectedItem is Autotiler.Tileset t ? _ => t.Id : RoomTerrain.RegionTiles(_fg, '1');
}

/// <summary>Asks for terrain settings and a seed before regenerating the terrain of some rooms.</summary>
public sealed class TerrainDialog : Form
{
    public readonly TerrainOptions Options;
    private readonly NumericUpDown _seed = new() { Minimum = 0, Maximum = int.MaxValue, Width = 110 };
    public int Seed => (int)_seed.Value;

    public TerrainDialog(Autotiler? fg, Autotiler? bg, int rooms, int difficulty)
    {
        Text = rooms == 1 ? "Generate room terrain" : $"Generate terrain for {rooms} rooms";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = false;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Options = new TerrainOptions(fg, bg);
        Options.Difficulty.SelectedIndex = Math.Clamp(difficulty, 0, 3);
        _seed.Value = Random.Shared.Next(1, int.MaxValue);
        var reroll = new Button { Text = "↻", Width = 30 };
        reroll.Click += (_, _) => _seed.Value = Random.Shared.Next(1, int.MaxValue);

        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(8), Dock = DockStyle.Fill };
        void Row(string label, Control c)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) });
            grid.Controls.Add(c);
        }
        var seedRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        seedRow.Controls.AddRange(new Control[] { _seed, reroll });
        Row("Difficulty", Options.Difficulty);
        Row("Tileset", Options.Tile);
        Row("Background", Options.Bg);
#if TOPO_AI
        Row("Generator", Options.UseMl);
        Row("Terrain style", Options.MlStyle);
#endif
        Row("Seed", seedRow);
        var note = new Label
        {
            AutoSize = true, MaximumSize = new Size(330, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 10, 3, 3),
            Text = "Replaces the foreground tiles and the spawns, jump-throughs and spikes a previous run generated; " +
                   "doorways open where the room shares a wall with a neighbour. Easy needs no dash; Progressive gets harder away from the first room.",
        };
        grid.Controls.Add(note);
        grid.SetColumnSpan(note, 2);
        var ok = new Button { Text = "Generate", DialogResult = DialogResult.OK, Width = 100 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 90 };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom, Padding = new Padding(6) };
        buttons.Controls.AddRange(new Control[] { cancel, ok });
        grid.Controls.Add(buttons);
        grid.SetColumnSpan(buttons, 2);
        Controls.Add(grid);
        AcceptButton = ok; CancelButton = cancel;
    }
}
