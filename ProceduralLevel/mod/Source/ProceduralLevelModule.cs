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

        foreach (LevelData level in map.Levels)
        {
            if (!level.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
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
            bool[,] doors = HasAnySolid(tiles) ? RoomGenerator.DoorMaskFromTiles(tiles) : DoorsFromNeighbours(map, level, w, h);

            var spawns = new List<(int X, int Y)>();
            foreach (Vector2 s in level.Spawns)
                spawns.Add(((int)Math.Floor((s.X - level.Bounds.X) / 8f), (int)Math.Floor((s.Y - level.Bounds.Y) / 8f)));

            var options = new GenerationOptions
            {
                PrimaryTile = FirstChar(Settings.PrimaryTile, '1'),
                SecondaryTile = FirstChar(Settings.SecondaryTile, '3'),
                Variation = Settings.Variation / 10f,
                Hazards = Settings.Hazards,
                MaxAttempts = 10,
                Seed = Settings.Seed == 0 ? null : Settings.Seed ^ level.Name.GetHashCode(),
            };
            GenerationResult result = gen.Generate(doors, spawns, options);
            if (!result.Reachable)
            {
                Logger.Log(LogLevel.Warn, LogTag, $"{level.Name}: no reachable layout in {result.Attempts} attempts, keeping the authored room");
                continue;
            }

            level.Solids = SerializeSolids(result.Tiles);
            foreach (Spike spike in result.Spikes) level.Entities.Add(SpikeEntity(level, spike));
            Logger.Log(LogLevel.Verbose, LogTag, $"{level.Name}: {w}x{h} tiles, {result.Doors.Count} doors, {result.Spikes.Count} spikes, attempt {result.Attempts}");
        }
    }

    private static char FirstChar(string? s, char fallback) => string.IsNullOrEmpty(s) ? fallback : s[0];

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

    /// <summary>Doorways of an empty authored room: tiles of its edges where a touching room is open.</summary>
    private static bool[,] DoorsFromNeighbours(MapData map, LevelData level, int w, int h)
    {
        var doors = new bool[h, w];
        Rectangle r = level.Bounds;
        foreach (LevelData other in map.Levels)
        {
            if (other == level) continue;
            Rectangle n = other.Bounds;
            int nw = (n.Width + 7) / 8, nh = (n.Height + 7) / 8;
            char[,]? nt = null;
            char[,] Tiles() => nt ??= ParseSolids(other.Solids ?? "", nw, nh);

            if (n.Right == r.Left || n.Left == r.Right)
            {
                bool leftSide = n.Right == r.Left;
                for (int py = Math.Max(r.Top, n.Top); py < Math.Min(r.Bottom, n.Bottom); py += 8)
                {
                    int row = (py - r.Top) / 8, nrow = (py - n.Top) / 8;
                    if (row <= 0 || row >= h - 1 || nrow >= nh) continue;
                    if (Tiles()[nrow, leftSide ? nw - 1 : 0] == '0') doors[row, leftSide ? 0 : w - 1] = true;
                }
            }
            if (n.Bottom == r.Top || n.Top == r.Bottom)
            {
                bool topSide = n.Bottom == r.Top;
                for (int px = Math.Max(r.Left, n.Left); px < Math.Min(r.Right, n.Right); px += 8)
                {
                    int col = (px - r.Left) / 8, ncol = (px - n.Left) / 8;
                    if (col >= w || ncol >= nw) continue;
                    if (Tiles()[topSide ? nh - 1 : 0, ncol] == '0') doors[topSide ? 0 : h - 1, col] = true;
                }
            }
        }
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
