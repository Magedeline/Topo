#if TOPO_AI
using PL = Celeste.Mod.ProceduralLevel;

namespace CELMapViewer;

/// <summary>
/// Room terrain from the trained model of the ProceduralLevel mod (PyTorch model exported to ONNX, run on the CPU).
/// Same inputs as <see cref="RoomTerrain"/>: the room's doorways, from the walls it shares with other rooms, and its
/// player spawns. The model draws the ground, platforms and hazards; spikes and spinners become entities marked
/// <see cref="RoomTerrain.Mark"/>, so regenerating replaces only them. AI edition only.
/// </summary>
public static class MlTerrain
{
    private static PL.RoomGenerator? _gen;

    private static PL.RoomGenerator Generator()
    {
        if (_gen != null) return _gen;
        using var s = typeof(MlTerrain).Assembly.GetManifestResourceStream("celeste_room_gen.onnx")
                      ?? throw new InvalidOperationException("The terrain model is not embedded in this build.");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return _gen = new PL.RoomGenerator(ms.ToArray());
    }

    /// <summary>Generates terrain for <paramref name="levels"/>; returns how many rooms the model solved (every exit reachable).</summary>
    public static string StyleName(int style) => style switch { 0 => "indoor", 1 => "outdoor", 2 => "summit", _ => "style from the tileset" };

    private static PL.TerrainStyle? StyleOf(int style) => style is >= 0 and <= 2 ? (PL.TerrainStyle)style : null;

    /// <summary>Door mask (rows, columns) of a room: its doorways open on the perimeter.</summary>
    private static bool[,] DoorMask(int w, int h, IEnumerable<RoomTerrain.Door> doors)
    {
        var mask = new bool[h, w];
        foreach (var d in doors)
            for (int i = d.A; i <= d.B; i++)
                switch (d.Side)
                {
                    case 'L' when i >= 0 && i < h: mask[i, 0] = true; break;
                    case 'R' when i >= 0 && i < h: mask[i, w - 1] = true; break;
                    case 'T' when i >= 0 && i < w: mask[0, i] = true; break;
                    case 'B' when i >= 0 && i < w: mask[h - 1, i] = true; break;
                }
        return mask;
    }

    /// <param name="style">-1 = from the tileset, 0 = indoor, 1 = outdoor, 2 = summit.</param>
    public static (int Rooms, int Reachable) Fill(MapBin map, IReadOnlyList<BinElement> levels, int seed, Func<BinElement, char> tileFor, char bg, int style = -1)
    {
        var gen = Generator();
        var all = MapModel.Levels(map).Children;
        var doors = RoomTerrain.Doors(all);
        var rng = new WorldLayout.Rng(seed);
        int id = MapModel.NextId(map), reachable = 0;
        foreach (var l in levels)
        {
            var room = new Room(l);
            int w = room.Cols, h = room.Rows;
            var mask = DoorMask(w, h, doors[l]);
            var spawns = room.EntitiesEl.Children.Where(MapModel.IsSpawn).Select(e => (e.Int("x") / 8, e.Int("y") / 8 - 1)).ToList();
            char tile = tileFor(l);
            var o = new PL.GenerationOptions
            {
                PrimaryTile = tile, SecondaryTile = tile, Seed = rng.Next(int.MaxValue),
                Style = StyleOf(style) ?? PL.RoomGenerator.StyleOfChar(tile), FallbackStyle = PL.TerrainStyle.Outdoor,
            };
            var r = gen.Generate(mask, spawns, o);
            if (r.Reachable) reachable++;

            var fg = room.Grid(true);
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) fg[x, y] = r.Tiles[y, x];
            room.CommitGrid(true);
            if (bg != '0')
            {
                var g = room.Grid(false);
                for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) g[x, y] = bg;
                room.CommitGrid(false);
            }
            var ents = room.EntitiesEl.Children;
            ents.RemoveAll(e => e.Find(RoomTerrain.Mark) != null);
            void Add(BinElement e) { e.Set("id", id++); e.Set(RoomTerrain.Mark, true); ents.Add(e); }
            foreach (var s in r.Spikes)
            {
                bool vertical = s.Direction is PL.SpikeDirection.Left or PL.SpikeDirection.Right;
                var e = new BinElement("spikes" + s.Direction);
                e.Set("x", s.X * 8); e.Set("y", s.Y * 8);
                e.Set(vertical ? "height" : "width", 8);
                e.Set("type", "default");
                Add(e);
            }
            foreach (var s in r.Spinners)
            {
                var e = new BinElement("spinner");
                e.Set("x", s.X * 8 + 4); e.Set("y", s.Y * 8 + 4);
                e.Set("attachToSolid", false);
                Add(e);
            }
        }
        return (levels.Count, reachable);
    }
}
#endif
