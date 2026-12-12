namespace CELMapViewer;

/// <summary>PCG ▸ Generate with WFC: runs the optional external generator (DeBroglieRoomGen) and writes its rooms to the map.</summary>
public sealed partial class MainForm
{
    private void AddWfcItems(ToolStripMenuItem pcg)
    {
        var generate = new ToolStripMenuItem("Generate with W&FC…", null, (_, _) => GenerateWfc());
        pcg.DropDownItems.Add(new ToolStripSeparator());
        pcg.DropDownItems.Add(generate);
        pcg.DropDownItems.Add(new ToolStripMenuItem("WFC generator &location…", null, (_, _) => ChooseWfcExe()));
        pcg.DropDownOpening += (_, _) =>
        {
            generate.Enabled = WfcGenerator.FindExe(_settings.WfcExe) != null;
            generate.ToolTipText = generate.Enabled ? "" : $"Needs {WfcGenerator.ExeName}, a separate program. Set where it is with \"WFC generator location\".";
        };
    }

    private void ChooseWfcExe()
    {
        using var d = new OpenFileDialog { Title = $"Where is {WfcGenerator.ExeName}?", Filter = $"{WfcGenerator.ExeName}|{WfcGenerator.ExeName}", CheckFileExists = true };
        if (WfcGenerator.FindExe(_settings.WfcExe) is { } now) d.InitialDirectory = Path.GetDirectoryName(now);
        if (d.ShowDialog(this) != DialogResult.OK) return;
        _settings.WfcExe = d.FileName;
        _settings.Save();
        Log("WFC generator: " + d.FileName);
    }

    private void GenerateWfc()
    {
        if (_map == null) { Log("Open a map first; generated rooms are added to it."); return; }
        if (WfcGenerator.FindExe(_settings.WfcExe) is not { } exe) { Log($"{WfcGenerator.ExeName} wasn't found. Set it with PCG ▸ WFC generator location."); return; }
        var room = SelectedRoom();
        using var f = new WfcForm(exe, WfcGenerator.FindSamples(exe), _canvas.FgTiler, room?.Name,
            room != null ? new Size(room.Cols, room.Rows) : Size.Empty, room != null ? WfcGenerator.DoorsFor(_map, room.El) : "");
        if (f.ShowDialog(this) != DialogResult.OK || f.Result is not { } result) return;

        PushUndo();
        if (f.FillsRoom)
        {
            var r = result.Filled.First();
            var (spawns, buried) = WfcGenerator.Fill(_map, room!.El, r, f.Tile);
            RebuildRooms(keepView: true);
            MarkDirty();
            Log($"Filled room {room.Name} with WFC (seed {result.Seed})." + (r.KirbyOnly ? " It can only be finished with Kirby's float." : "") +
                (spawns > 0 ? $" {spawns} spawn(s) no longer on free ground were removed." : "") +
                (buried > 0 ? $" {buried} other entities now start inside a wall: move or delete them." : "") + " Ctrl+Z undoes it.");
            return;
        }
        var added = WfcGenerator.AddToMap(_map, result, f.Prefix, f.Tile);
        _canvas.Select(null);
        RebuildRooms(keepView: true);
        _canvas.FitRect(added.Select(l => new Rectangle(l.Int("x"), l.Int("y"), l.Int("width"), l.Int("height"))).Aggregate(Rectangle.Union));
        MarkDirty();
        int kirby = result.Filled.Count(r => r.KirbyOnly), failed = result.Rooms.Count - added.Count;
        Log($"Added {added.Count} WFC rooms (seed {result.Seed})." + (kirby > 0 ? $" {kirby} can only be finished with Kirby's float (room colour 3)." : "") +
            (failed > 0 ? $" {failed} couldn't be filled and were left out." : "") + " Ctrl+Z undoes it.");
    }
}
