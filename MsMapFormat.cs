using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CELMapViewer;

/// <summary>
/// Reads and writes Metroidvania Studio's map document (format version 2, https://github.com/LBarimi/metroidvania-studio).
/// One Studio tile is one Celeste tile. Studio coordinates are in tiles with Y pointing up, so a room's y is its bottom
/// edge and cell/object y counts up from the room's bottom. Topo writes the Studio's Celeste-bridge encoding (see
/// MsMapFormat.BridgeExport.cs), so a map survives Topo → Studio → .bin or → Topo; Studio-made maps get a tile character
/// per material.
/// </summary>
public static partial class MsMapFormat
{
    public const int FormatVersion = 2;
    public const string RegionColorProperty = "mapMaker.minimapRegionColor";
    private const string Prefix = "celeste.";
    private const string MaterialPrefix = "celeste:";


    private static JsonObject Prop(string k, string v) => new() { ["key"] = k, ["value"] = v };

    // ---- import ----

    public sealed record ImportResult(List<BinElement> Levels, int Objects, Dictionary<string, char> Materials)
    {
        /// <summary>Rooms and objects read back from a Celeste-bridge record, rooms whose tiles were taken from Studio cells, and records that didn't decode.</summary>
        public int BridgeRooms, BridgeObjects, EditedTiles, Unreadable;
        /// <summary>Whether the map's own settings (stylegrounds, metadata, package) were restored from the document.</summary>
        public bool Settings;

        public string Summary => BridgeRooms == 0 ? "" :
            $" Celeste data kept by the Studio's .bin bridge: {BridgeRooms} room(s) and {BridgeObjects} object(s) restored" +
            (EditedTiles > 0 ? $", tiles edited in the Studio taken from {EditedTiles} room(s)" : "") +
            (Unreadable > 0 ? $", {Unreadable} object record(s) unreadable (rebuilt from the Studio object)" : "") +
            (Settings ? "; map settings (stylegrounds, metadata) restored" : "") + ".";
    }

    /// <summary>Fg tile characters given to Studio materials that are not Celeste tiles, in order of first use.</summary>
    private const string FgChars = "13456789abcdefghijklmnopqrstuvwxyz";
    private const string BgChars = "123456789abcdefghijklmnopqrstuvwxyz";

    /// <summary>
    /// Adds the document's rooms to <paramref name="map"/>. When the map already has rooms the import is placed to the
    /// right of them. Room names that are taken get a suffix.
    /// </summary>
    public static ImportResult Import(MapBin map, string json, string? sourcePath = null)
    {
        var doc = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 256 }) as JsonObject ?? throw new InvalidDataException("Not a JSON object.");
        if (doc["formatVersion"] == null && doc["document"] is JsonObject inner) doc = inner;   // Studio's .Recovery autosave wraps the map
        int version = doc["formatVersion"]?.GetValue<int>() ?? 0;
        if (version != FormatVersion) throw new InvalidDataException($"Unsupported Metroidvania Studio format version {version} (Topo reads version {FormatVersion}).");
        var rooms = doc["rooms"] as JsonArray ?? throw new InvalidDataException("The document has no rooms.");

        var parsed = new List<(JsonObject Room, Rectangle Px)>();
        foreach (var node in rooms)
        {
            if (node is not JsonObject r) continue;
            int w = Int(r["width"], 40), h = Int(r["height"], 23);
            if (w < 1 || h < 1 || w > 1024 || h > 1024) throw new InvalidDataException($"Room '{Str(r["name"])}' has an invalid size.");
            parsed.Add((r, new Rectangle(Int(r["x"]) * 8, -(Int(r["y"]) + h) * 8, w * 8, h * 8)));
        }
        if (parsed.Count == 0) throw new InvalidDataException("The document has no rooms.");

        // keep the layout, but put it beside the rooms already in the map
        int ox = 0, oy = 0;
        if (MapModel.Levels(map).Children.Count > 0)
        {
            var b = MapModel.MapBounds(map);
            int minX = parsed.Min(p => p.Px.X), minY = parsed.Min(p => p.Px.Y);
            ox = MapModel.Snap8(b.Right + 2 * WorldLayout.ScreenW - minX);
            oy = MapModel.Snap8(b.Top - minY);
        }

        bool settings = MapModel.Levels(map).Children.Count == 0 && RestoreShell(map, Props(doc["properties"]));
        var defs = StudioDefs(sourcePath);
        var materials = new Dictionary<string, char>(StringComparer.Ordinal);
        var bgMaterials = new Dictionary<string, char>(StringComparer.Ordinal);
        var levels = new List<BinElement>();
        int id = MapModel.NextId(map), objects = 0, bridgeRooms = 0, bridgeObjects = 0, editedTiles = 0, unreadable = 0;
        foreach (var (r, px0) in parsed)
        {
            var px = px0; px.Offset(ox, oy);
            var props = Props(r["properties"]);
            string name = Str(r["name"]);
            if (name.Length == 0) name = Str(r["id"]);
            if (name.Length == 0) name = "room";
            bool bridge = props.ContainsKey(LevelKey);
            var level = bridge
                ? BridgeLevel(map, r, props, px, new Point(ox, oy), Int(r["x"]), Int(r["y"]), px0.Width / 8, px0.Height / 8)
                : MapModel.NewLevel(MapModel.UniqueName(map, name), px.X, px.Y, px.Width, px.Height);
            foreach (var (k, v) in bridge ? new Dictionary<string, string>() : props)
            {
                if (!k.StartsWith(Prefix) || BridgeKeys.Contains(k)) continue;
                string key = k[Prefix.Length..];
                level.Set(key, MapBin.ParseText(v, level.Find(key)?.Type));
            }
            if (!bridge && !props.ContainsKey(Prefix + "c") && !props.ContainsKey("c") && props.TryGetValue(RegionColorProperty, out var hex) && WorldLayout.ParseHex(hex) is { } col)
            {
                int c = WorldLayout.NearestRegion(col);
                level.Set("c", c);
                if (WorldLayout.RegionColors[c].ToArgb() != col.ToArgb()) level.Set("color", hex.TrimStart('#'));
            }

            var room = new Room(level);
            if (bridge)
            {
                bridgeRooms++;
                if (BridgeTiles(room, true, r["foreground"] as JsonArray) | BridgeTiles(room, false, r["background"] as JsonArray)) editedTiles++;
            }
            else
            {
                if (!props.ContainsKey(Prefix + "c") && props.TryGetValue("c", out var cs) && int.TryParse(cs, out int ci)) level.Set("c", ci);
                FillGrid(room.Grid(true), r["foreground"] as JsonArray, materials, FgChars);
                FillGrid(room.Grid(false), r["background"] as JsonArray, bgMaterials, BgChars);
                room.CommitGrid(true);
                room.CommitGrid(false);
            }
            var usedIds = new Dictionary<string, HashSet<int>>();   // per list: Celeste keeps entity and trigger ids apart

            HashSet<int> Used(string list) => usedIds.TryGetValue(list, out var s) ? s : usedIds[list] = new HashSet<int>();
            foreach (var on in r["objects"] as JsonArray ?? new JsonArray())
            {
                if (on is not JsonObject o) continue;
                int layer = Int(o["layer"], 2);
                var op = Props(o["properties"]);
                string def = Str(o["definition"]);
                bool decal = layer is 4 or 5 || def.Equals("decal", StringComparison.OrdinalIgnoreCase) || def.StartsWith("cel:d:", StringComparison.Ordinal) || def.StartsWith("cel:raw:d:", StringComparison.Ordinal);
                string list = layer switch { 3 => "triggers", 4 => "fgdecals", 5 => "bgdecals", _ => decal ? "fgdecals" : "entities" };
                if (BridgeObject(o, op, px.Height / 8, decal) is { } kept)
                {
                    if (!decal && kept.Find("id") is { } kid)
                    {
                        int kv = Convert.ToInt32(kid.Value, CultureInfo.InvariantCulture);
                        // a Studio copy carries its original's record: give it a new id
                        if (!Used(list).Add(kv)) { kept.Set("id", id++); Used(list).Add(kept.Int("id")); }
                        else id = Math.Max(id, kv + 1);
                    }
                    room.GetOrAdd(list).Children.Add(kept);
                    objects++; bridgeObjects++;
                    continue;
                }
                if (op.ContainsKey(OrigKey)) unreadable++;
                string? bridgeName = BridgeName(def);
                if (!decal && (bridgeName ?? NamespacedName(def)) is { } celName)
                {
                    var made = StudioObject(def, celName, o, op, px.Height, layer, defs);
                    made.Set("id", id++);
                    made.Attrs.Insert(0, made.Attrs[^1]); made.Attrs.RemoveAt(made.Attrs.Count - 1);   // id first, like Celeste's own maps
                    if (defs?.GetValueOrDefault(def)?.Trigger == true) list = "triggers";
                    Used(list).Add(made.Int("id"));
                    room.GetOrAdd(list).Children.Add(made);
                    objects++;
                    continue;
                }
                string elName = decal ? "decal" : bridgeName ?? StudioEntity(def, layer);
                var el = new BinElement(elName);
                foreach (var (k, v) in op) el.Set(k, MapBin.ParseText(v, null));
                float ow = Float(o["width"], 1) * 8, oh = Float(o["height"], 1) * 8;
                bool sized = !decal && (op.ContainsKey("width") || op.ContainsKey("height") || layer == 3);
                if (sized && layer == 3 && !op.ContainsKey("width")) { el.Set("width", (int)Math.Max(8, ow)); el.Set("height", (int)Math.Max(8, oh)); }
                float ex = Float(o["x"]) * 8, ey = px.Height - Float(o["y"]) * 8 - (sized ? el.Num("height", oh) : 0);
                if (decal && bridgeName != null) { ex += ow / 2; ey = px.Height - Float(o["y"]) * 8 - oh / 2; }
                if (!decal) { el.Set("id", id++); Used(list).Add(el.Int("id")); }
                el.Set("x", (int)MathF.Round(ex));
                el.Set("y", (int)MathF.Round(ey));
                if (decal)
                {
                    if (el.Find("texture") == null) el.Set("texture", def.Replace('\\', '/') + ".png");
                    el.Set("scaleX", Float(o["scaleX"], 1));
                    el.Set("scaleY", Float(o["scaleY"], 1));
                    if (Float(o["rotation"]) != 0) el.Set("rotation", -Float(o["rotation"]));
                }
                foreach (var nn in o["nodes"] as JsonArray ?? new JsonArray())
                {
                    var n = new BinElement("node");
                    n.Set("x", (int)MathF.Round(Float(nn?["x"]) * 8));
                    n.Set("y", (int)MathF.Round(px.Height - Float(nn?["y"]) * 8));
                    el.Children.Add(n);
                }
                room.GetOrAdd(list).Children.Add(el);
                objects++;
            }
            MapModel.Levels(map).Children.Add(level);
            levels.Add(level);
        }
        return new ImportResult(levels, objects, materials) { Settings = settings, BridgeRooms = bridgeRooms, BridgeObjects = bridgeObjects, EditedTiles = editedTiles, Unreadable = unreadable };
    }

    /// <summary>Celeste names for Studio's own objects; anything else keeps its definition.</summary>
    private static string StudioEntity(string def, int layer) => def.ToLowerInvariant() switch
    {
        "spawn" or "respawn" or "respawnpoint" or "respawn_point" or "player" => "player",
        _ when string.IsNullOrWhiteSpace(def) => layer == 3 ? "eventTrigger" : "object",
        _ => def,
    };

    private static void FillGrid(TileGrid g, JsonArray? cells, Dictionary<string, char> materials, string chars)
    {
        foreach (var cn in cells ?? new JsonArray())
        {
            if (cn is not JsonObject c) continue;
            int x = Int(c["x"]), y = g.Rows - 1 - Int(c["y"]);
            string m = Str(c["material"]);
            char ch;
            if (m.StartsWith(MaterialPrefix) && m.Length == MaterialPrefix.Length + 1) ch = m[^1];
            else if (IsBridgeMaterial(m, out _, out char bc)) ch = bc;
            else if (!materials.TryGetValue(m, out ch))
                materials[m] = ch = chars[Math.Min(materials.Count, chars.Length - 1)];
            g[x, y] = ch;   // slopes become solid tiles
        }
    }

    private static Dictionary<string, string> Props(JsonNode? n)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in n as JsonArray ?? new JsonArray())
            if (p?["key"] is { } k) d[k.GetValue<string>()] = Str(p["value"]);
        return d;
    }

    private static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToString() ?? "";
    private static int Int(JsonNode? n, int def = 0) => n is JsonValue v ? (v.TryGetValue<int>(out int i) ? i : v.TryGetValue<double>(out double d) ? (int)Math.Round(d) : def) : def;
    private static float Float(JsonNode? n, float def = 0) => n is JsonValue v ? (v.TryGetValue<double>(out double d) ? (float)d : v.TryGetValue<int>(out int i) ? i : def) : def;
}
