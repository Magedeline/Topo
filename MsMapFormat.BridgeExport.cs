using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CELMapViewer;

/// <summary>
/// Writes a map the way Metroidvania Studio's Celeste .bin bridge imports one: one Studio cell per Celeste tile, the
/// bridge's <c>cel:</c> materials and object definitions (from <c>.studio/celeste-defs.json</c> when the file is saved
/// beside a Studio install), and the original data in <c>celeste.map</c>, <c>celeste.level</c>, <c>celeste.import</c>
/// and <c>celeste.orig</c>. The Studio's .bin export then rebuilds everything the Studio didn't change exactly, and
/// Topo's own import reads it back unchanged.
/// </summary>
public static partial class MsMapFormat
{
    private const string MapKey = "celeste.map", PackageKey = "celeste.package", SourceKey = "celeste.source",
                         StringsKey = "celeste.strings", CellKey = "celeste.cell";
    private const int Cell = 8;

    /// <summary>The bridge catalogue: materials by tile character and object placements, as the Studio loads them.</summary>
    private sealed class BridgeCatalog
    {
        public sealed record Meta(string Id, string Type, string Sid, string Texture, bool Rect, double Jx, double Jy, double W, double H, Dictionary<string, JsonNode?> Data);

        public readonly Dictionary<char, string> Fg = new(), Bg = new();
        public readonly Dictionary<string, List<Meta>> BySid = new(StringComparer.Ordinal);
        public readonly Dictionary<string, Meta> DecalByTexture = new(StringComparer.OrdinalIgnoreCase);
        public static readonly BridgeCatalog Empty = new();

        public static BridgeCatalog Parse(JsonObject? root)
        {
            var c = new BridgeCatalog();
            if (root?["materials"] is JsonObject mats)
                foreach (var (id, n) in mats)
                {
                    if (n is not JsonObject m) continue;
                    string layer = Str(m["layer"]) is { Length: > 0 } l ? l : "fg", ch = Str(m["char"]) is { Length: > 0 } s ? s : "1";
                    if (ch.Length == 1) (layer == "bg" ? c.Bg : c.Fg).TryAdd(ch[0], id);
                }
            if (root?["objects"] is JsonObject objs)
                foreach (var (id, n) in objs)
                {
                    if (n is not JsonObject o) continue;
                    static double Num(JsonArray? a, int i, double fb) =>
                        a == null || a.Count <= i || a[i] is not JsonValue v ? fb : v.TryGetValue(out double d) && double.IsFinite(d) ? d : fb;
                    var just = o["justification"] as JsonArray;
                    var size = o["defaultSize"] as JsonArray;
                    var data = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                    if (o["data"] is JsonObject d) foreach (var (k, v) in d) data[k] = v;
                    var meta = new Meta(id, Str(o["type"]) is { Length: > 0 } t ? t : "entity", Str(o["sid"]), Str(o["texture"]),
                        o["rect"] is JsonValue r && r.TryGetValue(out bool rb) && rb, Num(just, 0, 0.5), Num(just, 1, 0.5), Num(size, 0, 1), Num(size, 1, 1), data);
                    if (meta.Type == "decal") c.DecalByTexture.TryAdd(TextureKey(meta.Texture), meta);
                    else
                    {
                        string key = meta.Type + ":" + meta.Sid;
                        if (!c.BySid.TryGetValue(key, out var list)) c.BySid[key] = list = new();
                        list.Add(meta);
                    }
                }
            return c;
        }

        public static string TextureKey(string texture)
        {
            string t = texture.Replace('\\', '/').Trim().TrimStart('/');
            if (t.StartsWith("decals/", StringComparison.OrdinalIgnoreCase)) t = t[7..];
            if (t.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) t = t[..^4];
            return t.ToLowerInvariant();
        }

        public string? Material(bool fg, char c) => (fg ? Fg : Bg).TryGetValue(c, out var id) ? id : null;

        public Meta? Decal(string texture) => DecalByTexture.GetValueOrDefault(TextureKey(texture));

        /// <summary>The placement whose distinguishing defaults best match the element (the bridge's own rule).</summary>
        public Meta? Placement(string type, BinElement e)
        {
            if (!BySid.TryGetValue(type + ":" + e.Name, out var list) || list.Count == 0) return null;
            if (list.Count == 1) return list[0];
            var keys = list.SelectMany(m => m.Data.Keys).Distinct().Where(k => k is not ("width" or "height" or "x" or "y"))
                .Where(k => list.Select(m => m.Data.TryGetValue(k, out var v) ? Text(v) : null).Distinct().Count() > 1).ToList();
            Meta best = list[0]; int bestScore = -1;
            foreach (var m in list)
            {
                int score = 0;
                foreach (string k in keys)
                {
                    string? want = m.Data.TryGetValue(k, out var v) ? Text(v) : null, have = e.Find(k) is { } a ? BinText(a) : null;
                    if (want != null && have != null && string.Equals(want, have, StringComparison.OrdinalIgnoreCase)) score += 2;
                    else if (want == null && have == null) score += 1;
                }
                if (score > bestScore) { best = m; bestScore = score; }
            }
            return best;
        }

        private static string? Text(JsonNode? node) => node switch
        {
            null => null,
            JsonValue v when v.TryGetValue(out bool b) => b ? "true" : "false",
            JsonValue v when v.TryGetValue(out double d) => d.ToString("R", CultureInfo.InvariantCulture),
            JsonValue v when v.TryGetValue(out string? s) => s,
            _ => node.ToJsonString(),
        };
    }

    private static readonly Dictionary<string, BridgeCatalog> CatalogCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The bridge catalogue for a map file in or under a Studio install, or the empty one.</summary>
    private static BridgeCatalog CatalogFor(string? mapPath)
    {
        if (FindDefsFile(mapPath) is not { } f) return BridgeCatalog.Empty;
        lock (CatalogCache)
        {
            if (CatalogCache.TryGetValue(f, out var c)) return c;
            try { c = BridgeCatalog.Parse(JsonNode.Parse(File.ReadAllText(f), documentOptions: new JsonDocumentOptions { MaxDepth = 64 }) as JsonObject); }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException) { c = BridgeCatalog.Empty; }
            return CatalogCache[f] = c;
        }
    }

    /// <summary><c>.studio/celeste-defs.json</c> beside the map or up to four folders above it.</summary>
    private static string? FindDefsFile(string? mapPath)
    {
        if (mapPath == null) return null;
        string? dir = Path.GetDirectoryName(Path.GetFullPath(mapPath));
        for (int up = 0; dir != null && up < 4; up++, dir = Path.GetDirectoryName(dir))
        {
            string f = Path.Combine(dir, ".studio", "celeste-defs.json");
            if (File.Exists(f)) return f;
        }
        return null;
    }

    /// <summary>Whether <paramref name="mapPath"/> is inside a Studio install whose bridge catalogue Topo can use.</summary>
    public static bool HasStudioCatalog(string? mapPath) => FindDefsFile(mapPath) != null;

    /// <summary>
    /// The map as a Metroidvania Studio document in the Celeste bridge's encoding. <paramref name="outPath"/> (where the
    /// file goes) finds the Studio's catalogue so tiles and objects show with their Studio names and art;
    /// <paramref name="source"/> is the .bin file name the Studio offers when exporting back.
    /// </summary>
    public static string Export(MapBin map, string name, string? outPath = null, string? source = null)
    {
        var cat = CatalogFor(outPath);
        var shell = map.Root.Clone();
        shell.Child("levels")?.Children.Clear();
        var doc = new JsonObject
        {
            ["formatVersion"] = FormatVersion,
            ["tileSize"] = 16,
            ["name"] = name,
            ["rooms"] = new JsonArray(),
            ["properties"] = new JsonArray
            {
                Prop(PackageKey, map.Package),
                Prop(SourceKey, source ?? name + ".bin"),
                Prop(MapKey, WriteBinJson(shell)),
                Prop(StringsKey, JsonSerializer.Serialize(map.Lookup)),
            },
            ["stylegrounds"] = new JsonArray(),
            ["layerGroups"] = new JsonArray(),
        };
        var rooms = (JsonArray)doc["rooms"]!;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string Unique(string id) { string u = id; for (int i = 2; !ids.Add(u); i++) u = id + "~" + i; return u; }
        int index = 0;
        foreach (var level in MapModel.Levels(map).Children)
        {
            index++;
            if (level.Name == "level") rooms.Add(BridgeRoom(level, index, cat, Unique));
        }
        return doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonObject BridgeRoom(BinElement level, int index, BridgeCatalog cat, Func<string, string> unique)
    {
        string fullName = level.Str("name", "room" + index);
        string name = fullName.StartsWith("lvl_", StringComparison.Ordinal) ? fullName[4..] : fullName;
        if (string.IsNullOrWhiteSpace(name)) name = "room" + index;
        double px = level.Num("x"), py = level.Num("y");
        int pw = Math.Max(Cell, (int)Math.Round(level.Num("width", 320))), ph = Math.Max(Cell, (int)Math.Round(level.Num("height", 184)));
        int cw = (pw + Cell - 1) / Cell, ch = (ph + Cell - 1) / Cell;
        int top = (int)Math.Floor(py / Cell);
        string id = unique("lvl:" + name);
        int rx = (int)Math.Floor(px / Cell), ry = -top - ch;

        var props = new JsonArray();
        foreach (var a in level.Attrs)
            if (a.Key is not ("name" or "x" or "y" or "width" or "height") && !a.Key.StartsWith(Prefix, StringComparison.Ordinal))
                props.Add(Prop(a.Key, BinText(a)));

        var objects = new JsonArray();
        int n = 0;
        foreach (var e in level.Child("entities")?.Children ?? new())
            objects.Add(BridgeObject(e, false, cat, ch, unique, id + "/e" + n++));
        foreach (var e in level.Child("triggers")?.Children ?? new())
            objects.Add(BridgeObject(e, true, cat, ch, unique, id + "/t" + n++));
        foreach (var e in level.Child("fgdecals")?.Children ?? new())
            objects.Add(BridgeDecal(e, 4, cat, ch, unique(id + "/d" + n++)));
        foreach (var e in level.Child("bgdecals")?.Children ?? new())
            objects.Add(BridgeDecal(e, 5, cat, ch, unique(id + "/d" + n++)));

        var kept = level.Clone();
        foreach (var c in kept.Children)
            if (c.Name is "entities" or "triggers" or "fgdecals" or "bgdecals") c.Children.Clear();
        props.Add(Prop(LevelKey, WriteBinJson(kept)));
        props.Add(Prop(ImportKey, $"{rx},{ry},{cw},{ch}"));
        props.Add(Prop(CellKey, Cell.ToString(CultureInfo.InvariantCulture)));

        return new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["x"] = rx,
            ["y"] = ry,
            ["width"] = cw,
            ["height"] = ch,
            ["visible"] = true,
            ["locked"] = false,
            ["foreground"] = BridgeCells(level.Child("solids")?.Str("innerText"), true, cat, cw, ch),
            ["background"] = BridgeCells(level.Child("bg")?.Str("innerText"), false, cat, cw, ch),
            ["objects"] = objects,
            ["properties"] = props,
        };
    }

    private static JsonArray BridgeCells(string? text, bool fg, BridgeCatalog cat, int cw, int ch)
    {
        var cells = new JsonArray();
        if (string.IsNullOrEmpty(text)) return cells;
        var rows = text.Replace("\r", "").Split('\n');
        for (int by = 0; by < ch && by < rows.Length; by++)
            for (int cx = 0; cx < cw && cx < rows[by].Length; cx++)
            {
                char c = rows[by][cx];
                if (c == '0' || char.IsWhiteSpace(c)) continue;
                cells.Add(new JsonObject
                {
                    ["x"] = cx, ["y"] = ch - 1 - by, ["shape"] = 0,
                    ["material"] = cat.Material(fg, c) ?? $"cel:{(fg ? "fg" : "bg")}:{c}:custom", ["groupId"] = "",
                });
            }
        return cells;
    }

    private static float R(double v) => (float)Math.Round(v, 4);
    private static string F(double v) => Math.Round(v, 4).ToString("R", CultureInfo.InvariantCulture);

    private static JsonObject StudioObj(string id, string def, int layer, float x, float y, float w, float h, float rot, float sx, float sy, JsonArray nodes, JsonArray props) => new()
    {
        ["id"] = id, ["definition"] = def, ["layer"] = layer, ["groupId"] = "",
        ["x"] = x, ["y"] = y, ["width"] = w, ["height"] = h, ["rotation"] = rot, ["scaleX"] = sx, ["scaleY"] = sy,
        ["nodes"] = nodes, ["properties"] = props,
    };

    private static string Signature(float x, float y, float w, float h, float rot, float sx, float sy, List<(float X, float Y)> nodes)
    {
        var sb = new StringBuilder();
        sb.Append(F(x)).Append(',').Append(F(y)).Append(',').Append(F(w)).Append(',').Append(F(h))
          .Append(',').Append(F(rot)).Append(',').Append(F(sx)).Append(',').Append(F(sy));
        foreach (var (nx, ny) in nodes) sb.Append(';').Append(F(nx)).Append(',').Append(F(ny));
        return sb.ToString();
    }

    private static JsonObject BridgeObject(BinElement e, bool trigger, BridgeCatalog cat, int ch, Func<string, string> unique, string id)
    {
        string type = trigger ? "trigger" : "entity";
        var meta = cat.Placement(type, e);
        double ex = e.Num("x"), ey = e.Num("y");
        bool hasSize = e.Find("width") != null && e.Find("height") != null;
        bool rect = trigger || (meta?.Rect ?? hasSize);
        double w, h; float x, y;
        if (rect)
        {
            w = Math.Max(1, e.Num("width", (float)(meta != null ? meta.W * Cell : Cell))) / Cell;
            h = Math.Max(1, e.Num("height", (float)(meta != null ? meta.H * Cell : Cell))) / Cell;
            x = R(ex / Cell); y = R(ch - ey / Cell - h);
        }
        else
        {
            w = meta?.W ?? 0.5; h = meta?.H ?? 0.5;
            if (w <= 0) w = 0.5;
            if (h <= 0) h = 0.5;
            double jx = meta?.Jx ?? 0.5, jy = meta?.Jy ?? 0.5;
            x = R((ex - jx * w * Cell) / Cell);
            y = R(ch - h - (ey - jy * h * Cell) / Cell);
        }
        var nodeList = e.Children.Where(c => c.Name == "node").Select(nd => (R(nd.Num("x") / Cell - 0.5), R(ch - nd.Num("y") / Cell - 0.5))).ToList();
        var props = new JsonArray();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in e.Attrs)
        {
            if (a.Key is "id" or "x" or "y" || (rect && a.Key is "width" or "height") || a.Key.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            props.Add(Prop(a.Key, BinText(a)));
            keys.Add(a.Key);
        }
        float fw = R(w), fh = R(h);
        props.Add(Prop(OrigKey, EncodeOrig(Signature(x, y, fw, fh, 0, 1, 1, nodeList), e, keys)));
        var nodes = new JsonArray();
        foreach (var (nx, ny) in nodeList) nodes.Add(new JsonObject { ["x"] = nx, ["y"] = ny });
        string oid = unique(e.Find("id") is { } ida ? id + "#" + BinText(ida) : id);
        return StudioObj(oid, meta?.Id ?? $"cel:raw:{(trigger ? "t" : "e")}:{e.Name}", trigger ? 3 : 2, x, y, fw, fh, 0, 1, 1, nodes, props);
    }

    private static JsonObject BridgeDecal(BinElement e, int layer, BridgeCatalog cat, int ch, string id)
    {
        string texture = e.Str("texture");
        var meta = cat.Decal(texture);
        double sx = e.Num("scaleX", 1), sy = e.Num("scaleY", 1);
        double dw = meta?.W ?? 1, dh = meta?.H ?? 1;
        double w = Math.Max(0.0625, dw * Math.Abs(sx)), h = Math.Max(0.0625, dh * Math.Abs(sy));
        float x = R(e.Num("x") / Cell - w / 2), y = R(ch - e.Num("y") / Cell - h / 2), fw = R(w), fh = R(h);
        float fsx = sx < 0 ? -1 : 1, fsy = sy < 0 ? -1 : 1, rot = R(-e.Num("rotation"));
        var props = new JsonArray();
        if (meta == null) props.Add(Prop("texture", texture));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in e.Attrs)
        {
            if (a.Key is "x" or "y" or "scaleX" or "scaleY" or "rotation" or "texture" || a.Key.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            props.Add(Prop(a.Key, BinText(a)));
            keys.Add(a.Key);
        }
        props.Add(Prop(OrigKey, EncodeOrig(Signature(x, y, fw, fh, rot, fsx, fsy, new()), e, keys)));
        return StudioObj(id, meta?.Id ?? "Decal", layer, x, y, fw, fh, rot, fsx, fsy, new JsonArray(), props);
    }

    /// <summary>An attribute's text the way the bridge writes it: true/false, invariant numbers, the string itself.</summary>
    private static string BinText(BinAttr a) => a.Value switch
    {
        bool b => b ? "true" : "false",
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        double d => ((float)d).ToString("R", CultureInfo.InvariantCulture),
        IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
        _ => a.Value?.ToString() ?? "",
    };

    /// <summary>The bridge's <c>celeste.orig</c> record (its OrigCodec.Encode).</summary>
    private static string EncodeOrig(string signature, BinElement e, ISet<string> inProperties)
    {
        var sb = new StringBuilder(signature).Append('\n');
        if (!e.Children.All(c => c.Name == "node" && c.Children.Count == 0)) return sb.Append('J').Append(WriteBinJson(e)).ToString();
        string name = Esc(e.Name);
        if (name.StartsWith('J')) name = "%4A" + name[1..];
        sb.Append(name).Append('\n');
        OrigAttrs(sb, e, inProperties);
        sb.Append('\n');
        bool first = true;
        foreach (var node in e.Children)
        {
            if (!first) sb.Append('|');
            first = false;
            OrigAttrs(sb, node, null);
        }
        return sb.ToString();
    }

    private static void OrigAttrs(StringBuilder sb, BinElement e, ISet<string>? inProperties)
    {
        for (int i = 0; i < e.Attrs.Count; i++)
        {
            var a = e.Attrs[i];
            if (i > 0) sb.Append(';');
            sb.Append(Esc(a.Key)).Append('=').Append((int)a.Type);
            if (inProperties == null || !inProperties.Contains(a.Key)) sb.Append(':').Append(Esc(BinText(a)));
        }
    }

    private static readonly char[] Special = { '%', ';', '=', ':', '|', '\n', '\r' };

    private static string Esc(string s)
    {
        if (s.IndexOfAny(Special) < 0) return s;
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
            if (Array.IndexOf(Special, c) >= 0) sb.Append('%').Append(((int)c).ToString("X2"));
            else sb.Append(c);
        return sb.ToString();
    }

    /// <summary>The bridge's lossless element JSON (BinJson.Serialize).</summary>
    private static string WriteBinJson(BinElement e)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream)) WriteBinJson(w, e);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteBinJson(Utf8JsonWriter w, BinElement e)
    {
        w.WriteStartObject();
        w.WriteString("n", e.Name);
        if (e.Attrs.Count > 0)
        {
            w.WriteStartArray("a");
            foreach (var a in e.Attrs)
            {
                w.WriteStartArray();
                w.WriteStringValue(a.Key);
                w.WriteNumberValue((int)a.Type);
                switch (a.Value)
                {
                    case bool b: w.WriteBooleanValue(b); break;
                    case int n: w.WriteNumberValue(n); break;
                    case float f:
                        if (float.IsFinite(f)) w.WriteNumberValue(f); else w.WriteStringValue(f.ToString("R", CultureInfo.InvariantCulture));
                        break;
                    default: w.WriteStringValue(a.Value?.ToString() ?? ""); break;
                }
                w.WriteEndArray();
            }
            w.WriteEndArray();
        }
        if (e.Children.Count > 0)
        {
            w.WriteStartArray("c");
            foreach (var c in e.Children) WriteBinJson(w, c);
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    /// <summary>Restores the map settings (stylegrounds, metadata, fillers, package, string order) kept in a bridge document.</summary>
    private static bool RestoreShell(MapBin map, Dictionary<string, string> docProps)
    {
        if (!docProps.TryGetValue(MapKey, out var json)) return false;
        BinElement shell;
        try { shell = ReadBinJson(json); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException) { return false; }
        if (shell.Name != "Map") return false;
        var levels = MapModel.Levels(map);
        int at = shell.Children.FindIndex(c => c.Name == "levels");
        if (at >= 0) shell.Children[at] = levels; else shell.Children.Insert(0, levels);
        map.Root.Attrs = shell.Attrs;
        map.Root.Children = shell.Children;
        if (docProps.TryGetValue(PackageKey, out var pkg)) map.Package = pkg;
        if (docProps.TryGetValue(StringsKey, out var strings))
            try { map.Lookup = JsonSerializer.Deserialize<List<string>>(strings) ?? map.Lookup; } catch (JsonException) { }
        return true;
    }
}
