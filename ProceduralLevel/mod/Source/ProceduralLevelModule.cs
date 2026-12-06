using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.Xna.Framework;

namespace Celeste.Mod.ProceduralLevel;

/// <summary>
/// Regenerates the terrain of marked rooms every time a chapter is loaded.
///
/// A room is procedural when its name starts with <see cref="ProceduralLevelSettings.RoomPrefix"/>
/// (default "procgen"). Its doorways come from the authored room: draw the outer wall with gaps
/// where the exits are. A room left completely empty takes its doorways from the open tiles of
/// the rooms it touches. Spawn points from the authored room are kept clear and floored.
///
/// The hook runs before <see cref="LevelLoader"/>'s loading thread, which autotiles every room's
/// <see cref="LevelData.Solids"/> with ForegroundTiles.xml and builds the solid grid, so the
/// generated rooms get vanilla edge/corner sprites and collision for free.
/// </summary>
public class ProceduralLevelModule : EverestModule
{
    public const string ModelFile = "celeste_room_gen.onnx";
    private const string LogTag = "ProceduralLevel";

    public static ProceduralLevelModule Instance { get; private set; } = null!;

    public override Type SettingsType => typeof(ProceduralLevelSettings);
    public static ProceduralLevelSettings Settings => (ProceduralLevelSettings)Instance._Settings;

    private RoomGenerator? generator;
    private bool generatorFailed;
    private readonly Dictionary<string, AuthoredRoom> authored = new();
    private int nextEntityId = 0x4C000000;

    private sealed record AuthoredRoom(string Solids, List<EntityData> Entities);

    public ProceduralLevelModule() => Instance = this;

    public override void Load()
    {
        NativeLibraries.Register(Metadata);
        On.Celeste.LevelLoader.ctor += OnLevelLoaderCtor;
    }

    public override void Unload()
    {
        On.Celeste.LevelLoader.ctor -= OnLevelLoaderCtor;
        generator?.Dispose();
        generator = null;
    }

    private void OnLevelLoaderCtor(On.Celeste.LevelLoader.orig_ctor orig, LevelLoader self, Session session, Vector2? startPosition)
    {
        if (Settings.Enabled && session?.MapData != null)
        {
            try { GenerateRooms(session.MapData); }
            catch (Exception ex) { Logger.Log(LogLevel.Error, LogTag, "Room generation failed: " + ex); }
        }
        orig(self, session, startPosition);
    }

    // ----------------------------------------------------------------------------------

    private RoomGenerator? Generator()
    {
        if (generator != null || generatorFailed) return generator;
        try
        {
            byte[] model = ModFiles.ReadAllBytes(Metadata, ModelFile)
                ?? throw new FileNotFoundException($"{ModelFile} is missing from the mod");
            generator = new RoomGenerator(model);
            Logger.Log(LogLevel.Info, LogTag, $"Loaded {ModelFile} ({model.Length / 1024} KiB)");
        }
        catch (Exception ex)
        {
            generatorFailed = true;   // don't retry (and re-log) on every chapter load
            Logger.Log(LogLevel.Error, LogTag, "Could not start ONNX Runtime: " + ex);
        }
        return generator;
    }

    private void GenerateRooms(MapData map)
    {
        string prefix = Settings.RoomPrefix ?? "";
        if (prefix.Length == 0) return;
        TerrainStyle? mapStyle = null;
        bool mapSpinners = false;
        bool mapStyleDone = false;

        foreach (LevelData level in map.Levels)
        {
            if (!level.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!mapStyleDone)
            {
                var mapTiles = MapTiles(map, prefix);
                mapStyle = RoomGenerator.DetectStyle(mapTiles);
                mapSpinners = RoomGenerator.SpinnersSuit(mapTiles) ?? false;
                mapStyleDone = true;
            }
            RoomGenerator? gen = Generator();
            if (gen == null) return;

            // Always generate from the authored room, never from a previous generation.
            string key = $"{map.Area.SID}|{map.Area.Mode}|{level.Name}";
            if (!authored.TryGetValue(key, out AuthoredRoom? room))
                authored[key] = room = new AuthoredRoom(level.Solids ?? "", new List<EntityData>(level.Entities));
            level.Solids = room.Solids;
            level.Entities = new List<EntityData>(room.Entities);

            int w = (level.Bounds.Width + 7) / 8, h = (level.Bounds.Height + 7) / 8;
            char[,] tiles = ParseSolids(room.Solids, w, h);
            bool[,] doors;
            if (HasAnySolid(tiles)) doors = RoomGenerator.DoorMaskFromTiles(tiles);
            else
            {
                // An empty room: doorways from its neighbours, and an outer wall everywhere else.
                doors = DoorsFromNeighbours(map, level, w, h);
                char wall = FirstChar(Settings.PrimaryTile, '1');
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        if ((y == 0 || x == 0 || y == h - 1 || x == w - 1) && !doors[y, x]) tiles[y, x] = wall;
            }

            var spawns = new List<(int X, int Y)>();
            foreach (Vector2 s in level.Spawns)
                spawns.Add(((int)Math.Floor((s.X - level.Bounds.X) / 8f), (int)Math.Floor((s.Y - level.Bounds.Y) / 8f)));

            var options = new GenerationOptions
            {
                PrimaryTile = FirstChar(Settings.PrimaryTile, '1'),
                SecondaryTile = FirstChar(Settings.SecondaryTile, '3'),
                Variation = Settings.Variation / 10f,
                Hazards = Settings.Hazards,
                Spinners = Settings.Spinners switch { SpinnerChoice.Always => true, SpinnerChoice.Never => false, _ => null },
                FallbackSpinners = mapSpinners,
                MaxAttempts = 10,
                TimeBudgetMs = 300,
                SectionTiles = Math.Max(1, Settings.SectionScreens) * GenerationOptions.ScreenTiles,
                MaxSections = Math.Max(1, Settings.MaxSections),
                Style = Settings.Style switch
                {
                    StyleChoice.Indoor => TerrainStyle.Indoor,
                    StyleChoice.Outdoor => TerrainStyle.Outdoor,
                    StyleChoice.Summit => TerrainStyle.Summit,
                    _ => VanillaChapterStyle(map.Area.SID),
                },
                FallbackStyle = mapStyle,
                Seed = Settings.Seed == 0 ? null : Settings.Seed ^ level.Name.GetHashCode(),
            };
            GenerationResult result = gen.Generate(tiles, doors, spawns, options, EntityKeepMask(room.Entities, w, h));
            if (!result.Reachable)
            {
                string why = result.OutOfTime ? $"within the 300 ms budget ({result.Attempts} attempts)" : $"in {result.Attempts} attempts";
                Logger.Log(LogLevel.Warn, LogTag, $"{level.Name}: no layout as reachable as the authored room {why}, keeping the authored room");
                continue;
            }
            if (!result.Changed)
            {
                Logger.Log(LogLevel.Info, LogTag, $"{level.Name}: no section could be regenerated, keeping the authored room");
                continue;
            }

            level.Solids = SerializeSolids(result.Tiles);
            foreach (Spike spike in result.Spikes) level.Entities.Add(SpikeEntity(level, spike));
            foreach (Spinner spinner in result.Spinners) level.Entities.Add(SpinnerEntity(level, spinner));
            int regenerated = result.Sections.FindAll(s => s.Regenerated).Count;
            Logger.Log(LogLevel.Verbose, LogTag, $"{level.Name}: {w}x{h} tiles, style {result.Style?.ToString() ?? "none"}, {regenerated}/{result.Sections.Count} sections regenerated, "
                + $"{result.Spikes.Count} spikes, {result.Spinners.Count} spinners, attempt {result.Attempts}, exits {result.ExitsReached}/{result.Exits}");
        }
    }

    private static char FirstChar(string? s, char fallback) => string.IsNullOrEmpty(s) ? fallback : s[0];

    /// <summary>
    /// Vanilla chapters have a fixed style, whatever tilesets single rooms borrow (Summit reuses every
    /// earlier chapter's tiles). Matches CHAPTER_STYLE in dataset.py. Null for other maps.
    /// </summary>
    public static TerrainStyle? VanillaChapterStyle(string? sid)
    {
        if (sid == null || !sid.StartsWith("Celeste/", StringComparison.Ordinal)) return null;
        string stem = sid.Substring("Celeste/".Length);
        if (stem == "LostLevels") return TerrainStyle.Summit;
        string chapter = stem.Split('-')[0].TrimEnd('H', 'X');
        return chapter switch
        {
            "2" or "3" or "5" or "9" => TerrainStyle.Indoor,
            "1" or "4" or "6" => TerrainStyle.Outdoor,
            "7" => TerrainStyle.Summit,
            _ => null,
        };
    }

    /// <summary>Tile counts of the whole chapter (authored terrain for generated rooms), for the map-wide style and spinner choice.</summary>
    private Dictionary<char, int> MapTiles(MapData map, string prefix)
    {
        var counts = new Dictionary<char, int>();
        foreach (LevelData l in map.Levels)
        {
            string solids = l.Solids ?? "";
            if (l.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && authored.TryGetValue($"{map.Area.SID}|{map.Area.Mode}|{l.Name}", out AuthoredRoom? a))
                solids = a.Solids;
            foreach (char c in solids)
                if (c != '0' && c != ' ' && c != '\n' && c != '\r') counts[c] = counts.GetValueOrDefault(c) + 1;
        }
        return counts;
    }

    /// <summary>
    /// Tiles that keep their authored terrain: each entity's box (at least one tile) plus one tile around it,
    /// so springs, blocks, keys and spikes keep the ground they sit on and the space they move in.
    /// Node paths (moving platforms) are covered too.
    /// </summary>
    public static bool[,] EntityKeepMask(List<EntityData> entities, int w, int h)
    {
        var keep = new bool[h, w];
        void Box(float px, float py, float pw, float ph)
        {
            int x0 = (int)Math.Floor(px / 8f) - 1, y0 = (int)Math.Floor(py / 8f) - 1;
            int x1 = (int)Math.Ceiling((px + Math.Max(pw, 8)) / 8f) + 1, y1 = (int)Math.Ceiling((py + Math.Max(ph, 8)) / 8f) + 1;
            for (int y = Math.Max(0, y0); y < Math.Min(h, y1); y++)
                for (int x = Math.Max(0, x0); x < Math.Min(w, x1); x++)
                    keep[y, x] = true;
        }
        foreach (EntityData e in entities)
        {
            if (e.Name == "player") continue;   // spawns are handled separately
            Box(e.Position.X, e.Position.Y, e.Width, e.Height);
            if (e.Nodes != null)
                foreach (Vector2 n in e.Nodes) Box(n.X, n.Y, e.Width, e.Height);
        }
        return keep;
    }

    // ----------------------------------------------------------------------------------
    // LevelData.Solids <-> char[,]
    // ----------------------------------------------------------------------------------

    public static char[,] ParseSolids(string solids, int w, int h)
    {
        var t = new char[h, w];
        string[] lines = solids.Replace("\r", "").Split('\n');
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                t[y, x] = y < lines.Length && x < lines[y].Length ? lines[y][x] : '0';
        return t;
    }

    public static string SerializeSolids(char[,] tiles)
    {
        int h = tiles.GetLength(0), w = tiles.GetLength(1);
        var sb = new StringBuilder(h * (w + 1));
        for (int y = 0; y < h; y++)
        {
            if (y > 0) sb.Append('\n');
            for (int x = 0; x < w; x++) sb.Append(tiles[y, x]);
        }
        return sb.ToString();
    }

    private static bool HasAnySolid(char[,] t)
    {
        foreach (char c in t) if (c != '0' && c != ' ') return true;
        return false;
    }

    /// <summary>
    /// Doorways of an empty authored room: tiles of its edges where a touching room is open. Next to a room
    /// that is empty too (not generated yet, or kept empty), its whole edge is open; that becomes a normal
    /// opening near the floor (sides) or in the middle (top and bottom), which the neighbour then lines up with.
    /// </summary>
    private static bool[,] DoorsFromNeighbours(MapData map, LevelData level, int w, int h)
    {
        var doors = new bool[h, w];
        var loose = new bool[h, w];
        Rectangle r = level.Bounds;
        foreach (LevelData other in map.Levels)
        {
            if (other == level) continue;
            Rectangle n = other.Bounds;
            int nw = (n.Width + 7) / 8, nh = (n.Height + 7) / 8;
            char[,]? nt = null;
            char[,] Tiles() => nt ??= ParseSolids(other.Solids ?? "", nw, nh);
            bool? empty = null;
            bool Empty() => empty ??= !HasAnySolid(Tiles());

            if (n.Right == r.Left || n.Left == r.Right)
            {
                bool leftSide = n.Right == r.Left;
                for (int py = Math.Max(r.Top, n.Top); py < Math.Min(r.Bottom, n.Bottom); py += 8)
                {
                    int row = (py - r.Top) / 8, nrow = (py - n.Top) / 8;
                    if (row <= 0 || row >= h - 1 || nrow >= nh) continue;
                    if (Tiles()[nrow, leftSide ? nw - 1 : 0] == '0')
                    {
                        doors[row, leftSide ? 0 : w - 1] = true;
                        if (Empty()) loose[row, leftSide ? 0 : w - 1] = true;
                    }
                }
            }
            if (n.Bottom == r.Top || n.Top == r.Bottom)
            {
                bool topSide = n.Bottom == r.Top;
                for (int px = Math.Max(r.Left, n.Left); px < Math.Min(r.Right, n.Right); px += 8)
                {
                    int col = (px - r.Left) / 8, ncol = (px - n.Left) / 8;
                    if (col <= 0 || col >= w - 1 || ncol >= nw) continue;   // corners are never doorways
                    if (Tiles()[topSide ? nh - 1 : 0, ncol] == '0')
                    {
                        doors[topSide ? 0 : h - 1, col] = true;
                        if (Empty()) loose[topSide ? 0 : h - 1, col] = true;
                    }
                }
            }
        }
        RoomGenerator.NarrowDoorRuns(doors, loose);
        return doors;
    }

    /// <summary>A vanilla spike entity for one hazard tile. Positions are room-relative pixels.</summary>
    private EntityData SpikeEntity(LevelData level, Spike s)
    {
        (string name, Vector2 pos, int width, int height) = s.Direction switch
        {
            SpikeDirection.Up => ("spikesUp", new Vector2(s.X * 8, (s.Y + 1) * 8), 8, 8),     // base on the floor's top
            SpikeDirection.Down => ("spikesDown", new Vector2(s.X * 8, s.Y * 8), 8, 8),       // base on the ceiling's bottom
            SpikeDirection.Right => ("spikesRight", new Vector2(s.X * 8, s.Y * 8), 8, 8),     // base on the left wall's face
            _ => ("spikesLeft", new Vector2((s.X + 1) * 8, s.Y * 8), 8, 8),                   // base on the right wall's face
        };
        return new EntityData
        {
            ID = nextEntityId++,
            Name = name,
            Level = level,
            Position = pos,
            Width = width,
            Height = height,
            Nodes = Array.Empty<Vector2>(),
            Values = new Dictionary<string, object> { ["type"] = "default" },
        };
    }

    /// <summary>
    /// A vanilla "spinner" centred on its tile. The game picks its look from the chapter (dust in the
    /// Resort and Summit's d- rooms, red in the Temple, purple in Reflection, rainbow in Farewell, else blue).
    /// </summary>
    private EntityData SpinnerEntity(LevelData level, Spinner s) => new()
    {
        ID = nextEntityId++,
        Name = "spinner",
        Level = level,
        Position = new Vector2(s.X * 8 + 4, s.Y * 8 + 4),
        Width = 0,
        Height = 0,
        Nodes = Array.Empty<Vector2>(),
        // No color/dust attributes: the game's own per-chapter choice applies (Level.LoadLevel, case "spinner").
        Values = new Dictionary<string, object> { ["attachToSolid"] = false },
    };
}

/// <summary>Reads files shipped with the mod, whether it is installed as a folder or a .zip.</summary>
internal static class ModFiles
{
    public static byte[]? ReadAllBytes(EverestModuleMetadata meta, string relative)
    {
        foreach (string candidate in new[] { relative, "bin/" + relative })
        {
            if (!string.IsNullOrEmpty(meta.PathDirectory))
            {
                string p = Path.Combine(meta.PathDirectory, candidate);
                if (File.Exists(p)) return File.ReadAllBytes(p);
            }
            else if (!string.IsNullOrEmpty(meta.PathArchive))
            {
                using var zip = ZipFile.OpenRead(meta.PathArchive);
                ZipArchiveEntry? e = zip.GetEntry(candidate);
                if (e == null) continue;
                using var s = e.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }
        return null;
    }
}

/// <summary>
/// Points ONNX Runtime's P/Invokes at the native library shipped in the mod
/// (lib-native/&lt;rid&gt;/), since mod folders are not on the OS library search path.
/// A zipped mod has its library extracted to Mods/Cache/ProceduralLevel first.
/// </summary>
internal static class NativeLibraries
{
    private static EverestModuleMetadata? meta;
    private static IntPtr handle;

    public static void Register(EverestModuleMetadata metadata)
    {
        meta = metadata;
        try { NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, Resolve); }
        catch (InvalidOperationException) { /* already registered (mod reloaded) */ }
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != "onnxruntime" || meta == null) return IntPtr.Zero;
        if (handle != IntPtr.Zero) return handle;
        string? path = Locate(meta);
        if (path == null)
        {
            Logger.Log(LogLevel.Error, "ProceduralLevel", $"No ONNX Runtime library for {Rid()} in the mod");
            return IntPtr.Zero;
        }
        handle = NativeLibrary.Load(path);
        return handle;
    }

    private static string Rid()
    {
        string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        if (OperatingSystem.IsWindows()) return "win-" + arch;
        if (OperatingSystem.IsMacOS()) return "osx-" + arch;
        return "linux-" + arch;
    }

    private static string FileName()
        => OperatingSystem.IsWindows() ? "onnxruntime.dll"
         : OperatingSystem.IsMacOS() ? "libonnxruntime.dylib"
         : "libonnxruntime.so";

    private static string? Locate(EverestModuleMetadata m)
    {
        string rel = $"lib-native/{Rid()}/{FileName()}";
        foreach (string candidate in new[] { rel, "bin/" + rel })
        {
            if (!string.IsNullOrEmpty(m.PathDirectory))
            {
                string p = Path.Combine(m.PathDirectory, candidate);
                if (File.Exists(p)) return p;
            }
            else if (!string.IsNullOrEmpty(m.PathArchive))
            {
                string cache = Path.Combine(Everest.PathGame, "Mods", "Cache", "ProceduralLevel", Rid());
                string dest = Path.Combine(cache, FileName());
                byte[]? bytes = ModFiles.ReadAllBytes(m, candidate);
                if (bytes == null) continue;
                Directory.CreateDirectory(cache);
                if (!File.Exists(dest) || new FileInfo(dest).Length != bytes.Length) File.WriteAllBytes(dest, bytes);
                return dest;
            }
        }
        return null;
    }
}
