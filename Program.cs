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
        string? root = PcgGenerator.FindLoennRoot(GameLink.FindModDir());
        if (root == null) { Console.Error.WriteLine("PCGHelper not found"); return 1; }
        var gen = new PcgGenerator(root);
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
