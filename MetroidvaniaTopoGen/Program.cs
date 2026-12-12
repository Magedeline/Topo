using System.Globalization;

namespace MetroidvaniaTopoGen;

public static class Program
{
    private const string Usage = """
        Generates a Metroidvania map for Celeste from the rooms of a donor map.

        Usage: MetroidvaniaTopoGen [options]   (from source: dotnet run -- [options])
          --templates <file>         donor map made in Topo (default Templates.bin)
          --output <file>            map to write (default Metroidvania.bin)
          --celeste <folder>         Celeste install with Everest (default: CELESTE_DIR, a parent folder, Steam or Epic)
          --package <name>           package name stored in the map (default: the output file's name)
          --rooms <n>                rooms to place, 10 or more (default 80)
          --max-vertical-span <n>    most cells in one straight climb or drop (default 4)
          --seed <n>                 same seed and donor map, same result (default: random)
          --flags <a,b,c>            session flags in the order they are needed, or "none"
                                     (default pcg_dash_upgrade,pcg_dream_access,pcg_key_core,pcg_key_summit)
        """;

    private sealed class UsageException(string message) : Exception(message);

    private sealed class Arguments
    {
        public string Templates = "Templates.bin";
        public string Output = "Metroidvania.bin";
        public string? Package;
        public string? Celeste;
        public int Rooms = 80;
        public int MaxVerticalSpan = 4;
        public int Seed = Random.Shared.Next(1, int.MaxValue);
        public string[] Flags = ["pcg_dash_upgrade", "pcg_dream_access", "pcg_key_core", "pcg_key_summit"];
    }

    public static int Main(string[] args)
    {
        if (args.Any(a => a is "--help" or "-h" or "-?"))
        {
            Console.WriteLine(Usage);
            return 0;
        }
        try
        {
            Arguments parsed = Parse(args);
            CelesteInstall.Use(parsed.Celeste);   // before Run, the first method that needs the game's classes
            Run(parsed);
            return 0;
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine(e.Message + Environment.NewLine + Environment.NewLine + Usage);
            return 2;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or BadImageFormatException)
        {
            Console.Error.WriteLine("Error: " + e.Message);
            return 1;
        }
    }

    private static Arguments Parse(string[] args)
    {
        var parsed = new Arguments();
        for (int i = 0; i < args.Length; i += 2)
        {
            string name = args[i];
            if (i + 1 >= args.Length) throw new UsageException($"{name} needs a value.");
            string value = args[i + 1];
            int Number(int min) =>
                int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) && n >= min
                    ? n
                    : throw new UsageException($"{name} must be a whole number{(min > int.MinValue ? $", {min} or more" : "")}.");
            switch (name)
            {
                case "--templates": parsed.Templates = value; break;
                case "--output": parsed.Output = value; break;
                case "--celeste": parsed.Celeste = value; break;
                case "--package": parsed.Package = value; break;
                case "--rooms": parsed.Rooms = Number(10); break;
                case "--max-vertical-span": parsed.MaxVerticalSpan = Number(1); break;
                case "--seed": parsed.Seed = Number(int.MinValue); break;
                case "--flags":
                    parsed.Flags = value.Equals("none", StringComparison.OrdinalIgnoreCase)
                        ? []
                        : value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    break;
                default: throw new UsageException($"Unknown option {name}.");
            }
        }
        if (parsed.Flags.Distinct().Count() != parsed.Flags.Length) throw new UsageException("--flags has the same flag twice.");
        if (!File.Exists(parsed.Templates)) throw new UsageException($"Donor map not found: {Path.GetFullPath(parsed.Templates)}");
        if (Path.GetFullPath(parsed.Templates).Equals(Path.GetFullPath(parsed.Output), StringComparison.OrdinalIgnoreCase))
            throw new UsageException("--output would overwrite the donor map.");
        return parsed;
    }

    private static void Run(Arguments args)
    {
        var scanner = new TemplateScanner(args.Templates);
        var options = new SolverOptions
        {
            TargetRoomCount = args.Rooms,
            MaxConsecutiveVerticalCells = args.MaxVerticalSpan,
            Seed = args.Seed,
            Flags = args.Flags
        };
        var solver = new LargeMetroidvaniaSolver(scanner.Templates, options);
        Console.WriteLine($"Donor rooms: {scanner.Templates.Count} usable, zones: {string.Join(", ", solver.Zones)}");
        PrintWarnings(scanner.Warnings.Concat(solver.Warnings));

        MapLayout layout = solver.Solve();
        string package = args.Package ?? Path.GetFileNameWithoutExtension(args.Output);
        ExportReport report = new TopoLargeMapExporter(scanner.Root).Export(layout, args.Output, package);
        PrintSummary(args, layout, report);
    }

    private static void PrintSummary(Arguments args, MapLayout layout, ExportReport report)
    {
        Console.WriteLine();
        Console.WriteLine($"Wrote {Path.GetFullPath(args.Output)}");
        Console.WriteLine($"  Seed:            {args.Seed} (layout attempt {layout.Attempt})");
        Console.WriteLine($"  Rooms:           {layout.Rooms.Count}");
        IEnumerable<string> sizes = new[] { "1x1", "2x1", "1x2", "2x2" }.Union(layout.Rooms.Select(r => r.Template.SizeLabel).Order());
        Console.WriteLine($"  Sizes:           {string.Join(", ", sizes.Select(s => $"{s}: {layout.Rooms.Count(r => r.Template.SizeLabel == s)}"))}");
        Console.WriteLine($"  Zones:           {string.Join(", ", layout.Rooms.GroupBy(r => r.ZoneTag).Select(g => $"{g.Key}: {g.Count()}"))}");
        Console.WriteLine($"  Shafts:          {layout.Rooms.Count(r => r.Template.IsShaft)}");
        Console.WriteLine($"  Longest climb:   {layout.Occupancy.Keys.Max(c => LargeMetroidvaniaSolver.VerticalRun(layout, c))} cells");
        Console.WriteLine($"  Shortcut loops:  {layout.ShortcutCount}");
        Console.WriteLine($"  Critical path:   {layout.CriticalPath.Count + 1} rooms, {report.RoomNames[layout.Start]} -> {report.RoomNames[layout.Goal]}");
        Console.WriteLine($"  Placed:          {report.Checkpoints.Count} checkpoints, {report.Strawberries.Count} strawberries, {report.Refills.Count} refills");

        PrintItems("Keys (trigger centre)", report.Keys.OrderBy(k => Array.IndexOf(args.Flags, k.What)));
        PrintItems("Gates (top-left corner)", report.Gates.OrderBy(g => Array.IndexOf(args.Flags, g.What)));
        PrintItems("Checkpoints", report.Checkpoints);
        PrintWarnings(report.Warnings);
        if (report.Gates.Count > 0)
            Console.WriteLine(Environment.NewLine + "The gates need the MaxHelpingHand mod: list it as a dependency in your mod's everest.yaml.");
    }

    private static void PrintItems(string title, IEnumerable<PlacedItem> items)
    {
        List<PlacedItem> list = items.ToList();
        if (list.Count == 0) return;
        Console.WriteLine(Environment.NewLine + title);
        foreach (PlacedItem item in list)
            Console.WriteLine($"  {item.What,-20} {item.Room,-28} world ({item.WorldX}, {item.WorldY})  in room ({item.LocalX}, {item.LocalY})");
    }

    private static void PrintWarnings(IEnumerable<string> warnings)
    {
        foreach (string warning in warnings) Console.WriteLine("  warning: " + warning);
    }
}
