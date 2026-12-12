namespace CELMapViewer;

/// <summary>World design view, the world layout generator and Metroidvania Studio JSON import/export.</summary>
public sealed partial class MainForm
{
    private WorldDesignForm? _worldForm;

    private ToolStripMenuItem BuildMetroidvaniaStudioMenu()
    {
        var m = new ToolStripMenuItem("&Metroidvania Studio JSON");
        m.DropDownItems.Add(new ToolStripMenuItem("&Import rooms…", null, (_, _) => ImportStudioJson()));
        m.DropDownItems.Add(new ToolStripMenuItem("&Export map…", null, (_, _) => ExportStudioJson()));
        return m;
    }

    private void ShowWorldDesign()
    {
        if (_map == null) { Log("Open a map first."); return; }
        if (_worldForm is { IsDisposed: false }) { _worldForm.Activate(); return; }
        _worldForm = new WorldDesignForm(new WorldDesignHost
        {
            Map = () => _map,
            PushUndo = PushUndo,
            Changed = () => { RebuildRooms(keepView: true); MarkDirty(); },
            OpenRoom = level =>
            {
                if (_canvas.Rooms.FirstOrDefault(r => r.El == level) is not { } room) return;
                _canvas.Select(Selection.OfRoom(room));
                _canvas.FocusRoom(room);
                SelectRoomInList(room);
                Activate();
            },
            Undo = Undo,
            Redo = Redo,
            GenerateWorld = GenerateWorld,
            SelectedRoom = () => SelectedRoom()?.El,
            GenerateTerrain = level => GenerateTerrain(new[] { level }),
            Log = Log,
        });
        _worldForm.FormClosed += (_, _) => _worldForm = null;
        _worldForm.Show(this);
    }

    private int _lastWorldSeed;

    private void GenerateWorld()
    {
        if (_map == null) { Log("Open a map first."); return; }
        IWin32Window owner = _worldForm is { IsDisposed: false, Visible: true } wf ? wf : this;
        using var f = new WorldGenForm(_canvas.FgTiler, _canvas.BgTiler, _lastWorldSeed, MapModel.Levels(_map).Children.Count > 0);
        if (f.ShowDialog(owner) != DialogResult.OK || f.World is not { } world) return;
        if (f.Replace && MessageBox.Show(owner, $"Remove all {MapModel.Levels(_map).Children.Count} rooms and generate {world.Rooms.Count} new ones? (Ctrl+Z undoes it.)",
                AppInfo.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _lastWorldSeed = f.Seed;
        PushUndo(withTags: world.Plan != null);
        if (f.Replace) MapModel.Levels(_map).Children.Clear();
        var origin = WorldLayout.OriginBeside(_map);
        var added = WorldLayout.AddToMap(_map, world, origin, f.Prefix, f.Terrain == 1, f.Tile);
#if TOPO_AI
        if (f.Terrain == 2 && f.Options.UseMl.Checked) MlTerrain.Fill(_map, added, f.Seed, f.Options.TileFor, f.Options.BgTile, f.Options.MlStyleIndex);
        else
#endif
        if (f.Terrain == 2) RoomTerrain.Fill(_map, added, f.Options.Level, f.Seed, f.Options.TileFor, f.Options.BgTile);
        if (world.Plan != null)
        {
            if (f.Terrain > 0) Metroidvania.PlaceCollectibles(_map, world, added);
            Metroidvania.SaveTags(_path, world, added, f.Prefix, f.Replace);
        }
        _canvas.Select(null);
        RebuildRooms(keepView: true);
        var u = added.Select(l => new Rectangle(l.Int("x"), l.Int("y"), l.Int("width"), l.Int("height"))).Aggregate(Rectangle.Union);
        _canvas.FitRect(u);
        MarkDirty();
        _worldForm?.FitView();
        Log($"Generated a world of {added.Count} rooms (seed {f.Seed}, {world.Rooms.Select(r => r.Region).Distinct().Count()} regions){f.Terrain switch { 1 => " with blocked-out walls and spawns", 2 => $" with {RoomTerrain.Difficulties[f.Options.Level].ToLowerInvariant()} terrain ({f.Options.TileLabel})", _ => "" }}.");
        if (world.Plan is { } plan)
        {
            foreach (var line in Metroidvania.Describe(plan)) Log("  " + line);
            if (f.Terrain == 0) Log("  Progression not checked: empty rooms have no walls yet. Generate terrain, then run the progression check.");
            else Log(Metroidvania.Check(world, added, movement: false) is var check && check == "ok"
                ? "  Progression check: every room, item and the goal can be reached, and the player can't get stuck. The locks are tags: build the gates and pickups they describe."
                : "  Progression check: " + check);
        }
    }

    private int _lastTerrainDifficulty = 1;

    /// <summary>Room ▸ Generate terrain: the Room tool's selected rooms, else the selected room.</summary>
    private void GenerateTerrainForSelection()
    {
        var rooms = _canvas.RoomSet.Count > 0 ? _canvas.RoomSet.Select(r => r.El).ToList() : SelectedRoom() is { } r ? new List<BinElement> { r.El } : new();
        if (rooms.Count == 0) { Log("Select a room first (Shift+click with the Room tool selects several)."); return; }
        GenerateTerrain(rooms);
    }

    private void GenerateTerrain(IReadOnlyList<BinElement> levels)
    {
        if (_map == null || levels.Count == 0) return;
        IWin32Window owner = _worldForm is { IsDisposed: false, ContainsFocus: true } wf ? wf : this;
        using var d = new TerrainDialog(_canvas.FgTiler, _canvas.BgTiler, levels.Count, _lastTerrainDifficulty);
        if (d.ShowDialog(owner) != DialogResult.OK) return;
        _lastTerrainDifficulty = d.Options.Level;
        PushUndo();
        var all = MapModel.Levels(_map).Children;
        var ordered = all.Where(levels.Contains).ToList();
#if TOPO_AI
        if (d.Options.UseMl.Checked)
        {
            var (n, ok) = MlTerrain.Fill(_map, ordered, d.Seed, d.Options.TileFor, d.Options.BgTile, d.Options.MlStyleIndex);
            RebuildRooms(keepView: true);
            MarkDirty();
            Log($"Generated terrain for {n} room(s) with the trained model ({MlTerrain.StyleName(d.Options.MlStyleIndex)}, seed {d.Seed}); {ok} with every exit reachable. Ctrl+Z undoes it.");
            return;
        }
#endif
        var forms = RoomTerrain.Fill(_map, ordered, d.Options.Level, d.Seed, d.Options.TileFor, d.Options.BgTile);
        RebuildRooms(keepView: true);
        MarkDirty();
        string names = ordered.Count == 1 ? ordered[0].Str("name") : $"{ordered.Count} rooms";
        Log($"Generated terrain for {names}: {string.Join(", ", forms.Distinct())} ({RoomTerrain.Difficulties[d.Options.Level].ToLowerInvariant()}, {d.Options.TileLabel}, seed {d.Seed}). Ctrl+Z undoes it.");
    }

#if TOPO_AI
    /// <summary>
    /// Room ▸ Regenerate surface detail: the trained model roughens the wall faces of the selected rooms (or the whole map
    /// when none are selected) without changing their shape, route, entities or tilesets (see <see cref="MlTerrain.RegenerateMap"/>).
    /// Vanilla chapter files use their chapter's style. Runs in the background; one Ctrl+Z undoes it.
    /// </summary>
    private async void RegenerateSurfaceForSelection()
    {
        if (_map == null) return;
        var map = _map;
        var picked = _canvas.RoomSet.Count > 0 ? _canvas.RoomSet.Select(r => r.El).ToList() : SelectedRoom() is { } r ? new List<BinElement> { r.El } : null;
        int total = picked?.Count ?? MapModel.Levels(map).Children.Count;
        if (picked == null && MessageBox.Show(this, $"No room is selected. Regenerate the surface detail of all {total} rooms?", "Regenerate surface detail",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        PushUndo();
        int seed = Random.Shared.Next(1, int.MaxValue), done = 0;
        var style = _path != null ? MlTerrain.VanillaStyle(_path) : null;
        Enabled = false;
        UseWaitCursor = true;
        List<MlTerrain.RoomOutcome> res;
        try
        {
            res = await Task.Run(() => MlTerrain.RegenerateMap(map, style, seed, onRoom: o =>
                BeginInvoke(() => _status.Text = $"Regenerating surface detail: {++done}/{total} rooms ({o.Room}: {o.Status})"), only: picked));
        }
        finally
        {
            UseWaitCursor = false;
            Enabled = true;
        }
        RebuildRooms(keepView: true);
        MarkDirty();
        int g = res.Count(o => o.Status == "regenerated"), k = res.Count(o => o.Status == "kept"), f = res.Count(o => o.Status == "failed");
        Log($"Regenerated surface detail of {res.Count} room(s) (seed {seed}): {g} changed, {k} with nothing to change, {f} kept as authored. Ctrl+Z undoes it.");
        foreach (var o in res.Where(o => o.Status == "failed")) Log($"  {o.Room}: {o.Detail}");
    }
#endif

    private void ImportStudioJson()
    {
        if (_map == null) { Log("Open a map first (File ▸ Open, or Project ▸ New Empty Project); the rooms are added to it."); return; }
        using var dlg = new OpenFileDialog { Filter = "Metroidvania Studio map (*.json)|*.json|All files|*.*", Title = "Import Metroidvania Studio rooms" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var backup = _map.Root.Clone();
        try
        {
            PushUndo();
            var res = MsMapFormat.Import(_map, File.ReadAllText(dlg.FileName), dlg.FileName);
            RebuildRooms(keepView: true);
            var u = res.Levels.Select(l => new Rectangle(l.Int("x"), l.Int("y"), l.Int("width"), l.Int("height"))).Aggregate(Rectangle.Union);
            _canvas.FitRect(u);
            MarkDirty();
            string mats = res.Materials.Count == 0 ? "" :
                " Materials → tiles: " + string.Join(", ", res.Materials.Select(kv => $"{kv.Key} → '{kv.Value}'")) + ".";
            Log($"Imported {res.Levels.Count} room(s) and {res.Objects} object(s) from {Path.GetFileName(dlg.FileName)}.{mats}{res.Summary}");
        }
        catch (Exception ex)
        {
            _map.Root = backup;
            if (_undo.Count > 0) _undo.RemoveAt(_undo.Count - 1);
            RebuildRooms(keepView: true);
            MessageBox.Show(this, "Could not import that file:\n" + ex.Message, AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ExportStudioJson()
    {
        if (_map == null) { Log("Open a map first."); return; }
        string name = _path != null ? Path.GetFileNameWithoutExtension(_path) : "map";
        using var dlg = new SaveFileDialog { Filter = "Metroidvania Studio map (*.json)|*.json", FileName = name + ".json", Title = "Export for Metroidvania Studio" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(dlg.FileName, MsMapFormat.Export(_map, name, dlg.FileName, _path != null ? Path.GetFileName(_path) : null));
        string where = MsMapFormat.HasStudioCatalog(dlg.FileName) ? "with the Studio's Celeste tilesets and objects"
            : "as plain Celeste ids (save inside the Studio's folder to use its Celeste tilesets and objects)";
        Log($"Exported {MapModel.Levels(_map).Children.Count} room(s) to {dlg.FileName} in the Studio's Celeste .bin encoding, {where}. The Studio's .bin export rebuilds untouched rooms exactly.");
    }
}
