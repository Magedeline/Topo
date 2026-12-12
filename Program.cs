namespace CELMapViewer;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string? map = null, room = null;
#if TOPO_AI
        bool mcp = false, readOnly = false;
        int port = 0;
#endif
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--map" when i + 1 < args.Length: map = args[++i]; break;
                case "--room" when i + 1 < args.Length: room = args[++i]; break;
                case "--selftest": return SelfTest.Run(args.Skip(i + 1).ToArray());
                case "--world-test": return SelfTest.WorldTest() == 0 ? 0 : 1;
                case "--wfc-test": return SelfTest.WfcTest() == 0 ? 0 : 1;
                case "--studio-compare": return SelfTest.StudioCompare(args.Skip(i + 1).ToArray());
                case "--world": return WorldCli(args.Skip(i + 1).ToArray());
#if TOPO_AI
                case "--regen-map": return RegenMapCli(args.Skip(i + 1).ToArray());
#endif
                case "--studio-export": return StudioCli(args.Skip(i + 1).ToArray(), export: true);
                case "--studio-import": return StudioCli(args.Skip(i + 1).ToArray(), export: false);
#if TOPO_AI
                case "--score": return ScoreCli(args.Skip(i + 1).ToArray());
                case "--bench": return Agent.AnalyzerBench.Run(args.Skip(i + 1).ToArray());
                case "--gen-sample": return GenSample(args.Skip(i + 1).ToArray());
                case "--bench-room": return Agent.AnalyzerBench.DumpRoom(args.Skip(i + 1).ToArray());
                case "--script": return ScriptCli(args.Skip(i + 1).ToArray());
                case "--new-project": return NewProjectCli(args.Skip(i + 1).ToArray());
                case "--mcp": mcp = true; break;
                case "--read-only": readOnly = true; break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out int pp): port = pp; i++; break;
                case "--mcp-bridge":
                    return Agent.McpServer.RunBridge(i + 1 < args.Length ? args[i + 1] : $"http://localhost:{Agent.McpServer.DefaultPort}/mcp");
#else
                case "--mcp" or "--mcp-bridge":
                    Console.Error.WriteLine("This is the standard Topo edition, which has no AI or MCP features. Use the Topo + AI edition for those.");
                    return 2;
#endif
                default:
                    if (map == null && args[i].EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) map = args[i];
                    break;
            }
        }

#if TOPO_AI
        if (mcp) return RunMcp(map, readOnly, port);
#endif

        ApplicationConfiguration.Initialize();
        Themes.Select(AppSettings.Load().Theme);
        ThemeApplier.Install();
        Application.Run(new MainForm(map, room));
        return 0;
    }

    /// <summary>
    /// <c>Topo --world &lt;map.bin&gt; &lt;rooms&gt; [--seed N] [--regions N] [--chips 1x1,2x1,…] [--prefix world] [--terrain none|walls|full] [--difficulty easy|normal|hard|progressive] [--replace] [--tile c]</c>:
    /// adds a generated world layout to a map (created when missing) with generated terrain (default <c>full</c>, normal
    /// difficulty, tilesets by region colour unless --tile), blocked-out walls (<c>walls</c>) or nothing (<c>none</c>, or --empty).
    /// </summary>
    private static int WorldCli(string[] a)
    {
        string? Opt(string name) { int i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
        var valued = new[] { "--seed", "--regions", "--chips", "--prefix", "--tile", "--terrain", "--difficulty", "--ml-style", "--abilities" };
        var pos = a.Where((x, i) => !x.StartsWith("--") && (i == 0 || !valued.Contains(a[i - 1]))).ToList();
        if (pos.Count < 2 || !int.TryParse(pos[1], out int count))
        {
            Console.Error.WriteLine("usage: Topo --world <map.bin> <rooms> [--seed N] [--regions N] [--chips 1x1,2x1,…] [--prefix world] [--terrain none|walls|full] [--difficulty easy|normal|hard|progressive] [--replace] [--tile c] [--metroidvania [--abilities \"dash,grapple,…\"] [--no-shortcuts] [--no-challenges] [--check-on-foot] (areas, locks and bosses, 8-100 rooms; --regions sets the areas)] [--ml [--ml-style indoor|outdoor|open] (AI edition: terrain from the trained ONNX model)]");
            return 2;
        }
        string path = Path.GetFullPath(pos[0]);
        int seed = int.TryParse(Opt("--seed"), out int s) ? s : Random.Shared.Next(1, int.MaxValue);
        int regions = int.TryParse(Opt("--regions"), out int r) ? r : 0;
        var chips = Opt("--chips") is { } cs ? cs.Split(',').Select(WorldLayout.ParseChip).OfType<WorldLayout.Chip>().ToList() : WorldLayout.AllChips.ToList();
        bool exists = File.Exists(path);
        var map = exists ? MapBin.Load(path) : ProjectManager.NewMap(Path.GetFileNameWithoutExtension(path));
        if (!exists || a.Contains("--replace")) MapModel.Levels(map).Children.Clear();
        WorldLayout.World world;
        try
        {
            world = !a.Contains("--metroidvania") ? WorldLayout.Generate(count, chips, regions, seed) : Metroidvania.Generate(new Metroidvania.Options
            {
                Rooms = count, Areas = regions, Chips = chips, Seed = seed, Shortcuts = !a.Contains("--no-shortcuts"), Challenges = !a.Contains("--no-challenges"),
                Abilities = Opt("--abilities") is { } names ? Metroidvania.ParseAbilities(names) : Metroidvania.DefaultAbilities,
            });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { Console.Error.WriteLine(ex.Message); return 1; }
        string terrain = a.Contains("--empty") ? "none" : (Opt("--terrain") ?? "full").ToLowerInvariant();
        int difficulty = Array.FindIndex(RoomTerrain.Difficulties, d => d.Equals(Opt("--difficulty") ?? "normal", StringComparison.OrdinalIgnoreCase));
        if (terrain is not ("none" or "walls" or "full") || difficulty < 0) { Console.Error.WriteLine("--terrain is none, walls or full; --difficulty is easy, normal, hard or progressive"); return 2; }
        char tile = (Opt("--tile") ?? "1")[0];
        var added = WorldLayout.AddToMap(map, world, WorldLayout.OriginBeside(map), Opt("--prefix") ?? "world", terrain == "walls", tile);
        if (terrain == "full")
        {
            Func<BinElement, char> tileFor = Opt("--tile") != null ? _ => tile : RoomTerrain.RegionTiles(Autotiler.For(null, true, null), '1');
#if TOPO_AI
            if (a.Contains("--ml"))
            {
                int mlStyle = Array.FindIndex(new[] { "indoor", "outdoor", "open" }, d => (Opt("--ml-style") ?? "").Replace("summit", "open").StartsWith(d, StringComparison.OrdinalIgnoreCase));
                var (n, ok) = MlTerrain.Fill(map, added, seed, tileFor, '0', mlStyle);
                Console.WriteLine($"trained model: {n} rooms, {ok} with every exit reachable");
            }
            else
#endif
            RoomTerrain.Fill(map, added, difficulty, seed, tileFor, '0');
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (world.Plan != null && terrain != "none") Metroidvania.PlaceCollectibles(map, world, added);
        map.Save(path);
        if (world.Plan is { } plan)
        {
            Metroidvania.SaveTags(path, world, added, Opt("--prefix") ?? "world", replace: !exists || a.Contains("--replace"));
            foreach (var line in Metroidvania.Describe(plan)) Console.WriteLine(line);
            Console.WriteLine("progression check: " + (terrain == "none" ? "skipped (empty rooms have no walls yet)" : Metroidvania.Check(world, added, movement: a.Contains("--check-on-foot"))));
        }
        Console.WriteLine($"{path}: added {added.Count} rooms, {WorldLayout.Passages(added).Count} passages, " +
                          $"{world.Rooms.Select(x => x.Region).Distinct().Count()} regions, seed {seed}");
        return 0;
    }

#if TOPO_AI
    /// <summary>
    /// <c>Topo --regen-map &lt;out dir&gt; &lt;report.md&gt; &lt;map.bin&gt;… [--seed N] [--attempts N]</c> (AI edition):
    /// regenerates the terrain of every room of each map with the trained model (vanilla chapters in their chapter's
    /// style), writes each map under the same file name into &lt;out dir&gt; (inputs are never overwritten), and writes
    /// a Markdown report: totals per map, then every room that failed or kept its authored terrain.
    /// </summary>
    /// <summary>Per-room 0-100 figures for the regeneration dashboard, from <see cref="Agent.RoomScore"/> (intermediate tier):
    /// richness = the room score; quality = its terrain-shape sub-scores (open space, pieces the route plays off, pacing,
    /// landing heights); difficulty = tech the route needs, hazard pressure on it and move density.</summary>
    private static Dictionary<string, object> RegenScores(MapBin map)
    {
        var d = new Dictionary<string, object>();
        List<(Room Room, Agent.RoomScore Score)> all;
        try { all = Agent.RoomScore.ScoreMap(map, Agent.Tier.Intermediate); } catch { return d; }
        foreach (var (room, sc) in all)
        {
            double Sub(string k) => sc.Sub.GetValueOrDefault(k);
            double quality = 100 * (Sub("open") + Sub("pieces") + Sub("pacing") + Sub("heights")) / 4;
            double difficulty = 100 * (0.5 * (int)sc.UsedTech / 2.0 + 0.3 * sc.Danger + 0.2 * Math.Min(1, sc.Density / 3));
            d[room.Name] = new { richness = Math.Round(sc.Score, 1), quality = Math.Round(quality, 1), difficulty = Math.Round(difficulty, 1),
                                 verdict = sc.Verified ? Agent.RoomScore.Verdict(sc.Score) : "unverified", tech = sc.UsedTech.ToString() };
        }
        return d;
    }

    private static int RegenMapCli(string[] a)
    {
        string? Opt(string name) { int i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
        var valued = new[] { "--seed", "--attempts", "--progress" };
        var pos = a.Where((x, i) => !x.StartsWith("--") && (i == 0 || !valued.Contains(a[i - 1]))).ToList();
        if (pos.Count < 3) { Console.Error.WriteLine("usage: Topo --regen-map <out dir> <report.md> <map.bin>... [--seed N] [--attempts N] [--progress events.jsonl]"); return 2; }
        string outDir = Path.GetFullPath(pos[0]);
        int seed = int.TryParse(Opt("--seed"), out int sd) ? sd : 1;
        int attempts = int.TryParse(Opt("--attempts"), out int at) ? at : 20;
        Directory.CreateDirectory(outDir);
        string? progressPath = Opt("--progress") is { } pp ? Path.GetFullPath(pp) : null;
        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
        void Emit(object ev) { if (progressPath != null) File.AppendAllText(progressPath, System.Text.Json.JsonSerializer.Serialize(ev, opts) + Environment.NewLine); }
        var runClock = System.Diagnostics.Stopwatch.StartNew();
        if (progressPath != null)
        {
            File.WriteAllText(progressPath, "");
            var plan = pos.Skip(2).Select(p => new { map = Path.GetFileNameWithoutExtension(p), rooms = MapModel.Levels(MapBin.Load(Path.GetFullPath(p))).Children.Count,
                                                     style = MlTerrain.VanillaStyle(p) is { } vs ? MlTerrain.StyleName((int)vs) : "from tilesets" }).ToList();
            Emit(new { type = "start", time = DateTime.Now, seed, attempts, maps = plan });
        }
        var report = new System.Text.StringBuilder();
        var problems = new System.Text.StringBuilder();
        report.AppendLine($"# Vanilla map regeneration report").AppendLine()
              .AppendLine($"Trained model, seed {seed}, up to {attempts} attempts per room. A room **failed** when no layout reached as many exits as the authored room (its authored terrain is kept). A room is **kept** when there was nothing the generator may change.").AppendLine()
              .AppendLine("| Map | Style | Rooms | Regenerated | Kept | Failed | Time |").AppendLine("|---|---|---:|---:|---:|---:|---:|");
        int tr = 0, tg = 0, tk = 0, tf = 0;
        foreach (var path in pos.Skip(2))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var map = MapBin.Load(Path.GetFullPath(path));
            var style = MlTerrain.VanillaStyle(path);
            string mapName = Path.GetFileNameWithoutExtension(path);
            Emit(new { type = "map", map = mapName });
            var before = progressPath != null ? RegenScores(map) : null;
            var roomClock = System.Diagnostics.Stopwatch.StartNew();
            var res = MlTerrain.RegenerateMap(map, style, seed, attempts, r =>
            {
                Emit(new { type = "room", map = mapName, room = r.Room, cols = r.Cols, rows = r.Rows, status = r.Status, detail = r.Detail, ms = roomClock.ElapsedMilliseconds, at = Math.Round(runClock.Elapsed.TotalSeconds, 2) });
                roomClock.Restart();
            });
            if (before != null)
            {
                var after = RegenScores(map);
                Emit(new { type = "scores", map = mapName, rooms = before.Keys.Select(k => new { room = k, before = before[k], after = after.GetValueOrDefault(k) }).ToList() });
            }
            string outPath = Path.Combine(outDir, Path.GetFileName(path));
            map.Save(outPath);
            MapBin.Load(outPath);   // the written file must load again
            int g = res.Count(r => r.Status == "regenerated"), k = res.Count(r => r.Status == "kept"), f = res.Count(r => r.Status == "failed");
            tr += res.Count; tg += g; tk += k; tf += f;
            string file = Path.GetFileNameWithoutExtension(path);
            report.AppendLine($"| {file} | {(style is { } st ? MlTerrain.StyleName((int)st) : "from tilesets")} | {res.Count} | {g} | {k} | {f} | {sw.Elapsed.TotalSeconds:0.0} s |");
            foreach (var r in res.Where(r => r.Status != "regenerated"))
                problems.AppendLine($"| {file} | {r.Room} | {r.Cols}x{r.Rows} | {r.Status} | {r.Detail} |");
            Console.WriteLine($"{file}: {res.Count} rooms, {g} regenerated, {k} kept, {f} failed ({sw.Elapsed.TotalSeconds:0.0} s)");
        }
        report.AppendLine($"| **All** | | **{tr}** | **{tg}** | **{tk}** | **{tf}** | |").AppendLine();
        if (problems.Length > 0)
            report.AppendLine("## Rooms not regenerated").AppendLine().AppendLine("| Map | Room | Size (tiles) | Status | Why |").AppendLine("|---|---|---|---|---|").Append(problems);
        File.WriteAllText(Path.GetFullPath(pos[1]), report.ToString());
        Emit(new { type = "done", time = DateTime.Now, at = Math.Round(runClock.Elapsed.TotalSeconds, 2), rooms = tr, regenerated = tg, kept = tk, failed = tf, report = Path.GetFullPath(pos[1]) });
        Console.WriteLine($"all: {tr} rooms, {tg} regenerated, {tk} kept, {tf} failed; report {Path.GetFullPath(pos[1])}");
        return 0;
    }
#endif

    /// <summary><c>Topo --studio-export &lt;map.bin&gt; &lt;out.json&gt;</c> and <c>Topo --studio-import &lt;in.json&gt; &lt;map.bin&gt;</c> (Metroidvania Studio format 2).</summary>
    private static int StudioCli(string[] a, bool export)
    {
        if (a.Length < 2) { Console.Error.WriteLine(export ? "usage: Topo --studio-export <map.bin> <out.json>" : "usage: Topo --studio-import <in.json> <map.bin>"); return 2; }
        if (export)
        {
            var map = MapBin.Load(a[0]);
            File.WriteAllText(a[1], MsMapFormat.Export(map, Path.GetFileNameWithoutExtension(a[0]), a[1], Path.GetFileName(a[0])));
            Console.WriteLine($"{a[1]}: {MapModel.Levels(map).Children.Count} rooms" + (MsMapFormat.HasStudioCatalog(a[1]) ? ", Studio catalogue used" : ", plain Celeste ids (no .studio/celeste-defs.json found above the output)"));
            return 0;
        }
        string path = Path.GetFullPath(a[1]);
        bool exists = File.Exists(path);
        var target = exists ? MapBin.Load(path) : ProjectManager.NewMap(Path.GetFileNameWithoutExtension(path));
        if (!exists) MapModel.Levels(target).Children.Clear();
        var res = MsMapFormat.Import(target, File.ReadAllText(a[0]), a[0]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        target.Save(path);
        Console.WriteLine($"{path}: imported {res.Levels.Count} rooms, {res.Objects} objects" +
                          (res.Materials.Count > 0 ? "; materials " + string.Join(", ", res.Materials.Select(kv => $"{kv.Key}→{kv.Value}")) : "") + res.Summary);
        return 0;
    }

#if TOPO_AI
    /// <summary><c>Topo --gen-sample &lt;out.bin&gt; &lt;levels&gt; [roomsPerLevel] [loennRoot]</c>: runs the PCG pipeline (2 candidates, repair,
    /// tiers 1-4 in turn, every layout in turn) over many seeds and saves all rooms into one map, for scorer calibration.</summary>
    private static int GenSample(string[] a)
    {
        if (a.Length < 2) { Console.Error.WriteLine("usage: Topo --gen-sample <out.bin> <levels> [roomsPerLevel] [plain|rank|enrich] [candidates] [seedPrefix]"); return 2; }
        int levels = int.Parse(a[1]), per = a.Length > 2 ? int.Parse(a[2]) : 4;
        string mode = a.Length > 3 ? a[3] : "plain";
        int candidates = a.Length > 4 ? int.Parse(a[4]) : 2;
        string prefix = a.Length > 5 ? a[5] : "cal";
        var gen = new PcgGenerator();
        var layouts = PcgLayouts.All.Select(l => l.Id).ToList();
        var map = new MapBin { Root = new BinElement("Map") };
        int made = 0;
        for (int i = 0; i < levels; i++)
        {
            try
            {
                var cand = PcgPipeline.Run(gen, new PcgPipelineOptions
                {
                    Base = new PcgOptions { Seed = $"{prefix}{i}", NbRooms = per, Layout = layouts[i % layouts.Count], TriesLimit = 4 },
                    Candidates = candidates, Repair = true, TargetTier = 1 + i % 4,
                    Enrich = mode == "enrich", RankByRoomScore = mode is "rank" or "enrich"
                }, _ => { });
                var added = MapModel.ImportPcg(map, cand.Result, $"g{i:00}_");
                made += added.Count;
                Console.WriteLine($"level {i}: layout {layouts[i % layouts.Count]}, tier {1 + i % 4}, {added.Count} rooms, score {cand.Score:0.0}");
            }
            catch (Exception ex) { Console.WriteLine($"level {i}: FAILED {ex.Message}"); }
        }
        map.Save(a[0]);
        Console.WriteLine($"saved {made} rooms to {a[0]}");
        return 0;
    }

    /// <summary><c>Topo --score &lt;map.bin|dir&gt; [tier] [filter]</c>: tab-separated room scores for calibrating the scorer.</summary>
    private static int ScoreCli(string[] a)
    {
        if (a.Length == 0) { Console.Error.WriteLine("usage: Topo --score <map.bin|dir> [tier] [room filter]"); return 2; }
        var tier = Agent.RoomScore.ParseTier(a.Length > 1 ? a[1] : null);
        string filter = a.Length > 2 ? a[2] : "";
        var files = Directory.Exists(a[0]) ? Directory.EnumerateFiles(a[0], "*.bin", SearchOption.AllDirectories).ToList() : new List<string> { a[0] };
        if (!(a.Length > 3 && a[3] == "grid")) Console.WriteLine("map	room	verified	score	open	pieces	mechanics	moves	pacing	variety	heights	moves	kinds	dead	openshare	solids	void	reasons");
        foreach (var file in files)
        {
            MapBin map;
            try { map = MapBin.Load(file); } catch (Exception ex) { Console.Error.WriteLine($"{file}: {ex.Message}"); continue; }
            List<(Room Room, Agent.RoomScore Score)> scored;
            try { scored = Agent.RoomScore.ScoreMap(map, tier, filter); } catch (Exception ex) { Console.Error.WriteLine($"{file}: {ex.Message}"); continue; }
            foreach (var (r, s) in scored)
            {
                try
                {
                    if (a.Length > 3 && a[3] == "grid")
                    {
                        var j = s.ToJson(true); j["map"] = Path.GetFileNameWithoutExtension(file); j["room"] = r.Name; j["grid"] = s.GridJson();
                        Console.WriteLine(j.ToJsonString());
                        continue;
                    }
                    if (a.Length > 3 && a[3] == "json") { Console.WriteLine(r.Name + " " + s.ToJson(true).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })); continue; }
                    string F(string k) => s.Sub[k].ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                    Console.WriteLine(string.Join('	', Path.GetFileNameWithoutExtension(file), r.Name, s.Verified ? (s.UsedTech == Agent.Tech.Advanced ? "adv" : "yes") : "no", s.Score.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        F("open"), F("pieces"), F("mechanics"), F("moves"), F("pacing"), F("variety"), F("heights"),
                        s.Meaningful, s.Kinds, s.DeadAir, s.Open.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), s.SolidPieces,
                        s.Void.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), string.Join(" | ", s.Reasons.Select(x => x.Split(':')[0]))));
                }
                catch (Exception ex) { Console.Error.WriteLine($"{file} {r.Name}: {ex.Message}"); }
            }
        }
        return 0;
    }

    /// <summary><c>Topo --new-project &lt;modsDir&gt; &lt;mod&gt; &lt;user&gt; &lt;campaign&gt; &lt;map&gt; [--keep-room]</c>: creates a standard
    /// standalone project (as File ▸ New project does) and, unless --keep-room, removes the template room so a script can build from scratch.</summary>
    private static int NewProjectCli(string[] a)
    {
        var pos = a.Where(x => !x.StartsWith("--")).ToList();
        if (pos.Count < 5) { Console.Error.WriteLine("usage: Topo --new-project <modsDir> <mod> <user> <campaign> <map> [--keep-room]"); return 2; }
        string path = ProjectManager.Create(pos[0], pos[1], pos[2], pos[3], pos[4], standard: true);
        if (!a.Contains("--keep-room"))
        {
            var map = MapBin.Load(path);
            MapModel.Levels(map).Children.Clear();
            map.Save(path);
        }
        Console.WriteLine(path);
        return 0;
    }

    /// <summary>
    /// <c>Topo --script &lt;map.bin&gt; &lt;steps.json&gt; [--new] [--no-save] [--out dir]</c>: runs map tools (the same ones the MCP
    /// server offers) headlessly, in order. steps.json is <c>[{tool, args}, …]</c> or <c>{steps: [...]}</c>. Text results go to
    /// stdout, images to the out folder (default: &lt;map&gt;.script/). Stops at the first failing step and then does not save;
    /// otherwise saves the map when an edit was made (keeping a .bak). --new creates the map when the file does not exist.
    /// </summary>
    private static int ScriptCli(string[] a)
    {
        var pos = a.Where(x => !x.StartsWith("--")).ToList();
        if (pos.Count < 2) { Console.Error.WriteLine("usage: Topo --script <map.bin> <steps.json> [--new] [--no-save] [--out dir]"); return 2; }
        string mapPath = Path.GetFullPath(pos[0]);
        int outIdx = Array.IndexOf(a, "--out");
        string outDir = outIdx >= 0 && outIdx + 1 < a.Length ? a[outIdx + 1] : Path.ChangeExtension(mapPath, null) + ".script";
        if (outIdx >= 0) pos.Remove(outDir);
        bool save = !a.Contains("--no-save");

        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(pos[1]));
        var steps = (root as System.Text.Json.Nodes.JsonArray ?? root?["steps"] as System.Text.Json.Nodes.JsonArray)
                    ?? throw new InvalidDataException("steps.json must be an array of {tool, args} or {steps: [...]}.");

        var host = new Agent.HeadlessHost();
        if (File.Exists(mapPath)) host.Open(mapPath);
        else if (a.Contains("--new"))
        {
            var map = ProjectManager.NewMap(Path.GetFileNameWithoutExtension(mapPath));
            MapModel.Levels(map).Children.Clear(); // start without the template room
            Directory.CreateDirectory(Path.GetDirectoryName(mapPath)!);
            host.Load(map, mapPath);
            Console.WriteLine($"new map {mapPath}");
        }
        else { Console.Error.WriteLine($"{mapPath} does not exist (pass --new to create it)."); return 2; }

        PluginCatalog.StartLoading();
        var tools = new Agent.MapTools(host);
        int n = 0;
        foreach (var step in steps)
        {
            n++;
            string tool = step?["tool"]?.GetValue<string>() ?? throw new InvalidDataException($"step {n} has no tool.");
            var args = step["args"]?.DeepClone() as System.Text.Json.Nodes.JsonObject ?? new();
            Console.WriteLine($"=== {n}. {tool}");
            var res = tools.Call(tool, args);
            int img = 0;
            foreach (var c in res.Content)
            {
                string type = c?["type"]?.GetValue<string>() ?? "";
                if (type == "text") Console.WriteLine(c!["text"]!.GetValue<string>());
                else if (type == "image")
                {
                    Directory.CreateDirectory(outDir);
                    string ext = c!["mimeType"]?.GetValue<string>() == "image/jpeg" ? ".jpg" : ".png";
                    string file = Path.Combine(outDir, $"{n:00}_{tool}{(img++ > 0 ? "_" + img : "")}{ext}");
                    File.WriteAllBytes(file, Convert.FromBase64String(c["data"]!.GetValue<string>()));
                    Console.WriteLine($"[image] {file}");
                }
            }
            if (res.IsError)
            {
                Console.WriteLine($"!!! step {n} ({tool}) failed; the map was not saved.");
                return 1;
            }
        }
        if (save && host.Dirty)
        {
            host.Save(mapPath);
            Console.WriteLine($"saved {mapPath}");
        }
        return 0;
    }

    /// <summary>Headless MCP server on stdio (or HTTP with <c>--port</c>), for AI clients that launch the viewer themselves.</summary>
    private static int RunMcp(string? map, bool readOnly, int port)
    {
        var host = new Agent.HeadlessHost { ReadOnly = readOnly };
        if (map != null)
        {
            try { host.Open(map); }
            catch (Exception ex) { host.Log($"Could not open {map}: {ex.Message}"); }
        }
        PluginCatalog.StartLoading();
        var server = new Agent.McpServer(new Agent.MapTools(host));
        if (port > 0)
        {
            server.StartHttp(port);
            host.Log($"MCP server listening on {server.Url}");
            Thread.Sleep(Timeout.Infinite);
        }
        server.RunStdio();
        return 0;
    }
#endif
}
