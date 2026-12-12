using CELMapViewer.Agent;

namespace CELMapViewer;

/// <summary>
/// <c>Topo --selftest [mapsDir]</c>: checks that every .bin round-trips
/// byte-for-byte and that seleCte generation imports into a map that re-loads. Output goes to stdout.
/// </summary>
internal static class SelfTest
{
    private static string Dump(BinElement e)
    {
        var sb = new System.Text.StringBuilder();
        void Walk(BinElement el, int depth)
        {
            sb.Append(' ', depth).Append(el.Name);
            foreach (var at in el.Attrs)
                sb.Append(' ').Append(at.Key).Append('=').Append(Convert.ToString(at.Value, System.Globalization.CultureInfo.InvariantCulture));
            sb.Append('\n');
            foreach (var c in el.Children) Walk(c, depth + 1);
        }
        Walk(e, 0);
        return sb.ToString();
    }

    /// <summary>Tilesets, autotiled rendering of every map's rooms, tile-grid round trips, room resize and the plugin catalog.</summary>
    private static int AssetTest(string maps)
    {
        int failed = 0;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var vfg = Autotiler.For(null, true, null);
            Console.WriteLine($"vanilla fg tilesets: {vfg?.Tilesets.Count() ?? 0} ({vfg?.Source ?? "missing"})");
            if (vfg == null || !vfg.Tilesets.Any()) failed++;

            foreach (var (sprite, fps) in new[] { ("objects/refill/idle00", 10f), ("collectables/strawberry/normal00", 10f), ("danger/crystal/fg_blue00", 0f) })
            {
                var fr = GameAssets.Gameplay.GetFrames(System.Text.RegularExpressions.Regex.Replace(sprite, @"\d+$", ""));
                Console.WriteLine($"sprite frames {sprite}: {fr.Length}");
                if (fps > 0 && fr.Length < 2) failed++;
            }
            int animDecals = GameAssets.Gameplay.Keys("decals/").Count(k => EntityVisuals.DecalFrames(k["decals/".Length..]).Length > 1);
            Console.WriteLine($"decals with animation frames: {animDecals}");

            int rooms = 0, painted = 0, gridFail = 0, maps0 = 0;
            foreach (string file in Directory.EnumerateFiles(maps, "*.bin", SearchOption.AllDirectories))
            {
                var map = MapBin.Load(file);
                string? mod = MapModel.ModDirOf(file);
                var fg = Autotiler.For(MapModel.TilesetXml(map, true), true, mod);
                var bg = Autotiler.For(MapModel.TilesetXml(map, false), false, mod);
                if (fg == null || bg == null) { failed++; Console.WriteLine("NO TILESET " + file); continue; }
                maps0++;
                foreach (var l in MapModel.Levels(map).Children)
                {
                    var room = new Room(l);
                    rooms++;
                    var grid = room.Grid(true);
                    if (TileGrid.Parse(grid.Serialize(), room.Cols, room.Rows).Serialize() != grid.Serialize()) gridFail++;
                    if (rooms % 25 != 1) continue; // render a sample of rooms to keep the test quick
                    using var img = RoomRenderJob.From(room, fg, bg).Render();
                    if (img.Fg?[0] != null || img.Bg?[0] != null) painted++;
                }
            }
            Console.WriteLine($"autotile: {maps0} maps, {rooms} rooms, {painted} sampled rooms rendered, {gridFail} grid round-trip failures ({sw.ElapsedMilliseconds} ms)");
            if (gridFail > 0) failed++;

            // resize keeps content fixed in world space
            var t = new MapBin { Root = new BinElement("Map") };
            var lvl = MapModel.NewLevel("t", 0, 0, 32, 24, "1111\n1001\n1111", "");
            MapModel.Levels(t).Children.Add(lvl);
            var e = new BinElement("refill"); e.Set("x", 16); e.Set("y", 8);
            var r = new Room(lvl); r.EntitiesEl.Children.Add(e);
            MapModel.ResizeRoom(r, new Rectangle(-8, 0, 40, 24));
            bool resizeOk = r.W == 40 && e.Int("x") == 24 && r.Grid(true)[1, 0] == '1' && r.Grid(true)[0, 0] == '0';
            Console.WriteLine("room resize: " + (resizeOk ? "ok" : "FAILED"));
            if (!resizeOk) failed++;

            // directional enlarge: normal → xxl from the center, edge tiles extended, rooms beyond pushed
            var m2 = new MapBin { Root = new BinElement("Map") };
            var a2 = MapModel.NewLevel("a", 0, 0, 320, 184, string.Join("\n", Enumerable.Repeat(new string('1', 40), 2).Concat(Enumerable.Repeat("1" + new string('0', 38) + "1", 19)).Concat(Enumerable.Repeat(new string('1', 40), 2))), "");
            var b2 = MapModel.NewLevel("b", 320, 0, 320, 184, "", "");
            MapModel.Levels(m2).Children.Add(a2); MapModel.Levels(m2).Children.Add(b2);
            var ra = new Room(a2);
            var xxl = RoomSizing.TierSize("xxl", "square");
            var (dl, dt, dr, db) = RoomSizing.DeltasFor(ra.Bounds, xxl, "center");
            var res2 = RoomSizing.Resize(m2, ra, dl, dt, dr, db, RoomSizing.Fill.Extend, '1', pushRooms: true);
            var ga = ra.Grid(true);
            bool sizingOk = res2.New.Size == xxl && res2.New.X == -dl && res2.Overlaps.Count == 0 && res2.Pushed.SequenceEqual(new[] { "b" })
                            && new Room(b2).X == 320 + dr && ga[0, ga.Rows / 2] == '1' && ga[ga.Cols - 1, ga.Rows / 2] == '1'
                            && ga[ga.Cols / 2, 0] == '1' && ga[ga.Cols / 2, ga.Rows - 1] == '1' && ga[ga.Cols / 2, ga.Rows / 2] == '0'
                            && RoomSizing.TierOf(res2.New.Width, res2.New.Height) == "xxl";
            Console.WriteLine("room sizing (normal → xxl, all directions): " + (sizingOk ? "ok" : "FAILED"));
            if (!sizingOk) failed++;

            var clip = new BinElement("spinner"); clip.Set("x", 4); clip.Set("y", 8.5f); clip.Set("attachToSolid", true); clip.Set("color", "Blue");
            var nd = new BinElement("node"); nd.Set("x", 12); nd.Set("y", 0); clip.Children.Add(nd);
            var back = ItemClipboard.Deserialize(ItemClipboard.Serialize(new[] { ("entities", clip) }));
            bool clipOk = back is { Count: 1 } && back[0].Layer == "entities" && Dump(back[0].El) == Dump(clip) &&
                          back[0].El.Attrs.Select(a => a.Value.GetType()).SequenceEqual(clip.Attrs.Select(a => a.Value.GetType()));
            Console.WriteLine("clipboard round-trip: " + (clipOk ? "ok" : "FAILED"));
            if (!clipOk) failed++;

            var frames = MainForm.CollapseFrames(new[] { "flag00", "flag01", "flag02", "rock", "sign1", "a/b10" });
            bool framesOk = frames.SequenceEqual(new[] { "a/b10", "flag", "rock", "sign1" }, StringComparer.OrdinalIgnoreCase);
            Console.WriteLine("decal frame collapse: " + (framesOk ? "ok" : "FAILED " + string.Join(",", frames)));
            if (!framesOk) failed++;

            var line = MapCanvas.LineCells(new Point(0, 0), new Point(4, 2)).ToList();
            bool lineOk = line.Count == 5 && line[0] == new Point(0, 0) && line[^1] == new Point(4, 2);
            Console.WriteLine("line cells: " + (lineOk ? "ok" : "FAILED"));
            if (!lineOk) failed++;

            if (Directory.EnumerateFiles(maps, "*.bin", SearchOption.AllDirectories).FirstOrDefault() is { } shotFile)
            {
                var sm = MapBin.Load(shotFile);
                string? smod = MapModel.ModDirOf(shotFile);
                WindowsFormsSynchronizationContext.AutoInstall = false; // no message loop here to resume awaits on
                using var canvas = new MapCanvas
                {
                    FgTiler = Autotiler.For(MapModel.TilesetXml(sm, true), true, smod),
                    BgTiler = Autotiler.For(MapModel.TilesetXml(sm, false), false, smod)
                };
                canvas.SetRooms(MapModel.Levels(sm).Children.Select(l => new Room(l)).ToList(), keepView: true);
                var opts = new ScreenshotOptions(1f, true, true, true, true, false);
                RectangleF mapArea = canvas.MapWorldBounds!.Value;
                float ms = MapCanvas.ShotFits(mapArea, 1f) ? 1f : 0.25f;
                sw.Restart();
                using var mapShot = canvas.RenderScreenshotAsync(mapArea, canvas.Rooms, opts with { Scale = ms }).GetAwaiter().GetResult();
                var room0 = canvas.Rooms[0];
                using var roomShot = canvas.RenderScreenshotAsync(room0.Bounds, new[] { room0 }, opts with { Scale = 2f }).GetAwaiter().GetResult();
                var expect = MapCanvas.ShotSize(mapArea, ms);
                bool shotOk = mapShot.Size == expect && roomShot.Width == room0.W * 2 && roomShot.Height == room0.H * 2;
                Console.WriteLine($"screenshot: map {mapShot.Width}x{mapShot.Height} ({canvas.Rooms.Count} rooms), room {room0.Name} {roomShot.Width}x{roomShot.Height} " +
                                  $"({sw.ElapsedMilliseconds} ms): " + (shotOk ? "ok" : "FAILED"));
                if (!shotOk) failed++;
                string outDir = Path.Combine(Path.GetTempPath(), "mtz_shots");
                Directory.CreateDirectory(outDir);
                mapShot.Save(Path.Combine(outDir, "map.png"), System.Drawing.Imaging.ImageFormat.Png);
                roomShot.Save(Path.Combine(outDir, "room.png"), System.Drawing.Imaging.ImageFormat.Png);
            }

            const string lua = """
                local e = {}
                e.name = "Test/Thing"
                e.nodeLimits = {1, -1}
                e.fieldOrder = {"x", "y", "mode"}
                e.fieldInformation = { mode = { options = {"A", "B"}, editable = false }, speed = { fieldType = "integer", minimumValue = 0 } }
                e.placements = { name = "thing", data = { mode = "A", speed = 3 } }
                return e
                """;
            var defs = PluginCatalog.ParseFile(lua, "test", "entities/test.lua", false);
            var d0 = defs.FirstOrDefault();
            bool luaOk = d0 != null && d0.MinNodes == 1 && d0.MaxNodes == -1 && d0.FieldOrder.SequenceEqual(new[] { "x", "y", "mode" }) &&
                         d0.Fields.TryGetValue("mode", out var fm) && !fm.Editable && fm.Options.Count == 2 &&
                         d0.Fields.TryGetValue("speed", out var fs) && fs.FieldType == "integer" && fs.Min == 0;
            Console.WriteLine("plugin field info: " + (luaOk ? "ok" : "FAILED"));
            if (!luaOk) failed++;

            sw.Restart();
            PluginCatalog.LoadNow();
            var all = PluginCatalog.AllPlacements();
            Console.WriteLine($"plugins: {PluginCatalog.FileCount} files, {PluginCatalog.FailedCount} failed, {all.Count} placements " +
                              $"({all.Count(p => p.Plugin.Source == "CEL")} from CEL) in {sw.ElapsedMilliseconds} ms");
            if (all.Count == 0) failed++;
        }
        catch (Exception ex) { failed++; Console.WriteLine("ASSET ERROR: " + ex); }
        return failed;
    }

#if TOPO_AI
    /// <summary>Media analysis used by the AI tools/attachments: WAV decode + pitch, figures, image compare, ffmpeg video frames.</summary>
    private static int MediaTest()
    {
        int failed = 0;
        string dir = Path.Combine(Path.GetTempPath(), "celmv_media_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1.5 s, 440 Hz sine at -6 dBFS, 16-bit stereo 22.05 kHz.
            const int rate = 22050, n = rate * 3 / 2;
            string wav = Path.Combine(dir, "sine.wav");
            using (var bw = new BinaryWriter(File.Create(wav)))
            {
                bw.Write("RIFF"u8); bw.Write(36 + n * 4); bw.Write("WAVEfmt "u8); bw.Write(16); bw.Write((short)1); bw.Write((short)2);
                bw.Write(rate); bw.Write(rate * 4); bw.Write((short)4); bw.Write((short)16); bw.Write("data"u8); bw.Write(n * 4);
                for (int i = 0; i < n; i++)
                {
                    short s = (short)(16384 * Math.Sin(2 * Math.PI * 440 * i / rate));
                    bw.Write(s); bw.Write(s);
                }
            }
            var pcm = Media.LoadAudio(wav, 0, 60);
            var stats = Media.AudioStats(pcm);
            double hz = stats["spectrum"]?["dominant_hz"]?.GetValue<double>() ?? 0, peak = stats["peak_dbfs"]?.GetValue<double>() ?? 0;
            using var fig = Media.AudioFigure(pcm, "sine");
            byte[] clip = Media.WavClip(pcm, 1);
            bool audioOk = pcm.Rate == rate && pcm.Ch.Length == 2 && Math.Abs(pcm.Duration - 1.5) < 0.01 && Math.Abs(hz - 440) < 5 &&
                           Math.Abs(peak + 6) < 0.5 && fig.Width > 0 && clip.Length > 44;
            Console.WriteLine($"media audio: {pcm.Duration:0.00}s, dominant {hz} Hz, peak {peak} dBFS " + (audioOk ? "ok" : "FAILED"));
            if (!audioOk) failed++;

            var blocks = AgentAttachments.Build(new[] { wav }, true, true);
            var types = blocks.Select(x => x?["type"]?.GetValue<string>()).ToList();
            bool attachOk = types.Contains("image") && types.Contains("audio") && types.Contains("text") && types.Contains("resource_link");
            Console.WriteLine("media attachment blocks: " + string.Join(",", types) + (attachOk ? " ok" : " FAILED"));
            if (!attachOk) failed++;

            using var a = new Bitmap(16, 8);
            using (var g = Graphics.FromImage(a)) g.Clear(Color.Black);
            using var b = (Bitmap)a.Clone();
            b.SetPixel(3, 2, Color.Red); b.SetPixel(4, 5, Color.Red);
            var (cmpFig, cmp) = Media.Compare(a, b, 0);
            using (cmpFig)
            using (var view = Media.PrepareForView(a, null, null, 512, "checker", out double scale))
            using (var sheet = Media.Sheet(new[] { (a, "a"), (b, "b") }, 1024, "checker"))
            {
                int changed = cmp["changed_pixels"]?.GetValue<int>() ?? -1;
                bool imageOk = changed == 2 && scale > 1 && view.Width == (int)Math.Round(16 * scale) && sheet.Width > 0 && Media.Png(sheet).Length > 0;
                Console.WriteLine($"media image: {changed} changed pixels, view scale {scale} " + (imageOk ? "ok" : "FAILED"));
                if (!imageOk) failed++;
            }

            if (Media.Ffmpeg is not { } ff) Console.WriteLine("media video: ffmpeg not found; skipped");
            else
            {
                string mp4 = Path.Combine(dir, "test.mp4");
                var (code, _, err) = Media.Run(ff, new[] { "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=2:size=160x90:rate=10", "-pix_fmt", "yuv420p", "-y", mp4 });
                var frames = code == 0 ? Media.FramesAt(mp4, Media.EvenTimes(0, 2, 3), 160) : new();
                double dur = code == 0 ? Media.DurationOf(Media.Probe(mp4)) : 0;
                bool videoOk = frames.Count == 3 && frames.All(f => f.Frame.Width == 160) && Math.Abs(dur - 2) < 0.2;
                foreach (var f in frames) f.Frame.Dispose();
                Console.WriteLine($"media video: {frames.Count} frames, {dur:0.00}s " + (videoOk ? "ok" : "FAILED " + err.Trim()));
                if (!videoOk) failed++;
            }
        }
        catch (Exception ex) { failed++; Console.WriteLine("MEDIA ERROR: " + ex); }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        return failed;
    }
#endif

    /// <summary>Room properties defaults, fillers, project manager, presets, Ahorn plugins and third-party Lönn scripts.</summary>
    /// <summary>
    /// A 640x360 room with a flag trigger, a camera target trigger switched off by that flag, refills, a dialog NPC and a decal, plus a
    /// 240-frame camera recording (Lönn Camera Simulator JSON lines) of the player walking right along the floor.
    /// </summary>
    internal static (MapBin Map, string Room, string Jsonl) FindCameraFixture()
    {
        var map = ProjectManager.NewMap("t/t/t");
        var l = MapModel.Levels(map).Children[0];
        l.Set("width", 640); l.Set("height", 360); l.Set("x", 0); l.Set("y", 0);
        var room = new Room(l);
        BinElement El(string name, params (string K, object V)[] attrs)
        {
            var e = new BinElement(name);
            foreach (var (k, v) in attrs) e.Set(k, v);
            return e;
        }
        var ents = room.EntitiesEl.Children;
        ents.Add(El("refill", ("id", 50), ("x", 100), ("y", 100)));
        ents.Add(El("refill", ("id", 51), ("x", 200), ("y", 100)));
        ents.Add(El("CEL/Npc", ("id", 52), ("x", 300), ("y", 300), ("dialogId", "CEL_TEST_TALK"), ("onlyIfFlag", "!door_open")));
        var trigs = room.TriggersEl.Children;
        trigs.Add(El("everest/flagTrigger", ("id", 53), ("x", 500), ("y", 300), ("width", 16), ("height", 40), ("flag", "door_open"), ("state", true)));
        var target = El("cameraTargetTrigger", ("id", 54), ("x", 0), ("y", 0), ("width", 640), ("height", 360), ("lerpStrength", 1f),
                        ("positionMode", "NoEffect"), ("xOnly", false), ("yOnly", false), ("deleteFlag", "door_open"));
        target.Children.Add(El("node", ("x", 160), ("y", 90)));
        trigs.Add(target);
        var decals = room.GetOrAdd("fgdecals").Children;
        decals.Add(El("decal", ("x", 40), ("y", 40), ("texture", "generic/grass_a"), ("scaleX", 1f), ("scaleY", 1f)));

        var sb = new System.Text.StringBuilder();
        sb.Append($$"""{"t":"header","map":"t/t/t","room":"lvl_{{room.Name}}","flags":[]}""").Append('\n');
        for (int i = 0; i < 240; i++)
        {
            float x = 40 + i * 2.4f, y = 344;
            float cx = Math.Clamp(x - 160, 0, 320), cy = Math.Clamp(y - 90, 0, 180);
            sb.Append(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $$"""{"t":"f","i":{{i}},"r":"lvl_{{room.Name}}","x":{{x}},"y":{{y}},"vx":144,"vy":0,"l":{{x - 4}},"tp":{{y - 11}},"rt":{{x + 4}},"bt":{{y}},"st":0,"dt":0.0166667,"cam":[{{cx}},{{cy}}]}""")).Append('\n');
            if (i == 200) sb.Append("""{"t":"flag","i":200,"set":["door_open"],"clear":[]}""").Append('\n');
        }
        sb.Append("""{"t":"end","i":239}""").Append('\n');
        return (map, room.Name, sb.ToString());
    }

    private static int EditorToolsTest()
    {
        int failed = 0;
        void Check(string name, bool ok, string? detail = null)
        {
            Console.WriteLine($"{name}: {(ok ? "ok" : "FAILED" + (detail != null ? " " + detail : ""))}");
            if (!ok) failed++;
        }
        string dir = Path.Combine(Path.GetTempPath(), "mtz_tools_" + Guid.NewGuid().ToString("N"));
        try
        {
            // fillers: the floor becomes one rectangle covering exactly those tiles, and back
            var map = ProjectManager.NewMap("t/t/t");
            var room = new Room(MapModel.Levels(map).Children[0]);
            int solid = 0;
            for (int y = 0; y < room.Rows; y++) for (int x = 0; x < room.Cols; x++) if (room.Grid(true)[x, y] != '0') solid++;
            var rects = Fillers.TileRects(room);
            Check("fg tiles -> filler rects cover every tile", rects.Sum(r => r.Width * r.Height) == solid && rects.Count == 1, $"{rects.Count} rects, {rects.Sum(r => r.Width * r.Height)} vs {solid}");
            Fillers.RoomToFiller(map, room);
            Check("room removed, filler added", MapModel.Levels(map).Children.Count == 0 && Fillers.Rects(map).Count == 1 && Fillers.Rects(map)[0] == new Rectangle(0, 160, 320, 24));
            var back = Fillers.FillersToRooms(map);
            Check("fillers -> rooms", back.Count == 1 && Fillers.Rects(map).Count == 0 && new Room(back[0]).Grid(true)[39, 2] == '1');

            // project manager
            string mapPath = ProjectManager.Create(dir, "Test Mod", "me", "camp", "1-a", standard: true);
            var camps = ProjectManager.Campaigns(Path.Combine(dir, "Test_Mod"));
            var loaded = MapBin.Load(mapPath);
            Check("standard project", File.Exists(Path.Combine(dir, "Test_Mod", "everest.yaml")) && File.Exists(Path.Combine(dir, "Test_Mod", "Dialog", "English.txt"))
                && camps.ContainsKey("me/camp") && MapModel.Levels(loaded).Children.Count == 1 && loaded.Package == "me/camp/1-a", string.Join(",", camps.Keys));
            string zip = Path.Combine(dir, "TestMod.zip");
            Check("zip mod", ProjectManager.Zip(Path.Combine(dir, "Test_Mod"), zip) >= 3 && File.Exists(zip));

            // room camera offset survives the bin round trip
            var lvl = MapModel.Levels(loaded).Children[0];
            lvl.Set("cameraOffsetX", 1.5f); lvl.Set("cameraOffsetY", -2f);
            loaded.Save(mapPath);
            var re = MapModel.Levels(MapBin.Load(mapPath)).Children[0];
            Check("camera offset saved", re.Num("cameraOffsetX") == 1.5f && re.Num("cameraOffsetY") == -2f);

            // presets keep relative positions
            var a = new BinElement("spring"); a.Set("x", 100); a.Set("y", 50);
            var b = new BinElement("refill"); b.Set("x", 116); b.Set("y", 34);
            var preset = PresetStore.Make("pair", new List<(string, BinElement)> { ("entity", a), ("entity", b) });
            var items = PresetStore.Items(preset)!;
            Check("preset group", preset.Kind == "group" && items[0].El.Int("x") == 0 && items[0].El.Int("y") == 16 && items[1].El.Int("x") == 16 && items[1].El.Int("y") == 0);

            // Ahorn plugins
            var ahorn = PluginCatalog.ParseAhorn("@mapdef Entity \"Foo/Bar\" FooBar(x::Integer, y::Integer, width::Integer=Maple.defaultBlockWidth, fast::Bool=false, speed::Number=1.5, sprite::String=\"a,b\")\n" +
                "@pardef Baz(x1::Integer, y1::Integer, mode::String=\"on\") = Trigger(\"Foo/Baz\", x1=x1)", "test", false);
            var bar = ahorn.FirstOrDefault(d => d.Name == "Foo/Bar");
            Check("Ahorn @mapdef/@pardef", ahorn.Count == 2 && bar != null && bar.Placements[0].Data.Any(kv => kv.Key == "speed" && kv.Value is float f && f == 1.5f)
                && bar.Placements[0].Data.Any(kv => kv.Key == "sprite" && (string)kv.Value == "a,b") && ahorn.Any(d => d.Name == "Foo/Baz" && d.Trigger),
                string.Join("; ", ahorn.Select(d => d.Name + ":" + string.Join(",", d.Placements[0].Data.Select(kv => kv.Key + "=" + kv.Value)))));

            // Lönn script host with an inline script
            var smap = ProjectManager.NewMap("t/t/t");
            var level = MapModel.Levels(smap).Children[0];
            var door = new BinElement("door"); door.Set("id", 7); door.Set("x", 64); door.Set("y", 160);
            level.Child("entities")!.Children.Add(door);
            var info = new LoennScriptInfo
            {
                Name = "t", DisplayName = "t", Mod = "test", Rel = "t.lua",
                Code = """
                    local tiles = require("structs.tiles")
                    local s = { name = "t", parameters = { to = "3", sfx = "x" } }
                    function s.run(room, args)
                      for _, e in ipairs(room.entities) do if e._name == "door" then e._name = "FrostHelper/StaticDoor" e.openSfx = args.sfx end end
                      room.tilesFg = tiles.decode({ innerText = (tiles.matrixToTileString(room.tilesFg.matrix):gsub("1", args.to)) })
                      table.insert(room.entities, { _name = "refill", x = 8, y = 8, oneUse = true })
                      room.cameraOffsetX = 2
                    end
                    return s
                    """
            };
            var res = LoennScripts.Run(info, smap, level, false, (_, ps) => ps.ToDictionary(p => p.Key, p => (object)(p.Key == "sfx" ? "event:/door" : p.Value)));
            var ents = level.Child("entities")!.Children;
            var r2 = new Room(level);
            Check("Lönn script edits entities, tiles, attrs", res?.RoomsChanged == 1 && ents.Any(e => e.Name == "FrostHelper/StaticDoor" && e.Int("id") == 7 && e.Str("openSfx") == "event:/door")
                && ents.Any(e => e.Name == "refill" && e.Int("id") > 7) && r2.Grid(true)[0, 22] == '3' && level.Num("cameraOffsetX") == 2,
                string.Join(",", ents.Select(e => e.Name)) + " tile=" + r2.Grid(true)[0, 22]);

            // installed third-party scripts load (needs the game's Mods folder)
            var found = LoennScripts.Discover();
            Console.WriteLine($"Lönn scripts found: {found.Count} ({string.Join(", ", found.Take(8).Select(f => f.ToString()))}{(found.Count > 8 ? ", …" : "")})");
            if (found.FirstOrDefault(f => f.Name == "doorsToStatic") is { } frost)
            {
                var fmap = ProjectManager.NewMap("t/t/t");
                var fl = MapModel.Levels(fmap).Children[0];
                var d2 = new BinElement("door"); d2.Set("id", 3); d2.Set("x", 64); d2.Set("y", 160);
                fl.Child("entities")!.Children.Add(d2);
                var fr = LoennScripts.Run(frost, fmap, fl, true, (_, ps) => ps.ToDictionary(p => p.Key, p => p.Value));
                Check("FrostHelper doorsToStatic", fr?.RoomsChanged == 1 && fl.Child("entities")!.Children.Any(e => e.Name == "FrostHelper/StaticDoor"));
            }
            if (found.FirstOrDefault(f => f.Name == "removeTiles") is { } rm)
            {
                var rmap = ProjectManager.NewMap("t/t/t");
                var rl = MapModel.Levels(rmap).Children[0];
                var rr = LoennScripts.Run(rm, rmap, rl, false, (_, ps) => ps.ToDictionary(p => p.Key, p => p.Value));
                var rroom = new Room(rl);
                Check("LoennScripts removeAllTiles", rr?.RoomsChanged == 1 && rroom.Grid(true)[0, 22] == '0' && rl.Int("height") == 184 && rl.Child("entities")!.Children[0].Int("y") == 160);
            }

            // Find in map: flags (split, inverted, setter vs reader), dialog keys, names, whole word, room filter
            var (fmap2, froom, jsonl) = FindCameraFixture();
            var flagHits = MapSearch.Find(fmap2, "door", new SearchOptions(Field: SearchField.Flags)).ToList();
            var flags = MapSearch.Flags(fmap2);
            Check("find flags", flagHits.Count == 3 && flags.Any(f => f.Flag == "door_open" && f.Sets && f.Hit.Name == "everest/flagTrigger")
                  && flags.Any(f => f.Flag == "door_open" && !f.Sets && f.Hit.Name == "cameraTargetTrigger")
                  && flags.Any(f => f.Flag == "door_open" && f.Inverted), string.Join("; ", flags.Select(f => $"{f.Flag} {f.Hit.Name} {f.Hit.Field} sets={f.Sets} inv={f.Inverted}")));
            Check("find dialog / names / whole word / room", MapSearch.Find(fmap2, "", new SearchOptions(Field: SearchField.Dialog)).Single().Value == "CEL_TEST_TALK"
                  && MapSearch.Find(fmap2, "refill", new SearchOptions(Field: SearchField.Names)).Count() == 2
                  && !MapSearch.Find(fmap2, "fill", new SearchOptions(Field: SearchField.Names, WholeWord: true)).Any()
                  && MapSearch.Find(fmap2, "grass", new SearchOptions(SearchKind.Decals)).Count() == 1
                  && !MapSearch.Find(fmap2, "refill", new SearchOptions(Room: "nope")).Any());

            // camera replay: a recording parsed from JSON lines and simulated against the map
            var run = CameraRun.Parse(jsonl);
            var sim = CameraSim.Run(run, fmap2);
            var last = sim.Frames[199].Camera;
            Check("camera recording parse", run.Frames.Count == 240 && run.StartRoom == "lvl_" + froom && run.FlagEvents.Count == 1 && run.Frames[5].Camera != null,
                  $"{run.Frames.Count} frames, room {run.StartRoom}");
            // the target trigger pulls the camera to its node (anchor 0,0) while the player walks right, until frame 200 sets its deleteFlag
            Check("camera target trigger anchors the camera", MathF.Abs(last.X) < 4 && MathF.Abs(last.Y) < 4 && sim.Frames[199].ActiveTriggers.Any(t => t.Name == "cameraTargetTrigger")
                  && sim.Frames[^1].Camera.X > 40, $"{last} then {sim.Frames[^1].Camera}");
            // with its deleteFlag forced on the trigger is off: the camera follows the player to the room's right edge (640-320)
            var simOff = CameraSim.Run(run, fmap2, new Dictionary<string, bool> { ["door_open"] = true });
            var lastOff = simOff.Frames[^1].Camera;
            Check("camera flag override disables the trigger", MathF.Abs(lastOff.X - 320) < 6 && simOff.Frames[^1].ActiveTriggers.Count == 0, $"{lastOff}");
            // the recorded flag event (frame 200 sets door_open) is applied on its own
            Check("camera recorded flags", sim.Flags[199].Contains("door_open") == false && sim.Flags[239].Contains("door_open"));
            // room offset: cameraOffsetY moves the target down by 32 px per unit (clamped by the room)
            var froomEl = MapModel.Levels(fmap2).Children[0];
            froomEl.Child("triggers")!.Children.RemoveAll(t => t.Name == "cameraTargetTrigger");
            var simPlain = CameraSim.Run(run, fmap2);
            froomEl.Set("cameraOffsetX", -1f);
            var simOffset = CameraSim.Run(run, fmap2);
            float shift = simPlain.Frames[150].Camera.X - simOffset.Frames[150].Camera.X;
            Check("camera room offset + bounds", MathF.Abs(shift - 48) < 2 && MathF.Abs(simPlain.Frames[^1].Camera.Y - 180) < 2
                  && simPlain.Frames.All(f => f.Camera.X <= 320.01f), $"shift {shift}, y {simPlain.Frames[^1].Camera.Y}");
        }
        catch (Exception ex) { failed++; Console.WriteLine("EDITOR TOOLS ERROR: " + ex); }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        return failed;
    }

#if TOPO_AI
    /// <summary>The design tools: movement-model reachability, map connectivity, build_room/draw_tiles/connect_rooms/batch/design_notes through the tool layer.</summary>
    private static int DesignTest()
    {
        int failed = 0;
        void Check(string name, bool ok, string? detail = null)
        {
            Console.WriteLine($"{name}: {(ok ? "ok" : "FAILED" + (detail != null ? " " + detail : ""))}");
            if (!ok) failed++;
        }
        // the agent's placement memory and the presets go to a scratch folder, not the user's %APPDATA%
        string scratch = Path.Combine(Path.GetTempPath(), "mtz_design_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        PlacementMemory.FilePathOverride = Path.Combine(scratch, "ai_placements.json");
        PresetStore.FilePathOverride = Path.Combine(scratch, "presets.json");
        try
        {
            var map = new MapBin { Root = new BinElement("Map") };
            var host = new HeadlessHost();
            host.Load(map);
            var tools = new MapTools(host);
            ToolResult Call(string tool, string json) => tools.Call(tool, System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject);
            string Text(ToolResult r) => string.Join("\n", r.Content.OfType<System.Text.Json.Nodes.JsonObject>().Where(c => c["type"]?.ToString() == "text").Select(c => c["text"]?.ToString()));

            // room a: bordered screen with a floor and an exit on the right; spawn auto-placed on the floor
            var ra = Call("build_room", """{"name":"a","x":0,"y":0,"width":320,"height":184,"fill":"border","ops":[{"op":"rect","x":1,"y":20,"w":38,"h":2}],"exits":[{"side":"right","from":17,"to":19}]}""");
            Check("build_room (bordered, floor, exit, auto spawn)", !ra.IsError && Text(ra).Contains("\"reached\":true") && Text(ra).Contains("\"required_tech\":\"none\""), Text(ra));

            // room b to the right: floor on both sides of an 18-cell spiked pit -> the right exit is unreachable even with advanced tech
            var rb = Call("build_room", """{"name":"b","attach":{"room":"a","side":"right"},"fill":"border","ops":[{"op":"rect","x":1,"y":20,"w":10,"h":2},{"op":"rect","x":29,"y":20,"w":10,"h":2}],"exits":[{"side":"left","from":17,"to":19},{"side":"right","from":17,"to":19}],"spawn":{"x":20,"y":160},"entities":[{"name":"spikesUp","x":88,"y":176,"width":144}]}""");
            string tb = Text(rb);
            var roomB = MapModel.Levels(map).Children.Select(l => new Room(l)).First(r => r.Name == "b");
            string advRoute = RoomAnalysis.Analyze(roomB, Tech.Advanced).ToJson().ToJsonString();
            Check("analysis flags an unreachable exit", !rb.IsError && tb.Contains("\"min_tech\":\"unreachable\"") && tb.Contains("\"side\":\"left\",\"from\":17,\"to\":19,\"reached\":true"), "advanced: " + advRoute);

            // a platform in the middle turns it into two 6-tile jumps: no dash needed
            var dt = Call("draw_tiles", """{"room":"b","ops":[{"op":"platform","x":16,"y":20,"len":8}]}""");
            var an = Call("analyze_room", """{"room":"b"}""");
            Check("draw_tiles platform makes the exit reachable without a dash", !dt.IsError && Text(an).Contains("\"required_tech\":\"none\""), Text(an));

            // widen the pit back to 9 cells on one side: a dash is needed now
            Call("draw_tiles", """{"room":"b","ops":[{"op":"clear","x":11,"y":20,"w":9,"h":2}]}""");
            var an2 = Call("analyze_room", """{"room":"b"}""");
            Check("9-tile gap needs a dash", Text(an2).Contains("\"required_tech\":\"dash\""), Text(an2));

            // climbing: a 7-tall wall with a ledge beyond is reachable by grab + climb
            var rc = Call("build_room", """{"name":"c","x":0,"y":184,"width":320,"height":184,"fill":"border","ops":[{"op":"rect","x":1,"y":20,"w":38,"h":2},{"op":"rect","x":20,"y":13,"w":2,"h":7},{"op":"rect","x":22,"y":13,"w":17,"h":1}],"exits":[{"side":"right","from":10,"to":12}],"spawn":{"x":40,"y":160}}""");
            Check("wall climb onto a ledge reaches the exit", !rc.IsError && Text(rc).Contains("\"required_tech\":\"none\"") && Text(rc).Contains("climb"), Text(rc));

            // connect a (above) and c (below) with a carved vertical opening; the map graph then sees 2 connections and a traversable map
            var cc = Call("connect_rooms", """{"room_a":"a","room_b":"c","width":4}""");
            var am = Call("analyze_map", """{"detailed":true}""");
            string tm = Text(am);
            Check("connect_rooms + analyze_map", !cc.IsError && tm.Contains("\"connections\":2") && tm.Contains("\"connected_to_start\":3") && tm.Contains("\"start_room\":\"a\""), tm);

            // batch: atomic rollback leaves the map as it was
            string before = Dump(map.Root);
            var bt = Call("batch", """{"steps":[{"tool":"draw_tiles","args":{"room":"a","ops":[{"op":"rect","x":5,"y":5,"w":3,"h":3}]}},{"tool":"no_such_tool","args":{}}]}""");
            Check("batch atomic rollback", Text(bt).Contains("\"rolled_back\":true") && Dump(map.Root) == before, Text(bt));
            var bt2 = Call("batch", """{"steps":[{"tool":"draw_tiles","args":{"room":"a","ops":[{"op":"rect","x":5,"y":5,"w":3,"h":3}]}},{"tool":"get_room","args":{"room":"a","include_tiles":false}}]}""");
            Check("batch mixed edit + read", Text(bt2).Contains("\"completed\":2") && Dump(map.Root) != before, Text(bt2));

            // duplicate + mirror flips spikes
            Call("add_entity", """{"room":"a","name":"spikesLeft","x":8,"y":100,"attrs":{"height":16}}""");
            var dup = Call("duplicate_room", """{"room":"a","name":"a_m","x":640,"y":0,"mirror":true}""");
            var mirrored = MapModel.Levels(map).Children.Select(l => new Room(l)).First(r => r.Name == "a_m");
            Check("duplicate_room mirror", !dup.IsError && mirrored.EntitiesEl.Children.Any(e => e.Name == "spikesRight") && mirrored.Grid(true)[mirrored.Cols - 2, 20] == '1', Text(dup));

            // design notes (in memory while the map has no path)
            Call("design_notes", """{"action":"write","section":"plan","text":"a -> b -> c"}""");
            Call("design_notes", """{"action":"append","section":"todo","text":"spikes in b"}""");
            var notes = Call("design_notes", """{"action":"read"}""");
            Check("design_notes", Text(notes).Contains("a -> b -> c") && Text(notes).Contains("spikes in b") && tools.NotesSummary()?.Contains("[todo]") == true, Text(notes));

            // validate_map includes connectivity
            var v = Call("validate_map", "{}");
            Check("validate_map runs with connectivity", !v.IsError && Text(v).Contains("rooms"), Text(v));

            // overlay render
            var ov = Call("analyze_room", """{"room":"b","render":true,"scale":1}""");
            Check("analyze_room render", ov.Content.Any(c => c?["type"]?.ToString() == "image"));

            // hand placement: spikes dropped from mid-air land on the floor (row 20 = y 160), a block's bottom edge does, and a wall strip slides onto the wall
            Room RoomOf(string n) => MapModel.Levels(map).Children.Select(l => new Room(l)).First(r => r.Name == n);
            BinElement Last(string n) => RoomOf(n).EntitiesEl.Children[^1];
            var p1 = Call("add_entity", """{"room":"c","name":"spikesUp","x":64,"y":60,"rest":"floor","attrs":{"width":24}}""");
            int spikeId = Last("c").Int("id");
            bool restFloor = !p1.IsError && Last("c").Int("y") == 160 && Last("c").Int("x") == 64;
            var p2 = Call("add_entity", """{"room":"c","name":"testBlock","x":96,"y":43,"snap":true,"rest":"floor","attrs":{"width":16,"height":16}}""");
            int blockId = Last("c").Int("id");
            restFloor &= !p2.IsError && Last("c").Int("y") == 144 && Last("c").Int("x") == 96;
            var p3 = Call("add_entity", """{"room":"c","name":"spikesRight","x":80,"y":120,"rest":"left","attrs":{"height":16}}""");
            restFloor &= !p3.IsError && Last("c").Int("x") == 8;
            var p4 = Call("add_entity", """{"room":"c","name":"spikesDown","x":64,"y":100,"rest":"ceiling","attrs":{"width":16}}""");
            restFloor &= !p4.IsError && Last("c").Int("y") == 8;
            Check("add_entity rest (floor, block, wall, ceiling)", restFloor, Text(p1) + " | " + Text(p2) + " | " + Text(p3) + " | " + Text(p4));

            // every pick is remembered with its surface, notes stick, and the digest for the agent's context mentions it
            Call("placement_memory", """{"action":"note","type":"spikesUp","text":"keep 3 tiles of run-up before a strip"}""");
            Call("placement_memory", """{"action":"note","text":"the user likes wide floors"}""");
            var mem = Call("placement_memory", """{"action":"recall","query":"spikes"}""");
            string tmem = Text(mem);
            Check("placement_memory records picks and notes", tmem.Contains("\"type\":\"spikesUp\"") && tmem.Contains("\"count\":2") && tmem.Contains("\"floor\":1") && tmem.Contains("run-up") && tmem.Contains("\"ceiling\":1")
                && File.Exists(PlacementMemory.FilePath) && PlacementMemory.Summary()?.Contains("spikesUp") == true
                && Text(Call("placement_memory", """{"action":"recall"}""")).Contains("wide floors"), tmem);

            // preset group: saved from ids, listed, placed elsewhere with the same relative layout and fresh ids
            var sp = Call("save_preset", $$"""{"name":"spike step","room":"c","ids":[{{spikeId}},{{blockId}}]}""");
            var sp2 = Call("save_preset", $$"""{"name":"spike step","room":"c","ids":[{{spikeId}}]}""");
            var lp = Call("list_presets", """{"query":"spike"}""");
            int beforeCount = RoomOf("a").EntitiesEl.Children.Count;
            var pp = Call("place_preset", """{"name":"spike step","room":"a","x":106,"y":50}""");
            var ea = RoomOf("a").EntitiesEl.Children;
            bool presetOk = !sp.IsError && sp2.IsError && Text(lp).Contains("\"name\":\"spike step\"") && Text(lp).Contains("\"count\":2") && !pp.IsError
                && ea.Count == beforeCount + 2 && ea[^2].Name == "spikesUp" && ea[^2].Int("x") == 104 && ea[^2].Int("y") == 64
                && ea[^1].Name == "testBlock" && ea[^1].Int("x") == 136 && ea[^1].Int("y") == 48 && ea[^1].Int("id") != blockId;
            var area = Call("save_preset", """{"name":"corner","room":"c","area":{"x":56,"y":130,"width":64,"height":32}}""");
            presetOk &= !area.IsError && Text(area).Contains("2 item(s)");
            var del = Call("delete_preset", """{"name":"corner"}""");
            presetOk &= !del.IsError && !Text(Call("list_presets", "{}")).Contains("corner") && PresetStore.All.Count == 1;
            Check("preset groups (save, list, place, delete)", presetOk, Text(sp) + " | " + Text(lp) + " | " + Text(pp) + " | " + Text(area));

            // the editor-style picture: whole map and one room, plus the headless editor state
            var vm = Call("view_map", """{"max_size":800}""");
            var vr = Call("view_map", """{"room":"c","margin":32}""");
            var es = Call("editor_state", "{}");
            var vv = Call("view_map", """{"target":"view"}""");
            Check("view_map (map, room) and editor_state", !vm.IsError && vm.Content.Any(c => c?["type"]?.ToString() == "image") && Text(vm).Contains("\"name\":\"a_m\"")
                && !vr.IsError && Text(vr).Contains("768x496") && Text(es).Contains("\"window\":false") && vv.IsError, Text(vm) + " | " + Text(vr) + " | " + Text(vv));

            // find_in_map / list_flags / camera_recordings / camera_replay on the find+camera fixture
            var (fmap, froom, jsonl) = FindCameraFixture();
            var fhost = new HeadlessHost();
            fhost.Load(fmap);
            var ftools = new MapTools(fhost);
            ToolResult FCall(string tool, string json) => ftools.Call(tool, System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject);
            string runs = Path.Combine(scratch, "Runs");
            Directory.CreateDirectory(runs);
            File.WriteAllText(Path.Combine(runs, "run_test.jsonl"), jsonl);
            File.WriteAllText(Path.Combine(runs, "latest.txt"), "run_test.jsonl");
            MapTools.CameraRunsDirOverride = runs;
            try
            {
                var fi = FCall("find_in_map", """{"query":"CEL_TEST","field":"dialog"}""");
                var lf = FCall("list_flags", "{}");
                var empty = FCall("find_in_map", """{"query":""}""");
                var cr = FCall("camera_recordings", "{}");
                var rp = FCall("camera_replay", """{"samples":5}""");
                var rpo = FCall("camera_replay", """{"flags":{"door_open":true},"samples":0}""");
                Check("find_in_map / list_flags", !fi.IsError && Text(fi).Contains("\"value\":\"CEL_TEST_TALK\"") && Text(fi).Contains("\"total\":1")
                      && Text(lf).Contains("\"flag\":\"door_open\"") && Text(lf).Contains("everest/flagTrigger") && empty.IsError, Text(fi) + " | " + Text(lf));
                Check("camera_recordings / camera_replay", Text(cr).Contains("\"frames\":240") && Text(cr).Contains("\"latest\":true")
                      && !rp.IsError && Text(rp).Contains("cameraTargetTrigger") && Text(rp).Contains($"\"room\":\"{froom}\"") && !rpo.IsError
                      && !Text(rpo).Contains("cameraTargetTrigger#"), Text(cr) + " | " + Text(rp) + " | " + Text(rpo));
            }
            finally { MapTools.CameraRunsDirOverride = null; }
        }
        catch (Exception ex) { failed++; Console.WriteLine("DESIGN ERROR: " + ex); }
        finally
        {
            PlacementMemory.FilePathOverride = null;
            PresetStore.FilePathOverride = null;
            try { Directory.Delete(scratch, true); } catch (IOException) { }
        }
        return failed;
    }
#endif

    /// <summary>The WFC generator's result format, spikes, doors and spawns; runs the program itself when it is installed.</summary>
    internal static int WfcTest()
    {
        int failed = 0;
        void Check(bool ok, string what) { Console.WriteLine($"wfc: {(ok ? "ok  " : "FAIL")} {what}"); if (!ok) failed++; }
        static BinElement Level(string name, int x, int y, string[] rows) => MapModel.NewLevel(name, x, y, rows[0].Length * 8, rows.Length * 8, string.Join("\n", rows));
        static string[] Empty(int w, int h) => Enumerable.Repeat(new string('0', w), h).ToArray();
        static string Error(string lua) { try { WfcGenerator.Parse(lua); return ""; } catch (InvalidOperationException ex) { return ex.Message; } }
        try
        {
            const string Rooms = """
                return { ok = true, seed = 7, rooms = {
                  { name = "wfc_2_1", kind = "room", x = 10, y = 4, w = 8, h = 6, hub = true, doors = "W:2:2", profile = "kirby", spawnX = 1, spawnY = 3,
                    rows = { "11111111", "1vv00001", "0000000>", "00000<11", "1100^^11", "11111111" } },
                  { name = "wfc_3_1", kind = "room", x = 18, y = 4, w = 8, h = 6, hub = false, doors = "W:2:2", failed = true } } }
                """;
            var result = WfcGenerator.Parse(Rooms);
            Check(result.Seed == 7 && result.Rooms.Count == 2 && result.Filled.Count() == 1 && result.Rooms[0].KirbyOnly, "reads rooms, and the ones that failed");
            Check(Error("return { ok = false, error = \"no room\" }") == "no room", "passes the generator's error on");
            Check(Error("return { ok = true, rooms = { { name = \"a\", w = 3, h = 1, rows = { \"00\" } } } }").Contains("isn't 3x1"), "refuses a room of the wrong size");
            Check(Error("os.execute('echo hi') return { ok = true, rooms = {} }") != "", "a result can't start programs");

            // spikes: one entity per run, on the face of the wall they grow from
            var spikes = WfcGenerator.Spikes(result.Rooms[0]).Select(e => $"{e.Name} {e.Int("x")},{e.Int("y")} {e.Int("width") + e.Int("height")}").ToList();
            Check(spikes.SequenceEqual(new[] { "spikesDown 8,8 16", "spikesUp 32,40 16", "spikesLeft 48,24 8", "spikesRight 56,16 8" }), "spikes: " + string.Join("; ", spikes));

            var map = ProjectManager.NewMap("wfc");
            MapModel.Levels(map).Children.Clear();
            MapModel.Levels(map).Children.Add(Level("lvl_wfc_2_1", 0, 0, Empty(40, 23)));
            var added = WfcGenerator.AddToMap(map, result, "wfc", 'g');
            var ids = MapModel.Levels(map).Children.SelectMany(l => l.Child("entities")!.Children).Select(e => e.Int("id")).ToList();
            var spawn = added[0].Child("entities")!.Children.Single(MapModel.IsSpawn);
            Check(added.Count == 1 && added[0].Str("name") == "lvl_wfc_2_1_2" && added[0].Int("x") > 320 && added[0].Int("c") == 3 && ids.Distinct().Count() == ids.Count
                  && spawn.Int("x") == 12 && spawn.Int("y") == 32 && new Room(added[0]).Grid(true)[0, 0] == 'g' && new Room(added[0]).Grid(true)[1, 1] == '0',
                  "adds rooms beside the map with a free name, new ids and a spawn");

            var below = new WfcRoom { W = 6, H = 4, Rows = new[] { "111111", "100001", "100001", "110011" }, SpawnX = 3, SpawnY = 2 };
            Check(WfcGenerator.Footing(below) is (4, 2) or (1, 2), "a room entered from below spawns beside the opening, not over it");

            // doors: drawn openings, else the neighbours', else left and right
            Check(WfcGenerator.DoorsFor(map, Level("x", 9000, 0, Empty(40, 23))) == "W:auto,E:auto", "doors: an empty room on its own");
            var walls = Enumerable.Range(0, 23).Select(y => y is 0 or 22 ? new string('1', 40) : (y is >= 5 and < 8 ? "0" : "1") + new string('0', 38) + "1").ToArray();
            var walled = Level("walled", 320, 0, walls);
            Check(WfcGenerator.DoorsFor(map, walled) == "W:5:3", "doors: the openings drawn in the border");
            var pair = ProjectManager.NewMap("wfc");
            MapModel.Levels(pair).Children.Clear();
            var left = Level("left", 0, 16, Empty(40, 23));
            MapModel.Levels(pair).Children.AddRange(new[] { left, walled, Level("below", 0, 200, Empty(40, 23)) });
            Check(WfcGenerator.DoorsFor(pair, left) is "E:3:3,S:18:4", "doors: the neighbour's opening, or the middle of the shared wall: " + WfcGenerator.DoorsFor(pair, left));
            Check(WfcGenerator.IsDoorList("W:15:3,E:auto,N") && !WfcGenerator.IsDoorList("W:15:3 --out x") && !WfcGenerator.IsDoorList(""), "door list syntax");

            // filling a room keeps what isn't terrain, and leaves a spawn that stands
            var filled = Level("f", 0, 0, Empty(8, 6));
            foreach (var (name, x, y) in new[] { ("player", 60, 8), ("spikesUp", 0, 0), ("strawberry", 60, 4), ("refill", 24, 24) })
            {
                var e = new BinElement(name); e.Set("id", 50); e.Set("x", x); e.Set("y", y);
                filled.Child("entities")!.Children.Add(e);
            }
            var outcome = WfcGenerator.Fill(map, filled, result.Rooms[0], '1');
            var left2 = filled.Child("entities")!.Children;
            Check(outcome == (1, 1) && left2.Count(MapModel.IsSpawn) == 1 && left2.Single(MapModel.IsSpawn).Int("x") == 12 && left2.Any(e => e.Name == "refill") && left2.Count(e => e.Name == "spikesUp") == 1,
                  "fills a room: spawn replaced, other entities kept");

            if (WfcGenerator.FindExe(AppSettings.Load().WfcExe) is { } exe && WfcGenerator.FindSamples(exe) is { } samples)
            {
                WfcResult Run(string command, params string[] args) =>
                    WfcGenerator.RunAsync(exe, command, new[] { "--samples", samples, "--seed", "5" }.Concat(args), CancellationToken.None).GetAwaiter().GetResult();
                foreach (var (command, args) in new[] { ("path", new[] { "--count", "6", "--madeline-only" }), ("layout", new[] { "--grid", "3x3", "--rooms", "4-6" }) })
                {
                    var made = Run(command, args);
                    var m = ProjectManager.NewMap("wfc");
                    var levels = WfcGenerator.AddToMap(m, made, command, '1');
                    var rects = levels.Select(l => new Rectangle(l.Int("x"), l.Int("y"), l.Int("width"), l.Int("height"))).ToList();
                    bool overlap = rects.Where((r, i) => rects.Skip(i + 1).Any(q => q.IntersectsWith(r))).Any();
                    bool standing = levels.All(l =>
                    {
                        var g = new Room(l).Grid(true);
                        return l.Child("entities")!.Children.Where(MapModel.IsSpawn).ToList() is { Count: 1 } p && g[p[0].Int("x") / 8, p[0].Int("y") / 8] != '0' && g[p[0].Int("x") / 8, p[0].Int("y") / 8 - 1] == '0';
                    });
                    Check(levels.Count == made.Rooms.Count && !overlap && standing && (command != "path" || !made.Rooms.Any(r => r.KirbyOnly)),
                          $"live {command}: {levels.Count} rooms, overlap={overlap}, a standing spawn in each={standing}");
                }
                // an empty room between two others gets finishable terrain with its doors where the neighbours' are
                var fill = Run("room", "--width", "40", "--height", "23", "--doors", WfcGenerator.DoorsFor(pair, left));
                WfcGenerator.Fill(pair, left, fill.Rooms[0], '1');
                Check(WfcGenerator.DoorsFor(pair, left) == "E:3:3,S:18:4", "live room: doors where they were asked for");

                using var stop = new CancellationTokenSource(300);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool stopped = false;
                try { WfcGenerator.RunAsync(exe, "path", new[] { "--samples", samples, "--seed", "5", "--count", "60" }, stop.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { stopped = true; }
                long took = sw.ElapsedMilliseconds;
                int Running() => System.Diagnostics.Process.GetProcessesByName("DeBroglieRoomGen").Length;
                while (Running() > 0 && sw.ElapsedMilliseconds < took + 3000) Thread.Sleep(50); // Windows may still be closing it
                Check(stopped && Running() == 0, $"stopping ends the program ({took} ms, stopped={stopped}, still running={Running()})");
            }
            else Console.WriteLine("wfc: DeBroglieRoomGen isn't installed: live runs skipped");
        }
        catch (Exception ex) { failed++; Console.WriteLine("wfc: FAIL " + ex); }
        return failed;
    }

    /// <summary>World layout generator, passages, room pushing and Metroidvania Studio JSON round trips. Needs no game assets.</summary>
    internal static int WorldTest()
    {
        int failed = 0;
        void Check(bool ok, string what) { Console.WriteLine($"world: {(ok ? "ok  " : "FAIL")} {what}"); if (!ok) failed++; }
        try
        {
            var chips = WorldLayout.AllChips.ToList();
            foreach (int n in new[] { 1, 8, 48, 200, WorldLayout.MaxRooms })
            {
                var w = WorldLayout.Generate(n, chips, 0, 42);
                var w2 = WorldLayout.Generate(n, chips, 0, 42);
                var rects = Enumerable.Range(0, n).Select(i => w.Pixels(i, Point.Empty)).ToList();
                bool overlap = false;
                for (int i = 0; i < n && !overlap; i++) for (int j = i + 1; j < n; j++) if (rects[i].IntersectsWith(rects[j])) { overlap = true; break; }
                // every room reachable through passages
                var pass = WorldLayout.Passages(rects);
                var adj = Enumerable.Range(0, n).Select(_ => new List<int>()).ToArray();
                foreach (var p in pass) { adj[p.A].Add(p.B); adj[p.B].Add(p.A); }
                var seen = new HashSet<int> { 0 }; var q = new Queue<int>(); q.Enqueue(0);
                while (q.TryDequeue(out int r)) foreach (int o in adj[r]) if (seen.Add(o)) q.Enqueue(o);
                bool same = w.Rooms.SequenceEqual(w2.Rooms);
                Check(!overlap && seen.Count == n && same && w.Rooms.All(r => r.Region is >= 1 and <= 6),
                      $"generate {n}: {pass.Count} passages, {w.Rooms.Select(r => r.Region).Distinct().Count()} regions, connected={seen.Count == n}, overlap={overlap}, deterministic={same}");
            }
            Check(!WorldLayout.Generate(48, chips, 0, 1).Rooms.SequenceEqual(WorldLayout.Generate(48, chips, 0, 2).Rooms), "different seeds differ");
            var shafts = WorldLayout.Generate(30, new[] { new WorldLayout.Chip(1, 3) }, 3, 7);
            Check(shafts.Rooms.All(r => r.Cells.Width == 1 && r.Cells.Height == 3) && shafts.Rooms.Select(r => r.Region).Distinct().Count() == 3, "chip filter and fixed region count");

            // corner contact is not a passage, a 3-tile wall is
            Check(WorldLayout.Contact(new Rectangle(0, 0, 320, 184), new Rectangle(320, 184, 320, 184)) == null, "corner contact is no passage");
            Check(WorldLayout.Contact(new Rectangle(0, 0, 320, 184), new Rectangle(320, 160, 320, 184)) is { Vertical: false } c && c.Gap.Height == 24, "side passage");
            Check(WorldLayout.SnapToEdges(new Rectangle(330, 10, 320, 184), new[] { new Rectangle(0, 0, 320, 184) }, 16) == new Point(320, 0), "snap flush and aligned");

            // into a map, blocked out
            var map = ProjectManager.NewMap("t/t/t");
            MapModel.Levels(map).Children.Clear();
            var world = WorldLayout.Generate(24, chips, 0, 42);
            var added = WorldLayout.AddToMap(map, world, Point.Empty, "w", blockout: true);
            bool spawns = added.All(l => l.Child("entities")!.Children.Count(MapModel.IsSpawn) == 1);
            var lrect = added.Select(l => new Rectangle(l.Int("x"), l.Int("y"), l.Int("width"), l.Int("height"))).ToList();
            bool doors = WorldLayout.Passages(lrect).All(p =>
            {
                var a = new Room(added[p.A]); var g = a.Grid(true);
                if (p.Vertical) { int y = a.Rows - 1, x0 = (p.Gap.Left - a.X) / 8, x1 = (p.Gap.Right - a.X) / 8; return Enumerable.Range(x0, x1 - x0).Any(x => g[x, y] == '0'); }
                else { int x = a.Cols - 1, y0 = (p.Gap.Top - a.Y) / 8, y1 = (p.Gap.Bottom - a.Y) / 8; return Enumerable.Range(y0, y1 - y0).Any(y => g[x, y] == '0'); }
            });
            Check(added.Count == 24 && spawns && doors, $"blockout: {added.Count} rooms, a spawn in each={spawns}, every passage open={doors}");

            // pushing: the rooms right of the resized one move with the edge
            var rooms = new List<Room> { new(MapModel.NewLevel("a", 0, 0, 320, 184)), new(MapModel.NewLevel("b", 320, 0, 320, 184)), new(MapModel.NewLevel("c", 640, 0, 320, 184)), new(MapModel.NewLevel("d", 0, 400, 320, 184)) };
            var plan = MapCanvas.PushPlan(rooms, rooms[0], new Rectangle(0, 0, 400, 184));
            Check(plan.Count == 2 && plan.All(p => p.To.X == p.Room.X + 80), "resize pushes the chain of touching rooms");

            // Studio JSON: Topo -> Studio -> Topo keeps rooms, tiles, entities and decals
            var src = ProjectManager.NewMap("t/t/t");
            MapModel.Levels(src).Children.Clear();
            WorldLayout.AddToMap(src, WorldLayout.Generate(6, chips, 2, 5), Point.Empty, "r", blockout: true);
            var l0 = MapModel.Levels(src).Children[0];
            var spring = new BinElement("spring"); spring.Set("id", 900); spring.Set("x", 40); spring.Set("y", 96); spring.Set("playerCanUse", true);
            var blk = new BinElement("dashBlock"); blk.Set("id", 901); blk.Set("x", 80); blk.Set("y", 48); blk.Set("width", 24); blk.Set("height", 16); blk.Set("tiletype", "3");
            var node = new BinElement("node"); node.Set("x", 120); node.Set("y", 40); blk.Children.Add(node);
            l0.Child("entities")!.Children.AddRange(new[] { spring, blk });
            l0.Child("fgdecals")!.Children.Add(MapCanvas.NewDecal("generic/grass_a", 100, 60));
            l0.Set("music", "music_oldsite_awake");
            src.Root.Children.Add(new BinElement("topoShellMark"));
            string json = MsMapFormat.Export(src, "t");
            var doc = System.Text.Json.Nodes.JsonNode.Parse(json)!;
            Check(doc["formatVersion"]!.GetValue<int>() == 2 && doc["tileSize"]!.GetValue<int>() == 16 && doc["layerGroups"] is System.Text.Json.Nodes.JsonArray, "export is format version 2");
            {
                static string Pv(System.Text.Json.Nodes.JsonNode? o, string k) =>
                    (o?["properties"] as System.Text.Json.Nodes.JsonArray)?.FirstOrDefault(p => p?["key"]?.GetValue<string>() == k)?["value"]?.GetValue<string>() ?? "";
                var r0j = doc["rooms"]![0]!;
                var sj = (r0j["objects"] as System.Text.Json.Nodes.JsonArray)!.FirstOrDefault(o => o!["id"]!.GetValue<string>().EndsWith("#900"));
                var dj = (r0j["objects"] as System.Text.Json.Nodes.JsonArray)!.FirstOrDefault(o => o!["layer"]!.GetValue<int>() == 4);
                string n0 = l0.Str("name"), bare = n0.StartsWith("lvl_") ? n0[4..] : n0;
                bool enc = Pv(doc, "celeste.map").Contains("topoShellMark") && Pv(doc, "celeste.package").Length > 0
                           && r0j["id"]!.GetValue<string>() == "lvl:" + bare && Pv(r0j, "celeste.cell") == "8"
                           && Pv(r0j, "celeste.import") == $"{r0j["x"]},{r0j["y"]},{r0j["width"]},{r0j["height"]}"
                           && Pv(r0j, "celeste.level").StartsWith("{\"n\":\"level\"") && Pv(r0j, "music") == "music_oldsite_awake"
                           && sj != null && sj["definition"]!.GetValue<string>() == "cel:raw:e:spring" && Pv(sj, "playerCanUse") == "true"
                           && Pv(sj, "celeste.orig").StartsWith(sj["x"] + "," + sj["y"] + ",0.5,0.5,0,1,1\nspring\nid=")
                           && dj != null && dj["definition"]!.GetValue<string>() == "Decal" && Pv(dj, "texture") == "generic/grass_a.png"
                           && (r0j["foreground"] as System.Text.Json.Nodes.JsonArray)!.All(c => c!["material"]!.GetValue<string>().StartsWith("cel:fg:"));
                Check(enc, "export writes the Studio's Celeste-bridge encoding (celeste.map/level/import/cell/orig, lvl: ids with #id, cel: materials)");
            }
            var back = ProjectManager.NewMap("t/t/t");
            MapModel.Levels(back).Children.Clear();
            var res = MsMapFormat.Import(back, json);
            static string Dump(BinElement e) => e.Name + "{" + string.Join(";", e.Attrs.Select(x => $"{x.Key}={x.Type}:{Convert.ToString(x.Value, System.Globalization.CultureInfo.InvariantCulture)}")) +
                                                "[" + string.Join(",", e.Children.Select(Dump)) + "]}";
            var a0 = MapModel.Levels(src).Children; var b0 = MapModel.Levels(back).Children;
            int identical = a0.Zip(b0).Count(p => Dump(p.First) == Dump(p.Second));
            bool shellBack = Dump(src.Root) == Dump(back.Root) && back.Package == src.Package;
            Check(a0.Count == b0.Count && identical == a0.Count && shellBack && res.BridgeRooms == a0.Count && res.Settings,
                  $"Studio JSON round trip is exact: {identical}/{a0.Count} rooms identical (attribute types, tiles, entities, decals, nodes), map settings {shellBack}");

            // with the Studio's catalogue beside the file: its material and object ids, sizes and anchors
            string studioDir = Path.Combine(Path.GetTempPath(), "topo-studio-test-" + Environment.ProcessId);
            try
            {
                Directory.CreateDirectory(Path.Combine(studioDir, ".studio"));
                Directory.CreateDirectory(Path.Combine(studioDir, "maps"));
                File.WriteAllText(Path.Combine(studioDir, ".studio", "celeste-defs.json"), """
                    {"materials":{"cel:fg:1:dirt":{"layer":"fg","char":"1","name":"dirt"}},
                     "objects":{"cel:e:spring:spring":{"type":"entity","sid":"spring","data":{"playerCanUse":true},"justification":[0.5,1],"defaultSize":[2,1]},
                                "cel:e:spring:nouse":{"type":"entity","sid":"spring","data":{"playerCanUse":false},"justification":[0.5,1],"defaultSize":[2,1]},
                                "cel:d:generic/grass_a":{"type":"decal","texture":"generic/grass_a.png","defaultSize":[2,1]}}}
                    """);
                var cj = System.Text.Json.Nodes.JsonNode.Parse(MsMapFormat.Export(src, "t", Path.Combine(studioDir, "maps", "t.map.json")))!;
                var cr = cj["rooms"]![0]!;
                var cs = (cr["objects"] as System.Text.Json.Nodes.JsonArray)!.First(o => o!["id"]!.GetValue<string>().EndsWith("#900"))!;
                var cd = (cr["objects"] as System.Text.Json.Nodes.JsonArray)!.First(o => o!["layer"]!.GetValue<int>() == 4)!;
                int chr = cr["height"]!.GetValue<int>();
                bool cat = (cr["foreground"] as System.Text.Json.Nodes.JsonArray)!.Any(c => c!["material"]!.GetValue<string>() == "cel:fg:1:dirt")
                           && cs["definition"]!.GetValue<string>() == "cel:e:spring:spring" && cs["width"]!.GetValue<float>() == 2
                           && cs["x"]!.GetValue<float>() == 4 && cs["y"]!.GetValue<float>() == chr - 1 - 96 / 8 + 1
                           && cd["definition"]!.GetValue<string>() == "cel:d:generic/grass_a" && cd["width"]!.GetValue<float>() == 2
                           && cd["x"]!.GetValue<float>() == 100 / 8f - 1;
                var cb = ProjectManager.NewMap("t/t/t");
                MapModel.Levels(cb).Children.Clear();
                MsMapFormat.Import(cb, cj.ToJsonString(), Path.Combine(studioDir, "maps", "t.map.json"));
                Check(cat && Dump(MapModel.Levels(cb).Children[0]) == Dump(l0), "export with the Studio catalogue: its tileset, placement and decal ids, sizes and anchors; still exact on import");
            }
            finally { try { Directory.Delete(studioDir, true); } catch (IOException) { } }

            // a Studio-made document: y up, materials, region colour, spawn
            string studio = "{\"formatVersion\":2,\"tileSize\":16,\"name\":\"s\",\"layerGroups\":[],\"rooms\":[" +
                "{\"id\":\"a\",\"name\":\"room_00\",\"x\":0,\"y\":0,\"width\":40,\"height\":24,\"properties\":[{\"key\":\"mapMaker.minimapRegionColor\",\"value\":\"#bc7842\"}]," +
                "\"foreground\":[{\"x\":0,\"y\":0,\"shape\":0,\"material\":\"rock\"},{\"x\":1,\"y\":0,\"shape\":2,\"material\":\"ice\"}]," +
                "\"objects\":[{\"id\":\"o\",\"definition\":\"spawn\",\"layer\":2,\"x\":2,\"y\":1,\"width\":1,\"height\":1}]}," +
                "{\"id\":\"b\",\"name\":\"room_01\",\"x\":40,\"y\":0,\"width\":40,\"height\":24}]}";
            var sm = ProjectManager.NewMap("t/t/t");
            MapModel.Levels(sm).Children.Clear();
            var sr = MsMapFormat.Import(sm, studio);
            var r0 = new Room(sr.Levels[0]);
            var sp = r0.EntitiesEl.Children.FirstOrDefault(MapModel.IsSpawn);
            Check(sr.Levels.Count == 2 && r0.Y == -192 && r0.Grid(true)[0, 23] == '1' && r0.Grid(true)[1, 23] == '3' && r0.El.Int("c") == 2
                  && sp != null && sp.Int("x") == 16 && sp.Int("y") == 184 && sr.Levels[1].Int("x") == 320
                  && WorldLayout.Contact(r0.Bounds, new Room(sr.Levels[1]).Bounds) != null,
                  "Studio document: Y up, materials, region colour, spawn, rooms touch");

            // a map made by the Studio's Celeste .bin bridge: originals restored, Studio edits applied
            {
                static System.Text.Json.Nodes.JsonObject P(string k, string v) => new() { ["key"] = k, ["value"] = v };
                static System.Text.Json.Nodes.JsonObject Cell(int x, int y, string m) => new() { ["x"] = x, ["y"] = y, ["shape"] = 0, ["material"] = m };
                const string level = """{"n":"level","a":[["name",5,"a-00"],["x",2,0],["y",2,0],["width",2,320],["height",1,24],["music",5,"m"],["dark",0,false]],"c":[{"n":"solids","a":[["innerText",7,"\n\nVV"]]},{"n":"entities"},{"n":"triggers"}]}""";
                // a spring at (16,24) whose playerCanUse lives in the Studio property; a trigger kept in the JSON form, with a node
                static System.Text.Json.Nodes.JsonObject Spring(double x, string canUse, string id = "lvl:a/e0#5") => new()
                {
                    ["id"] = id, ["definition"] = "cel:e:spring:spring", ["layer"] = 2, ["x"] = x, ["y"] = 0, ["width"] = 2, ["height"] = 1,
                    ["nodes"] = new System.Text.Json.Nodes.JsonArray(),
                    ["properties"] = new System.Text.Json.Nodes.JsonArray { P("playerCanUse", canUse), P("celeste.orig", "1,0,2,1,0,1,1\nspring\nid=3:5;x=2:16;y=1:24;playerCanUse=0\n") },
                };
                static System.Text.Json.Nodes.JsonObject Trigger(double w) => new()
                {
                    ["id"] = "lvl:a/t1#5", ["definition"] = "cel:t:cameraTargetTrigger:x", ["layer"] = 3, ["x"] = 4, ["y"] = 0, ["width"] = w, ["height"] = 2,
                    ["nodes"] = new System.Text.Json.Nodes.JsonArray { new System.Text.Json.Nodes.JsonObject { ["x"] = 9.5, ["y"] = 0.5 } },
                    ["properties"] = new System.Text.Json.Nodes.JsonArray { P("celeste.orig", "4,0,2,2,0,1,1\nJ" +
                        """{"n":"cameraTargetTrigger","a":[["id",3,5],["x",2,32],["y",2,8],["width",2,16],["height",2,16],["lerpStrength",4,1.5]],"c":[{"n":"node","a":[["x",2,80],["y",2,16]]}]}""") },
                };
                static string Doc(int roomX, string name, System.Text.Json.Nodes.JsonArray cells, System.Text.Json.Nodes.JsonArray objects) =>
                    new System.Text.Json.Nodes.JsonObject
                    {
                        ["recoveryFormatVersion"] = 1,
                        ["document"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["formatVersion"] = 2, ["tileSize"] = 16,
                            ["rooms"] = new System.Text.Json.Nodes.JsonArray
                            {
                                new System.Text.Json.Nodes.JsonObject
                                {
                                    ["id"] = "lvl:a", ["name"] = name, ["x"] = roomX, ["y"] = -3, ["width"] = 40, ["height"] = 3,
                                    ["properties"] = new System.Text.Json.Nodes.JsonArray { P("music", "m"), P("dark", "false"), P("celeste.import", "0,-3,40,3"), P("celeste.cell", "8"), P("celeste.level", level) },
                                    ["foreground"] = cells, ["objects"] = objects,
                                },
                            },
                        },
                    }.ToJsonString();
                MapBin Load(string doc) { var m = ProjectManager.NewMap("t/t/t"); MapModel.Levels(m).Children.Clear(); MsMapFormat.Import(m, doc); return m; }

                var lv = MapModel.Levels(Load(Doc(0, "a-00", new() { Cell(0, 0, "cel:fg:V:tower"), Cell(1, 0, "cel:fg:V:tower") }, new() { Spring(1, "true"), Trigger(2) }))).Children[0];
                var bsp = lv.Child("entities")!.Children[0]; var tr = lv.Child("triggers")!.Children[0];
                bool untouched = lv.Str("name") == "a-00" && lv.Find("height")!.Type == BinType.Byte && lv.Find("dark")!.Value is false
                                 && lv.Child("solids")!.Str("innerText") == "\n\nVV" && bsp.Int("x") == 16 && bsp.Int("y") == 24 && bsp.Find("x")!.Type == BinType.Short
                                 && bsp.Find("playerCanUse")!.Value is true && bsp.Int("id") == 5 && tr.Int("id") == 5 && tr.Find("lerpStrength")!.Type == BinType.Float
                                 && tr.Int("width") == 16 && tr.Children.Count == 1 && tr.Children[0].Int("x") == 80;
                Check(untouched, "bridge map (recovery file): untouched room and objects come back exactly (types, ids, nodes, JSON records)");

                lv = MapModel.Levels(Load(Doc(5, "renamed", new() { Cell(0, 0, "cel:fg:V:tower"), Cell(1, 0, "cel:fg:V:tower"), Cell(5, 1, "cel:fg:3:snow") },
                                              new() { Spring(3, "false"), Trigger(4), Spring(1, "true", "copy") }))).Children[0];
                var springs = lv.Child("entities")!.Children; tr = lv.Child("triggers")!.Children[0];
                var g = new Room(lv).Grid(true);
                bool edits = lv.Str("name") == "lvl_renamed" && lv.Int("x") == 40 && g[5, 1] == '3' && g[0, 2] == 'V'
                             && springs.Count == 2 && springs[0].Int("x") == 32 && springs[0].Find("playerCanUse")!.Value is false
                             && springs[1].Int("x") == 16 && springs[1].Int("id") != 5
                             && tr.Int("width") == 32 && tr.Int("x") == 32 && tr.Children[0].Int("x") == 80;
                Check(edits, $"bridge map: moved and renamed room, painted tile, moved spring, edited property, widened trigger, copied object " +
                             $"(name {lv.Str("name")}, x {lv.Int("x")}, springs {string.Join(" ", springs.Select(s => s.Str("id") + "@" + s.Int("x")))}, trigger x {tr.Int("x")} w {tr.Int("width")})");
            }

            // generated terrain: every doorway open and reachable from the room's spawns at the tier's tech
            foreach (int diff in new[] { 0, 1, 2, 3 })
                foreach (int seed in new[] { 3, 42, 977 })
                {
                    var tm = ProjectManager.NewMap("t/t/t");
                    MapModel.Levels(tm).Children.Clear();
                    var tl = WorldLayout.AddToMap(tm, WorldLayout.Generate(40, chips, 0, seed), Point.Empty, "t", blockout: false);
                    var forms = RoomTerrain.Fill(tm, tl, diff, seed, _ => '1', '0');
                    var tiers = RoomTerrain.Tiers(tl, tl, diff);
                    var doorsOf = RoomTerrain.Doors(tl);
                    var bad = new List<string>();
                    foreach (var l in tl)
                    {
                        var room = new Room(l);
                        var starts = room.EntitiesEl.Children.Where(MapModel.IsSpawn).Select(e => (e.Int("x") / 8, (e.Int("y") - 1) / 8)).ToList();
                        var an = RoomAnalysis.Analyze(room, tiers[l] == 0 ? Tech.NoDash : Tech.Basic, starts);
                        int want = doorsOf[l].Count, got = an.Exits.Count, reached = an.Exits.Count(e => e.Reached);
                        if (starts.Count == 0 || got < want || reached < got)
                            bad.Add($"{l.Str("name")} {forms[tl.IndexOf(l)]} {room.Cols}x{room.Rows} tier {tiers[l]}: spawns {starts.Count}, doors {want}, exits {got}, reached {reached} " +
                                    string.Join(" ", an.Exits.Where(e => !e.Reached).Select(e => e.Label)));
                    }
                    var again = ProjectManager.NewMap("t/t/t");
                    MapModel.Levels(again).Children.Clear();
                    var tl2 = WorldLayout.AddToMap(again, WorldLayout.Generate(40, chips, 0, seed), Point.Empty, "t", blockout: false);
                    RoomTerrain.Fill(again, tl2, diff, seed, _ => '1', '0');
                    bool det = tl.Zip(tl2).All(p => new Room(p.First).Grid(true).Serialize() == new Room(p.Second).Grid(true).Serialize());
                    Check(bad.Count == 0 && det, $"terrain {RoomTerrain.Difficulties[diff]} seed {seed}: {tl.Count - bad.Count}/{tl.Count} rooms traversable, " +
                          $"{forms.Distinct().Count()} forms, deterministic={det}" + (bad.Count > 0 ? Environment.NewLine + "    " + string.Join(Environment.NewLine + "    ", bad.Take(12)) : ""));
                }

            MetroidvaniaTest(Check);
        }
        catch (Exception ex) { Console.WriteLine("world: FAIL " + ex); failed++; }
        return failed;
    }

    /// <summary>
    /// Metroidvania worlds: every planned door and no other, the same world from the same seed, and a plan the progression
    /// checker can finish: every room and item reached, nobody stranded, and the locks do lock.
    /// </summary>
    private static void MetroidvaniaTest(Action<bool, string> check)
    {
        // a second world beside the first: its own names, and the first one's tags stay exactly as they were
        {
            var world = Metroidvania.Generate(new Metroidvania.Options { Rooms = 24, Seed = 5 });
            var map = ProjectManager.NewMap("t/t/t");
            MapModel.Levels(map).Children.Clear();
            var a = WorldLayout.AddToMap(map, world, Point.Empty, "w", blockout: true);
            var one = Metroidvania.Tags(world, a, "w");
            var b = WorldLayout.AddToMap(map, world, WorldLayout.OriginBeside(map), "v", blockout: true);
            var two = Metroidvania.Tags(world, b, "v", one);
            string first = one.ToJson()["gates"]!.ToJsonString();
            bool kept = first.Contains("\"at\"") && two.ToJson()["gates"]!.ToJsonString().StartsWith(first[..^1]);
            check(kept && two.Items.Select(i => i.Name).Distinct().Count() == 2 * one.Items.Select(i => i.Name).Distinct().Count(), "metroidvania: a second world keeps the first one's tags and gets its own names");

            // closed walls survive a rename and can be opened again; undo brings the tags back with the map
            var closed = a.SelectMany((l, i) => a.Skip(i + 1).Select(o => (l, o))).First(p => WorldLayout.IsSealed(p.l, p.o));
            string old = new Room(closed.o).Name;
            WorldLayout.RenameSealed(map, old, "renamed");
            closed.o.Set("name", "lvl_renamed");
            bool still = WorldLayout.IsSealed(closed.l, closed.o), opened = WorldLayout.Unseal(closed.l, closed.o) && !WorldLayout.IsSealed(closed.l, closed.o);
            ProgressionStore.Save(null, one);
            var before = map.Root.Clone();
            ProgressionStore.Snapshot(before, null);
            ProgressionStore.Save(null, two);
            var after = map.Root.Clone();
            ProgressionStore.Restore(before, after, null);
            bool undone = ProgressionStore.Load(null).ToJson().ToJsonString() == one.ToJson().ToJsonString();
            ProgressionStore.Restore(after, before, null);
            bool redone = ProgressionStore.Load(null).ToJson().ToJsonString() == two.ToJson().ToJsonString();
            ProgressionStore.Save(null, new ProgressionSpec());
            check(still && opened && undone && redone, $"metroidvania: closed walls follow a rename={still} and reopen={opened}; tags undo={undone}, redo={redone}");
        }
        foreach (int count in new[] { Metroidvania.MinRooms, 13, 24, 40, 80, Metroidvania.MaxRooms })
            foreach (int seed in new[] { 1, 42, 977 })
            {
                var opts = new Metroidvania.Options { Rooms = count, Seed = seed };
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var world = Metroidvania.Generate(opts);
                long ms = clock.ElapsedMilliseconds;
                var twin = Metroidvania.Generate(opts);
                var plan = world.Plan!;
                bool same = world.Rooms.SequenceEqual(twin.Rooms) && world.Links!.SetEquals(twin.Links!);

                (MapBin Map, List<BinElement> Levels, ProgressionSpec Spec) Build(int terrain)
                {
                    var map = ProjectManager.NewMap("t/t/t");
                    MapModel.Levels(map).Children.Clear();
                    var levels = WorldLayout.AddToMap(map, world, Point.Empty, "w", blockout: terrain == 1);
                    if (terrain == 2) RoomTerrain.Fill(map, levels, 1, seed, _ => '1', '0');
                    Metroidvania.PlaceCollectibles(map, world, levels);
                    return (map, levels, Metroidvania.Tags(world, levels, "w"));
                }
                foreach (int terrain in new[] { 1, 2 })
                {
                    var (map, levels, spec) = Build(terrain);
                    var bad = new List<string>();
                    var rects = levels.Select(l => new Room(l).Bounds).ToList();
                    for (int i = 0; i < rects.Count; i++) for (int j = i + 1; j < rects.Count; j++) if (rects[i].IntersectsWith(rects[j])) bad.Add($"rooms {i} and {j} overlap");
                    var res = Progression.Analyze(map, spec, strandLimit: 2000);
                    var index = levels.Select((l, i) => (Name: new Room(l).Name, i)).ToDictionary(x => x.Name, x => x.i);
                    var doors = res.Graph.Openings.Where(o => o.Status == "connected")
                        .Select(o => (index[o.Room.Name], index[o.Neighbor!.Name])).Select(d => (Math.Min(d.Item1, d.Item2), Math.Max(d.Item1, d.Item2))).ToHashSet();
                    if (!doors.SetEquals(world.Links!)) bad.Add($"doors differ from the plan: missing {string.Join(" ", world.Links!.Except(doors))}, extra {string.Join(" ", doors.Except(world.Links!))}");
                    bad.AddRange(res.Graph.Openings.Where(o => o.Status != "connected").Select(o => $"{o.Room.Name} {o.Exit.Label} is {o.Status}"));
                    if (res.RoomSphere.Count != levels.Count || !res.GoalReached) bad.Add($"{res.RoomSphere.Count} rooms reached, goal {res.GoalReached}");
                    bad.AddRange(res.Issues); bad.AddRange(res.Stranded); bad.AddRange(res.Unreachable.Select(u => u.ToString()));
                    bad.AddRange(res.Suggestions);
                    // without any item the player stays in the first area, and one boss short the goal stays shut
                    var locked = ProgressionSpec.FromJson(spec.ToJson());
                    locked.Items.RemoveAt(locked.Items.FindIndex(i => i.Name == Metroidvania.BossToken));
                    if (Progression.Analyze(map, locked, strandLimit: 0).GoalReached) bad.Add("the goal opens with a boss left");
                    if (res.RoomSphere.Any(kv => kv.Value == 0 && plan.Rooms[index[kv.Key.Name]].Area > 0)) bad.Add("a later area is open from the start");
                    int hearts = levels.Sum(l => l.Child("entities")!.Children.Count(e => e.Name == "blackGem")), berries = levels.Sum(l => l.Child("entities")!.Children.Count(e => e.Name == "strawberry"));
                    int wanted = plan.Rooms.Count(r => r.Berry);
                    if (hearts != 1 || berries != wanted) bad.Add($"{hearts} hearts, {berries}/{wanted} strawberries");
                    string walk = "";
                    if (terrain == 2 && count <= 40)
                    {
                        var moved = Progression.Analyze(map, spec, movement: true, tech: Tech.Advanced, strandLimit: 2000);
                        walk = $", on foot {moved.RoomSphere.Count}/{levels.Count} rooms, {moved.Stranded.Count} stranded";
                        if (moved.RoomSphere.Count != levels.Count || !moved.GoalReached || moved.Stranded.Count > 0) bad.AddRange(moved.Issues.Concat(moved.Stranded).Prepend("movement model:"));
                    }
                    var box = rects.Aggregate(Rectangle.Union);
                    check(bad.Count == 0 && same && levels.Count == count, $"metroidvania {count} seed {seed} {(terrain == 1 ? "walls" : "terrain")}: {plan.Areas} areas, {plan.Links.Count} doors, " +
                        $"{res.Spheres.Count} spheres, {berries} berries, {box.Width / 320}x{box.Height / 184} screens, {plan.DroppedLoops} loops dropped, {ms} ms, deterministic={same}{walk}" +
                        (bad.Count > 0 ? Environment.NewLine + "    " + string.Join(Environment.NewLine + "    ", bad.Take(8)) : ""));
                }
            }
    }

    /// <summary>
    /// <c>Topo --studio-compare &lt;map.json&gt; &lt;original.bin&gt;</c>: imports a Metroidvania Studio map that its Celeste
    /// bridge made from <paramref name="a"/>[1] and lists every room, attribute, tile and object that differs.
    /// </summary>
    internal static int StudioCompare(string[] a)
    {
        if (a.Length < 2) { Console.Error.WriteLine("usage: Topo --studio-compare <map.json> <original.bin>"); return 2; }
        var orig = MapBin.Load(a[1]);
        var map = ProjectManager.NewMap("t/t/t");
        MapModel.Levels(map).Children.Clear();
        var res = MsMapFormat.Import(map, File.ReadAllText(a[0]));
        var want = MapModel.Levels(orig).Children.ToDictionary(l => l.Str("name"));
        int diffs = 0, rooms = 0, objs = 0;
        void D(string s) { if (diffs++ < (Environment.GetEnvironmentVariable("TOPO_DIFFS") is { } lim ? int.Parse(lim) : 60)) Console.WriteLine("  " + s); }
        static string V(BinAttr? x) => x == null ? "∅" : $"{x.Value}({x.Type})";
        static string Key(BinElement e) => e.Name + "@" + e.Str("id") + ":" + e.Str("x") + "," + e.Str("y") + (e.Name == "decal" ? ":" + e.Str("texture") : "");
        foreach (var got in res.Levels)
        {
            string name = got.Str("name");
            if (!want.Remove(name, out var w)) { D($"{name}: not in the .bin"); continue; }
            rooms++;
            foreach (var at in w.Attrs.Select(x => x.Key).Union(got.Attrs.Select(x => x.Key)))
            {
                var x = w.Find(at); var y = got.Find(at);
                if (V(x) != V(y)) D($"{name}.{at}: bin {V(x)} vs import {V(y)}");
            }
            foreach (bool fg in new[] { true, false })
            {
                string s1 = new Room(w).Grid(fg).Serialize(), s2 = new Room(got).Grid(fg).Serialize();
                if (s1 != s2)
                {
                    var g1 = new Room(w).Grid(fg); var g2 = new Room(got).Grid(fg);
                    int n = 0; string first = "";
                    for (int yy = 0; yy < Math.Min(g1.Rows, g2.Rows); yy++) for (int xx = 0; xx < Math.Min(g1.Cols, g2.Cols); xx++)
                        if (g1[xx, yy] != g2[xx, yy]) { if (n++ == 0) first = $" first at {xx},{yy}: '{g1[xx, yy]}' vs '{g2[xx, yy]}'"; }
                    D($"{name} {(fg ? "fg" : "bg")} tiles: {n} differ{first}");
                }
            }
            foreach (string list in new[] { "entities", "triggers", "fgdecals", "bgdecals" })
            {
                var l1 = w.Child(list)?.Children ?? new(); var l2 = got.Child(list)?.Children ?? new();
                objs += l1.Count;
                var k2 = l2.GroupBy(Key).ToDictionary(g => g.Key, g => g.ToList());
                foreach (var e in l1)
                {
                    if (!k2.TryGetValue(Key(e), out var m) || m.Count == 0) { D($"{name} {list}: missing {Key(e)}"); continue; }
                    var e2 = m[0]; m.RemoveAt(0);
                    foreach (var at in e.Attrs.Select(x => x.Key).Union(e2.Attrs.Select(x => x.Key)))
                        if (V(e.Find(at)) != V(e2.Find(at))) D($"{name} {Key(e)}.{at}: bin {V(e.Find(at))} vs import {V(e2.Find(at))}");
                    var n1 = e.Children.Where(c => c.Name == "node").Select(c => c.Str("x") + "," + c.Str("y"));
                    var n2 = e2.Children.Where(c => c.Name == "node").Select(c => c.Str("x") + "," + c.Str("y"));
                    if (!n1.SequenceEqual(n2)) D($"{name} {Key(e)} nodes: bin {string.Join(" ", n1)} vs import {string.Join(" ", n2)}");
                }
                foreach (var extra in k2.Values.SelectMany(v => v)) D($"{name} {list}: extra {Key(extra)}");
            }
        }
        foreach (var n in want.Keys) D($"{n}: missing from the import");
        Console.WriteLine($"{Path.GetFileName(a[0])}: {rooms} rooms and {objs} objects compared, {diffs} difference(s)");
        return diffs == 0 ? 0 : 1;
    }

    public static int Run(string[] args)
    {
        string? modDir = GameLink.FindModDir();
        string maps = args.Length > 0 ? args[0] : Path.Combine(modDir ?? ".", "Maps");
        int failed = 0, ok = 0;

        foreach (string file in Directory.EnumerateFiles(maps, "*.bin", SearchOption.AllDirectories))
        {
            string tmp = Path.Combine(Path.GetTempPath(), "celmv_" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                var map = MapBin.Load(file);
                map.Save(tmp);
                byte[] a = File.ReadAllBytes(file), b = File.ReadAllBytes(tmp);
                if (a.AsSpan().SequenceEqual(b)) { ok++; continue; }
                int at = 0;
                while (at < a.Length && at < b.Length && a[at] == b[at]) at++;
                // A different encoding of the same tree is fine (e.g. a writer that stored small ints as Int32).
                bool sameTree = Dump(MapBin.Load(tmp).Root) == Dump(map.Root);
                if (!sameTree) failed++;
                Console.WriteLine($"{(sameTree ? "REENCODED" : "DIFF")}  {file}: {a.Length} vs {b.Length} bytes, first difference at {at}");
            }
            catch (Exception ex) { failed++; Console.WriteLine("ERROR " + file + ": " + ex.Message); }
            finally { File.Delete(tmp); }
        }
        Console.WriteLine($"round-trip: {ok} identical, {failed} failed");
        failed += AssetTest(maps);
#if TOPO_AI
        failed += MediaTest();
        failed += DesignTest();
        failed += ProgressionTest();
        failed += MechanicsTest();
#else
        Console.WriteLine("standard edition: AI media and agent-tool tests skipped (not built in)");
#endif
        failed += EditorToolsTest();
        failed += WorldTest();
        failed += WfcTest();

        try
        {
            var gen = new PcgGenerator();
            Console.WriteLine("solid tilesets: " + string.Join(", ", gen.SolidTilesets().Select(t => t.Glyph + "=" + t.Name)));
            var res = gen.Generate(new PcgOptions { Seed = "celeste", NbRooms = 4, Background = "bg_1" }, s => Console.WriteLine("  lua: " + s));
            Console.WriteLine($"generated {res.Rooms.Count} rooms in {res.Elapsed.TotalSeconds:0.00}s, seed {res.Seed}, playable={res.AllPlayable}");
            foreach (var r in res.Rooms)
                Console.WriteLine($"  {r.Name} at {r.X},{r.Y} {r.WTiles}x{r.HTiles} tiles, {r.Entities.Count} entities: " +
                                  string.Join(" ", r.Entities.GroupBy(e => e.Name).Select(g => g.Key + "×" + g.Count())));

            var res2 = gen.Generate(new PcgOptions { Seed = "celeste", NbRooms = 4, Background = "bg_1" }, _ => { });
            bool same = res.Rooms.Count == res2.Rooms.Count &&
                        res.Rooms.Zip(res2.Rooms).All(p => p.First.Fg.SequenceEqual(p.Second.Fg));
            Console.WriteLine("deterministic for same seed: " + same);
            if (!same) failed++;

            // room-by-room layouts: each shape builds a connected skeleton seleCte accepts, no overlapping rooms, deterministic
            foreach (var (id, _, _) in PcgLayouts.All.Where(l => l.Id != "random"))
                foreach (int n in new[] { 3, 7, 12 })
                {
                    try
                    {
                        var lo = new PcgOptions { Seed = "layout", NbRooms = n, Layout = id, TriesLimit = 2 };
                        var lr = gen.Generate(lo, _ => { });
                        var lr2 = gen.Generate(lo, _ => { });
                        var rects = lr.Rooms.Select(r => new System.Drawing.Rectangle(r.X, r.Y, r.W, r.H)).ToList();
                        bool overlap = rects.Where((r, i) => rects.Skip(i + 1).Any(q => q.IntersectsWith(r))).Any();
                        bool sameLayout = lr.Rooms.Count == lr2.Rooms.Count && lr.Rooms.Zip(lr2.Rooms).All(q => q.First.X == q.Second.X && q.First.Y == q.Second.Y && q.First.Fg.SequenceEqual(q.Second.Fg));
                        bool layoutOk = lr.Rooms.Count >= Math.Min(n, 2) && lr.Route.Count >= 1 && !overlap && sameLayout;
                        Console.WriteLine($"layout {id} n={n}: {lr.Rooms.Count} rooms, route {lr.Route.Count}, playable={lr.AllPlayable}{(overlap ? " OVERLAP" : "")}{(sameLayout ? "" : " NOT DETERMINISTIC")}");
                        if (!layoutOk) failed++;
                    }
                    catch (Exception ex) { Console.WriteLine($"layout {id} n={n} FAILED: {ex.Message}"); failed++; }
                }

            string sample = Directory.EnumerateFiles(maps, "*.bin", SearchOption.AllDirectories).First();
            var host = MapBin.Load(sample);
            int before = MapModel.Levels(host).Children.Count;
            var added = MapModel.ImportPcg(host, res, "pcg_");
            string tmp = Path.Combine(Path.GetTempPath(), "celmv_import.bin");
            host.Save(tmp);
            var back = MapBin.Load(tmp);
            int after = MapModel.Levels(back).Children.Count;
            File.Delete(tmp);
            Console.WriteLine($"import into {Path.GetFileName(sample)}: {before} -> {after} rooms ({string.Join(", ", added.Select(a => a.Str("name")))})");
            if (after != before + res.Rooms.Count) failed++;

            // pipeline: candidates, repair toward a tier, movement-model judgement
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var cand = PcgPipeline.Run(gen, new PcgPipelineOptions
            {
                Base = new PcgOptions { Seed = "celeste", NbRooms = 3 }, Candidates = 2, Repair = true, TargetTier = 2,
                Allowed = PcgPipeline.ParseAllowed(new[] { "spikes", "spinners", "refills", "jump-throughs", "crumble blocks" })
            }, _ => { });
            bool pipeOk = cand.Result.Rooms.Count == 3 && cand.Report["candidates"] is { } && cand.Score > 0
                          && cand.Result.Rooms.All(r => r.Entities.All(e => e.Name is "player" or "blackGem" || PcgPipeline.ParseAllowed(new[] { "spikes", "spinners", "refills", "jump-throughs", "crumble blocks" })!.Contains(e.Name)));
            Console.WriteLine($"pcg pipeline: best of 2 = seed \"{cand.Result.Seed}\" score {cand.Score:0.0}, {cand.Fixes.Count} repairs, {cand.Report["rooms_fully_traversable"]} traversable ({sw.ElapsedMilliseconds} ms) " + (pipeOk ? "ok" : "FAILED"));
            if (!pipeOk) failed++;
            using (var preview = PcgPipeline.Preview(cand.Result, null, null, 800))
            {
                bool prevOk = preview.Width > 0 && preview.Height > 0;
                Console.WriteLine($"pcg preview: {preview.Width}x{preview.Height} " + (prevOk ? "ok" : "FAILED"));
                if (!prevOk) failed++;
            }

            // training: a model estimated from the generated rooms, saved, used, deleted
            var corpusMap = new MapBin { Root = new BinElement("Map") };
            MapModel.ImportPcg(corpusMap, res, "t_");
            var corpus = PcgPipeline.Corpus(corpusMap).ToList();
            var tr = gen.Train(corpus, "fg", _ => { });
            const string modelName = "selftest_tmp_model";
            PcgGenerator.DeleteModel(modelName);
            var info = PcgGenerator.SaveModel(modelName, "fg", tr, "selftest");
            bool trainOk = tr.Patterns > 10 && tr.RoomsKept == corpus.Count && PcgGenerator.ModelNames().Contains(modelName);
            PcgResult? fromCustom = null;
            try { fromCustom = gen.Generate(new PcgOptions { Seed = "custom", NbRooms = 2, Model = modelName }, _ => { }); }
            catch (Exception ex) { Console.WriteLine("  custom model generation failed: " + (ex is MoonSharp.Interpreter.InterpreterException ie ? ie.DecoratedMessage : ex.Message)); }
            PcgGenerator.DeleteModel(modelName);
            trainOk &= fromCustom is { Rooms.Count: 2 } && !PcgGenerator.ModelNames().Contains(modelName);
            Console.WriteLine($"pcg train: {tr.Patterns} patterns from {tr.RoomsKept}/{tr.RoomsTotal} rooms ({tr.Entities} entities), generated {fromCustom?.Rooms.Count ?? 0} rooms from it, saved as {info.Name} then deleted " + (trainOk ? "ok" : "FAILED"));
            if (!trainOk) failed++;

            failed += RestyleTest(gen, maps);
        }
        catch (Exception ex)
        {
            failed++;
            Console.WriteLine("PCG ERROR: " + (ex is MoonSharp.Interpreter.InterpreterException ie ? ie.DecoratedMessage : ex.ToString()));
        }
        return failed == 0 ? 0 : 1;
    }

    /// <summary>PCG restyle on real rooms: borders, entities, fillers and other rooms untouched, routes kept, deterministic, tileset swap.</summary>
    private static int RestyleTest(PcgGenerator gen, string maps)
    {
        int failed = 0;
        void Check(string what, bool ok, string detail = "")
        {
            Console.WriteLine($"restyle: {what} " + (ok ? "ok" : "FAILED") + (detail.Length > 0 ? $" ({detail})" : ""));
            if (!ok) failed++;
        }
        string file = Directory.EnumerateFiles(maps, "*Stronghold*.bin", SearchOption.AllDirectories).FirstOrDefault()
                      ?? Directory.EnumerateFiles(maps, "*.bin", SearchOption.AllDirectories).First();
        var map = MapBin.Load(file);
        var all = MapModel.Levels(map).Children.Select(l => new Room(l)).ToList();
        var picked = all.Where(r => r.Cols >= 20 && r.Rows >= 15).Take(8).ToList();
        var others = all.Except(picked).ToDictionary(r => r.Name, r => r.Grid(true).Serialize());
        var fillersBefore = Fillers.Rects(map).Count;
        var origFg = picked.ToDictionary(r => r.Name, r => r.Grid(true).Clone());
        var origEnt = picked.ToDictionary(r => r.Name, r => string.Join("|", r.EntitiesEl.Children.Select(e => $"{e.Name}{e.Num("x")},{e.Num("y")}")));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var o = new RestyleOptions { Seed = "restyle", Strength = 0.7 };
        var plan = PcgRestyle.Plan(gen, picked, o, _ => { });
        var plan2 = PcgRestyle.Plan(gen, picked, new RestyleOptions { Seed = "restyle", Strength = 0.7 }, _ => { });
        Check("deterministic", plan.Zip(plan2).All(p => (p.First.Fg?.Serialize() ?? "") == (p.Second.Fg?.Serialize() ?? "")));
        // TOPO_RESTYLE_DUMP=<png path>: before (left) / after (right) of every picked room, for eyeballing
        Bitmap? dump = null;
        if (Environment.GetEnvironmentVariable("TOPO_RESTYLE_DUMP") is { Length: > 0 })
        {
            int dw = picked.Max(r => r.W), dh = picked.Sum(r => r.H + 8);
            dump = new Bitmap(dw * 2 + 8, dh);
            using var g = Graphics.FromImage(dump);
            g.Clear(Color.FromArgb(24, 24, 32));
            int y = 0;
            foreach (var r in picked) { using var img = RoomRenderJob.From(r, Autotiler.For(null, true, null), Autotiler.For(null, false, null)).Render(); if (RoomImage.Level(img.Fg, 0) is { } l) g.DrawImage(l, 0, y, r.W, r.H); y += r.H + 8; }
        }
        int changed = PcgRestyle.Apply(plan);
        if (dump != null)
        {
            using (var g = Graphics.FromImage(dump))
            {
                int y = 0, x0 = picked.Max(r => r.W) + 8;
                foreach (var r in picked) { using var img = RoomRenderJob.From(r, Autotiler.For(null, true, null), Autotiler.For(null, false, null)).Render(); if (RoomImage.Level(img.Fg, 0) is { } l) g.DrawImage(l, x0, y, r.W, r.H); y += r.H + 8; }
            }
            dump.Save(Environment.GetEnvironmentVariable("TOPO_RESTYLE_DUMP")!);
            dump.Dispose();
        }
        Console.WriteLine($"restyle: {Path.GetFileName(file)}, {picked.Count} rooms in {sw.ElapsedMilliseconds} ms (both runs)");
        foreach (var r in plan) Console.WriteLine("  " + PcgRestyle.Describe(r));
        Check("some rooms changed", changed > 0, $"{changed}/{picked.Count}");

        bool borders = true, ents = true, routes = true;
        foreach (var r in picked)
        {
            var g = r.Grid(true);
            var o0 = origFg[r.Name];
            for (int x = 0; x < r.Cols; x++) borders &= g[x, 0] == o0[x, 0] && g[x, r.Rows - 1] == o0[x, r.Rows - 1];
            for (int y = 0; y < r.Rows; y++) borders &= g[0, y] == o0[0, y] && g[r.Cols - 1, y] == o0[r.Cols - 1, y];
            ents &= origEnt[r.Name] == string.Join("|", r.EntitiesEl.Children.Select(e => $"{e.Name}{e.Num("x")},{e.Num("y")}"));
            var before = Agent.RoomAnalysis.Report(PcgRestyle.WithFg(r, o0)).Basic;
            var after = Agent.RoomAnalysis.Report(r).Basic;
            for (int i = 0; i < Math.Min(before.Exits.Count, after.Exits.Count); i++)
                if ((int)(after.Exits[i].MinTech ?? (Agent.Tech)3) > (int)(before.Exits[i].MinTech ?? (Agent.Tech)3)) { routes = false; Console.WriteLine($"  {r.Name}: exit {after.Exits[i].Label} got harder"); }
        }
        Check("borders/openings unchanged", borders);
        Check("entities unchanged", ents);
        Check("no exit got harder", routes);
        Check("other rooms and fillers untouched", Fillers.Rects(map).Count == fillersBefore &&
              all.Except(picked).All(r => others[r.Name] == r.Grid(true).Serialize()));

        var swap = PcgRestyle.Plan(gen, picked.Take(2).ToList(), new RestyleOptions { Surfaces = false, Tileset = '3' }, _ => { });
        PcgRestyle.Apply(swap);
        bool swapped = picked.Take(2).All(r => { var g = r.Grid(true); for (int y = 0; y < r.Rows; y++) for (int x = 0; x < r.Cols; x++) if (g[x, y] != '0' && g[x, y] != '3') return false; return true; });
        Check("tileset swap", swapped && swap.Sum(s => s.Swapped) > 0);

#if TOPO_AI
        // the agent tool: prefix pattern, dry run leaves the map alone, a real run is one undo step
        var host = new Agent.HeadlessHost();
        host.Load(MapBin.Load(file), file);
        var tools = new Agent.MapTools(host);
        string Text(Agent.ToolResult r) => string.Join("\n", r.Content.OfType<System.Text.Json.Nodes.JsonObject>().Where(c => c["type"]?.ToString() == "text").Select(c => c["text"]?.ToString()));
        string Snap() => string.Join("\n", MapModel.Levels(host.Map!).Children.Select(l => new Room(l).Grid(true).Serialize()));
        string s0 = Snap();
        var dry = Text(tools.Call("pcg_restyle", System.Text.Json.Nodes.JsonNode.Parse("""{"rooms":["b-0*"],"seed":"t","dry_run":true}""") as System.Text.Json.Nodes.JsonObject));
        Console.WriteLine("  " + dry.Split('\n')[0]);
        Check("tool dry run leaves the map", Snap() == s0 && dry.Contains("dry run"));
        var run = Text(tools.Call("pcg_restyle", System.Text.Json.Nodes.JsonNode.Parse("""{"rooms":["b-0*"],"seed":"t"}""") as System.Text.Json.Nodes.JsonObject));
        bool edited = Snap() != s0;
        host.Undo();
        Check("tool applies, undo restores", edited && Snap() == s0, run.Split('\n')[0]);
        string prompt = Agent.Prompts.Get("restyle_rooms", new System.Text.Json.Nodes.JsonObject { ["rooms"] = "c-*, d-01" })["messages"]![0]!["content"]!["text"]!.ToString();
        string withArgs = Agent.Prompts.RestyleRooms("a-00", null, Agent.Prompts.RestyleArgs(new RestyleOptions { Strength = 0.4, Tileset = '3' }));
        Check("agent prompt", Agent.Prompts.List().Any(p => p?["name"]?.ToString() == "restyle_rooms") && prompt.Contains("rooms=[\"c-*\", \"d-01\"]")
              && withArgs.Contains("strength=0.4") && withArgs.Contains("tileset=\"3\"") && withArgs.Contains("dry_run=true"));
#endif
        return failed;
    }

#if TOPO_AI
    /// <summary>Metroidvania progression: spheres, a one-way trap that strands the player, a sealed room and dead tags.</summary>
    private static int ProgressionTest()
    {
        int failed = 0;
        void Check(string name, bool ok, string? detail = null)
        {
            Console.WriteLine($"{name}: {(ok ? "ok" : "FAILED" + (detail != null ? " " + detail : ""))}");
            if (!ok) failed++;
        }
        var map = new MapBin { Root = new BinElement("Map") };
        var host = new HeadlessHost();
        host.Load(map);
        var tools = new MapTools(host);
        string Call(string tool, string json)
        {
            var r = tools.Call(tool, System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject);
            return (r.IsError ? "ERROR " : "") + string.Join("\n", r.Content.OfType<System.Text.Json.Nodes.JsonObject>().Where(c => c["type"]?.ToString() == "text").Select(c => c["text"]?.ToString()));
        }

        // a (spawn) -> b -> c (crystal heart) in a row; d below a holds the dash2 upgrade that opens b's right side
        Call("build_room", """{"name":"a","x":0,"y":0,"width":320,"height":184,"fill":"border","ops":[{"op":"rect","x":1,"y":20,"w":38,"h":2}],"exits":[{"side":"right","from":17,"to":19}]}""");
        Call("build_room", """{"name":"b","attach":{"room":"a","side":"right"},"fill":"border","ops":[{"op":"rect","x":1,"y":20,"w":38,"h":2}],"exits":[{"side":"left","from":17,"to":19},{"side":"right","from":17,"to":19}],"spawn":{"x":20,"y":160}}""");
        Call("build_room", """{"name":"c","attach":{"room":"b","side":"right"},"fill":"border","ops":[{"op":"rect","x":1,"y":20,"w":38,"h":2}],"exits":[{"side":"left","from":17,"to":19}],"spawn":{"x":20,"y":160},"entities":[{"name":"heartGem","x":160,"y":140}]}""");
        Call("build_room", """{"name":"d","x":0,"y":184,"width":320,"height":184,"fill":"border","ops":[{"op":"rect","x":1,"y":20,"w":38,"h":2}],"spawn":{"x":40,"y":160}}""");
        Call("connect_rooms", """{"room_a":"a","room_b":"d","width":4}""");

        Call("progression", """{"action":"tag_item","name":"dash2","room":"d"}""");
        string gate = Call("progression", """{"action":"tag_gate","room":"b","side":"right","needs":["dash2"]}""");
        string an = Call("progression", """{"action":"analyze","list_rooms":true}""");
        Check("progression: item opens a gate in sphere 1", !gate.StartsWith("ERROR") && an.Contains("\"completable\":true") && an.Contains("\"opened_by\":\"dash2\"")
              && an.Contains("\"rooms_reached\":\"4/4\"") && !an.Contains("stranded"), gate + " | " + an);

        // d's top becomes a one-way drop: the player can fall in and get dash2 but never climb back out
        Call("progression", """{"action":"tag_gate","room":"d","side":"top","dir":"out","needs":["never"]}""");
        string trap = Call("progression", """{"action":"analyze"}""");
        Check("progression: one-way room strands the player", trap.Contains("\"stranded\"") && trap.Contains("d via top"), trap);

        // sealed both ways: d and its item can't be reached, the heart can't be either, and a gate needs an item nothing gives
        Call("progression", """{"action":"tag_gate","room":"d","side":"top","dir":"in","needs":["never"]}""");
        Call("progression", """{"action":"tag_gate","room":"c","side":"left","needs":["grapple"]}""");
        string sealedRoom = Call("progression", """{"action":"analyze"}""");
        Check("progression: sealed room, unreachable item and goal, missing item", sealedRoom.Contains("\"completable\":false") && sealedRoom.Contains("dash2 in d")
              && sealedRoom.Contains("no item gives 'grapple'") && sealedRoom.Contains("Goal c"), sealedRoom);

        // flags count as items: a flag set in a counts, so a gate needing it is open from the start
        Call("progression", """{"action":"clear"}""");
        Call("add_entity", """{"room":"a","name":"everest/flagTrigger","trigger":true,"x":40,"y":120,"attrs":{"flag":"lever1","width":16,"height":16}}""");
        Call("progression", """{"action":"tag_gate","room":"b","side":"right","needs":["flag:lever1"]}""");
        string flags = Call("progression", """{"action":"analyze"}""");
        Check("progression: flags set in the map are items", flags.Contains("flag:lever1") && flags.Contains("\"completable\":true"), flags);

        // movement mode runs the room model (no crash, same answer on this open layout)
        string mv = Call("progression", """{"action":"analyze","movement":true}""");
        Check("progression: movement mode", !mv.StartsWith("ERROR") && mv.Contains("\"start_room\":\"a\""), mv);
        return failed;
    }
#endif

#if TOPO_AI
    /// <summary>Movement model mechanics: a thick dream block crossed by a straight dash, a jellyfish glide over a wide pit, lock blocks and keys.</summary>
    private static int MechanicsTest()
    {
        int failed = 0;
        void Check(string name, bool ok, string? detail = null)
        {
            Console.WriteLine($"{name}: {(ok ? "ok" : "FAILED" + (detail != null ? " " + detail : ""))}");
            if (!ok) failed++;
        }
        var map = new MapBin { Root = new BinElement("Map") };
        var host = new HeadlessHost();
        host.Load(map);
        var tools = new MapTools(host);
        string Call(string tool, string json)
        {
            var r = tools.Call(tool, System.Text.Json.Nodes.JsonNode.Parse(json) as System.Text.Json.Nodes.JsonObject);
            return (r.IsError ? "ERROR " : "") + string.Join("\n", r.Content.OfType<System.Text.Json.Nodes.JsonObject>().Where(c => c["type"]?.ToString() == "text").Select(c => c["text"]?.ToString()));
        }
        Room RoomOf(string n) => MapModel.Levels(map).Children.Select(l => new Room(l)).First(r => r.Name == n);
        bool Reaches(string room, string side, Tech tech = Tech.Basic, ISet<string>? off = null) =>
            RoomAnalysis.Analyze(RoomOf(room), tech, null, off).Exits.Any(e => e.Side == side && e.Reached);

        // a 10-row dream slab over the whole room: jumping only gets into it; a dash straight up carries the player through
        string d = Call("build_room", """{"name":"dream","x":0,"y":0,"width":320,"height":184,"fill":"border","ops":[{"op":"rect","x":1,"y":20,"w":38,"h":2}],"exits":[{"side":"top","from":18,"to":21}],"spawn":{"x":40,"y":160},"entities":[{"name":"dreamBlock","x":8,"y":40,"width":304,"height":80}]}""");
        Check("mechanics: dash through a thick dream block", !d.StartsWith("ERROR") && Reaches("dream", "top") && !Reaches("dream", "top", Tech.Basic, new HashSet<string> { "dream" }), d);

        // a 24-tile spiked pit from a ledge down to a lower floor: too far to jump, a jellyfish glides it
        string g = Call("build_room", """{"name":"glide","x":0,"y":400,"width":320,"height":184,"fill":"border","ops":[{"op":"rect","x":1,"y":12,"w":8,"h":10},{"op":"rect","x":32,"y":20,"w":7,"h":2}],"exits":[{"side":"right","from":16,"to":19}],"spawn":{"x":24,"y":96},"entities":[{"name":"spikesUp","x":72,"y":168,"width":184},{"name":"glider","x":48,"y":92}]}""");
        Check("mechanics: jellyfish glides a wide pit", !g.StartsWith("ERROR") && Reaches("glide", "right", Tech.Advanced) && !Reaches("glide", "right", Tech.Advanced, new HashSet<string> { "glider" }), g);

        // a lock block filling the exit: opened by a reachable key, open when the key comes from another room, shut when the key is sealed away
        string l = Call("build_room", """{"name":"lock","x":0,"y":800,"width":320,"height":184,"fill":"border","ops":[{"op":"rect","x":1,"y":20,"w":38,"h":2}],"exits":[{"side":"right","from":16,"to":19}],"spawn":{"x":40,"y":160},"entities":[{"name":"lockBlock","x":288,"y":128},{"name":"key","x":120,"y":150}]}""");
        bool withKey = Reaches("lock", "right");
        var lockRoom = RoomOf("lock");
        var key = lockRoom.EntitiesEl.Children.First(e => e.Name == "key");
        key.Set("x", 204); key.Set("y", 44);
        Call("draw_tiles", """{"room":"lock","ops":[{"op":"rect","x":23,"y":3,"w":5,"h":5},{"op":"clear","x":25,"y":5,"w":1,"h":1}]}""");
        bool sealedKey = Reaches("lock", "right");
        lockRoom.EntitiesEl.Children.Remove(key);
        bool carriedKey = Reaches("lock", "right");
        Check("mechanics: lock blocks and keys", !l.StartsWith("ERROR") && withKey && !sealedKey && carriedKey, $"with key {withKey}, sealed key {sealedKey}, carried key {carriedKey} | {l}");
        return failed;
    }
#endif
}
