using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CELMapViewer;

/// <summary>
/// Reading maps made by a Metroidvania Studio build with Celeste .bin support (its "celeste bridge"): tile materials
/// named <c>cel:fg:&lt;char&gt;:&lt;name&gt;</c>, objects named <c>cel:e:…</c>, <c>cel:t:…</c> or <c>cel:raw:…</c>,
/// and the original Celeste data kept in <c>celeste.level</c> (a room without its objects, as compact JSON),
/// <c>celeste.import</c> (the room's Studio geometry when it was imported) and <c>celeste.orig</c> (one entity,
/// trigger or decal: <c>signature \n name \n attrs \n nodes</c>, or <c>signature \n J{json}</c>).
/// Untouched rooms and objects come back exactly as the .bin had them; moved or resized ones are moved by the
/// Studio edit; edited tiles and properties are taken from the Studio document.
/// </summary>
public static partial class MsMapFormat
{
    private const string LevelKey = "celeste.level", ImportKey = "celeste.import", OrigKey = "celeste.orig";

    /// <summary>Keys the bridge uses for its own data; never Celeste attributes.</summary>
    private static readonly HashSet<string> BridgeKeys = new(StringComparer.Ordinal)
    {
        "celeste.level", "celeste.import", "celeste.cell", "celeste.orig", "celeste.map", "celeste.strings",
        "celeste.package", "celeste.source",
    };

    private static bool IsBridgeMaterial(string m, out char layer, out char ch)
    {
        layer = ch = '\0';
        // cel:fg:V:Av_ruinedTower
        if (m.Length < 8 || !m.StartsWith("cel:", StringComparison.Ordinal) || m[6] != ':' || (m.Length > 8 && m[8] != ':')) return false;
        string l = m.Substring(4, 2);
        if (l is not ("fg" or "bg")) return false;
        layer = l[0];
        ch = m[7];
        return true;
    }

    /// <summary>The Celeste element name of a bridge object definition, or null for a non-bridge definition.</summary>
    private static string? BridgeName(string def)
    {
        if (def.StartsWith("cel:raw:", StringComparison.Ordinal) && def.Length > 10 && def[9] == ':') return def[10..];
        if (def.StartsWith("cel:e:", StringComparison.Ordinal) || def.StartsWith("cel:t:", StringComparison.Ordinal) || def.StartsWith("cel:d:", StringComparison.Ordinal))
        {
            string rest = def[6..];
            int colon = rest.LastIndexOf(':');
            return colon > 0 ? rest[..colon] : rest;
        }
        return null;
    }

    /// <summary>A Studio definition the bridge knows: Celeste name, whether it is a sized box, its anchor and default attributes.</summary>
    internal sealed record StudioDef(string Sid, bool Trigger, bool Rect, double Jx, double Jy, List<KeyValuePair<string, JsonNode?>> Data);

    private static readonly Dictionary<string, Dictionary<string, StudioDef>?> DefsCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The bridge's <c>.studio/celeste-defs.json</c> for a map file: looked for beside the map and in the folders above it
    /// (the Studio keeps it in its install folder, maps one level down). Null when there is none.
    /// </summary>
    private static Dictionary<string, StudioDef>? StudioDefs(string? mapPath)
    {
        if (mapPath == null) return null;
        string? dir = Path.GetDirectoryName(Path.GetFullPath(mapPath));
        for (int up = 0; dir != null && up < 4; up++, dir = Path.GetDirectoryName(dir))
        {
            string f = Path.Combine(dir, ".studio", "celeste-defs.json");
            if (!File.Exists(f)) continue;
            lock (DefsCache)
            {
                if (DefsCache.TryGetValue(f, out var cached)) return cached;
                Dictionary<string, StudioDef>? defs = null;
                try
                {
                    defs = new(StringComparer.Ordinal);
                    if (JsonNode.Parse(File.ReadAllText(f))?["objects"] is JsonObject objs)
                        foreach (var (id, n) in objs)
                        {
                            if (n is not JsonObject d || Str(d["sid"]) is not { Length: > 0 } sid) continue;
                            var just = d["justification"] as JsonArray;
                            defs[id] = new StudioDef(sid, Str(d["type"]) == "trigger", d["rect"] is JsonValue r && r.TryGetValue<bool>(out bool rb) && rb,
                                just?.Count > 0 ? Float(just[0], 0.5f) : 0.5, just?.Count > 1 ? Float(just[1], 0.5f) : 0.5,
                                (d["data"] as JsonObject)?.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value)).ToList() ?? new());
                        }
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException) { defs = null; }
                DefsCache[f] = defs;
                return defs;
            }
        }
        return null;
    }

    /// <summary>"ruins:spikesUp" → "spikesUp": a project's own Studio definitions named after a Celeste entity.</summary>
    private static string? NamespacedName(string def)
    {
        int colon = def.LastIndexOf(':');
        return colon > 0 && colon < def.Length - 1 && !def.StartsWith("cel:", StringComparison.Ordinal) && !def.Contains(' ') ? def[(colon + 1)..] : null;
    }

    /// <summary>
    /// A Celeste entity or trigger for a Studio object that has no original record, placed the way the bridge exports it:
    /// boxes for sized objects, the definition's anchor for point objects, spikes by Celeste's own rules (base on the
    /// surface, length along it), default attributes from the definition, Studio properties over them.
    /// </summary>
    private static BinElement StudioObject(string def, string name, JsonObject o, Dictionary<string, string> props, int roomH, int layer, Dictionary<string, StudioDef>? defs)
    {
        var meta = defs?.GetValueOrDefault(def);
        string sid = meta?.Sid ?? name;
        var el = new BinElement(sid);
        double x = Float(o["x"]), y = Float(o["y"]), w = Math.Max(0.125, Float(o["width"], 1)), h = Math.Max(0.125, Float(o["height"], 1));
        double left = x * 8, top = roomH - (y + h) * 8, w8 = Math.Max(8, Math.Round(w * 8)), h8 = Math.Max(8, Math.Round(h * 8));
        static int P(double v) => (int)Math.Round(v);
        bool trigger = layer == 3 || meta?.Trigger == true;
        switch (sid)
        {
            case "spikesUp": el.Set("x", P(left)); el.Set("y", P(top + h * 8)); el.Set("width", (int)w8); break;
            case "spikesDown": el.Set("x", P(left)); el.Set("y", P(top)); el.Set("width", (int)w8); break;
            case "spikesLeft": el.Set("x", P(left + w * 8)); el.Set("y", P(top)); el.Set("height", (int)h8); break;
            case "spikesRight": el.Set("x", P(left)); el.Set("y", P(top)); el.Set("height", (int)h8); break;
            default:
                bool rect = trigger || (meta?.Rect ?? CatalogSized(sid) ?? (w > 1 || h > 1));
                if (rect)
                {
                    el.Set("x", P(left)); el.Set("y", P(top));
                    el.Set("width", (int)w8); el.Set("height", (int)h8);
                }
                else
                {
                    double jx = meta?.Jx ?? 0.5, jy = meta?.Jy ?? (sid is "player" or "checkpoint" ? 1 : 0.5);
                    el.Set("x", P(left + jx * w * 8)); el.Set("y", P(top + jy * h * 8));
                }
                break;
        }
        foreach (var (k, d) in meta?.Data ?? new())
            if (k is not ("x" or "y" or "width" or "height") && d is JsonValue v)
                el.Set(k, props.TryGetValue(k, out var given) ? MapBin.ParseText(given, TypeOf(v)) : ValueOf(v));
        foreach (var (k, v) in props)
            if (el.Find(k) == null && !k.StartsWith(Prefix, StringComparison.Ordinal) && k is not ("desc" or "_editorColor"))
                el.Set(k, MapBin.ParseText(v, null));
        foreach (var n in o["nodes"] as JsonArray ?? new JsonArray())
        {
            var node = new BinElement("node");
            node.Set("x", P((Float(n?["x"]) + 0.5) * 8));
            node.Set("y", P(roomH - (Float(n?["y"]) + 0.5) * 8));
            el.Children.Add(node);
        }
        return el;

        static BinType? TypeOf(JsonValue v) => v.TryGetValue<bool>(out _) ? BinType.Bool : v.TryGetValue<string>(out _) ? BinType.String :
                                               v.TryGetValue<int>(out _) ? BinType.Int : BinType.Float;
        static object ValueOf(JsonValue v) => v.TryGetValue<bool>(out bool b) ? b : v.TryGetValue<string>(out var s) ? s! :
                                              v.TryGetValue<int>(out int i) ? i : v.TryGetValue<double>(out double d) ? (float)d : v.ToString();
    }

    /// <summary>Whether the editor's entity catalogue (Lönn/Ahorn plugins) places <paramref name="sid"/> as a sized box; null if unknown.</summary>
    private static bool? CatalogSized(string sid)
    {
        var p = PluginCatalog.Entity(sid) ?? PluginCatalog.Trigger(sid);
        if (p == null || p.Placements.Count == 0) return null;
        return p.Placements.Any(pl => pl.Data.Any(kv => kv.Key is "width" or "height"));
    }

    /// <summary>Builds a room from the bridge's kept level, applying what was edited in the Studio.</summary>
    private static BinElement BridgeLevel(MapBin map, JsonObject r, Dictionary<string, string> props, Rectangle px, Point offset,
                                          int studioX, int studioY, int cols, int rows)
    {
        var level = ReadBinJson(props[LevelKey]);
        level.Name = "level";
        // geometry: the original pixels unless the room was moved or resized in the Studio
        bool sameGeometry = props.TryGetValue(ImportKey, out var imp) && imp == $"{studioX},{studioY},{cols},{rows}";
        if (sameGeometry)
        {
            level.Set("x", level.Int("x") + offset.X);
            level.Set("y", level.Int("y") + offset.Y);
        }
        else
        {
            level.Set("x", px.X); level.Set("y", px.Y);
            level.Set("width", px.Width); level.Set("height", px.Height);
        }
        // name: the original spelling unless renamed in the Studio
        string studioName = Str(r["name"]);
        string orig = level.Str("name");
        string stripped = orig.StartsWith("lvl_", StringComparison.Ordinal) ? orig[4..] : orig;
        string name = studioName.Length == 0 || studioName == stripped ? orig : "lvl_" + studioName;
        static string Bare(string n) => n.StartsWith("lvl_", StringComparison.Ordinal) ? n[4..] : n;
        bool taken = MapModel.Levels(map).Children.Any(l => Bare(l.Str("name")) == Bare(name));
        level.Set("name", taken ? MapModel.UniqueName(map, name) : name);
        // room properties edited in the Studio
        foreach (var (k, v) in props)
        {
            if (k.StartsWith(Prefix, StringComparison.Ordinal) || k.StartsWith("mapMaker.", StringComparison.Ordinal) || k is "name" or "x" or "y" or "width" or "height") continue;
            var a = level.Find(k);
            if (a != null && Convert.ToString(a.Value, CultureInfo.InvariantCulture) == v) continue;
            if (a != null && a.Value is bool ab && bool.TryParse(v, out bool vb) && ab == vb) continue;
            level.Set(k, MapBin.ParseText(v, a?.Type));
        }
        foreach (string list in new[] { "entities", "triggers", "fgdecals", "bgdecals" })
            if (level.Child(list) is { } c) c.Children.Clear();
        return level;
    }

    /// <summary>Replaces a grid with the Studio cells when they differ from what the kept level had.</summary>
    private static bool BridgeTiles(Room room, bool fg, JsonArray? cells)
    {
        var g = room.Grid(fg);
        string before = g.Serialize();
        var fresh = TileGrid.Parse("", g.Cols, g.Rows);
        foreach (var cn in cells ?? new JsonArray())
        {
            if (cn is not JsonObject c) continue;
            int x = Int(c["x"]), y = g.Rows - 1 - Int(c["y"]);
            if (x < 0 || y < 0 || x >= g.Cols || y >= g.Rows) continue;
            string m = Str(c["material"]);
            fresh[x, y] = IsBridgeMaterial(m, out _, out char ch) ? ch : m.StartsWith(MaterialPrefix) && m.Length == MaterialPrefix.Length + 1 ? m[^1] : '1';
        }
        if (fresh.Serialize() == before) return false;
        for (int y = 0; y < g.Rows; y++) for (int x = 0; x < g.Cols; x++) g[x, y] = fresh[x, y];
        room.CommitGrid(fg);
        return true;
    }

    /// <summary>
    /// The Celeste element of a bridge object: its original record, moved, resized and re-propertied by the Studio edits.
    /// Null when the object carries no readable record.
    /// </summary>
    private static BinElement? BridgeObject(JsonObject o, Dictionary<string, string> props, int roomRows, bool decal)
    {
        if (!props.TryGetValue(OrigKey, out var text)) return null;
        var lines = text.Split('\n');
        if (lines.Length < 2) return null;
        BinElement? el = null;
        if (lines[1].StartsWith('J'))
            try { el = ReadBinJson(string.Join("\n", lines.Skip(1))[1..]); } catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException) { }
        if (el == null)
        {
            if (lines.Length < 4) return null;
            el = new BinElement(Unesc(lines[1]));
            if (!ReadAttrs(el, lines[2], k => props.TryGetValue(k, out var v) ? v : null)) return null;
            if (lines[3].Length > 0)
                foreach (string node in lines[3].Split('|'))
                {
                    var n = new BinElement("node");
                    if (!ReadAttrs(n, node, null)) return null;
                    el.Children.Add(n);
                }
        }
        // properties added in the Studio
        foreach (var (k, v) in props)
            if (!k.StartsWith(Prefix, StringComparison.Ordinal) && k is not ("texture" or "isDefaultSpawn" or "_editorColor") && el.Find(k) == null)
                el.Set(k, MapBin.ParseText(v, null));

        // moved / resized: shift by the Studio edit (Studio y is up, in tiles)
        var sig = lines[0].Split(',').Select(s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : double.NaN).ToArray();
        double ox = Float(o["x"]), oy = Float(o["y"]), ow = Float(o["width"], 1), oh = Float(o["height"], 1);
        if (sig.Length >= 4 && sig.Take(4).All(double.IsFinite))
        {
            bool rect = !decal && el.Find("width") != null && el.Find("height") != null;
            double dw = (ow - sig[2]) * 8, dh = (oh - sig[3]) * 8;
            double dx = rect ? (ox - sig[0]) * 8 : (ox + ow / 2 - sig[0] - sig[2] / 2) * 8;
            double dy = rect ? -((oy + oh) - (sig[1] + sig[3])) * 8 : -((oy + oh / 2) - (sig[1] + sig[3] / 2)) * 8;
            if (Math.Abs(dx) >= 0.5 || Math.Abs(dy) >= 0.5)
            {
                el.Set("x", (int)Math.Round(el.Num("x") + dx));
                el.Set("y", (int)Math.Round(el.Num("y") + dy));
            }
            if (rect && (Math.Abs(dw) >= 0.5 || Math.Abs(dh) >= 0.5))
            {
                el.Set("width", Math.Max(8, (int)Math.Round(el.Num("width") + dw)));
                el.Set("height", Math.Max(8, (int)Math.Round(el.Num("height") + dh)));
            }
        }
        // nodes moved in the Studio (the bridge places them at node/8 - 0.5)
        var nodes = el.Children.Where(c => c.Name == "node").ToList();
        if (o["nodes"] is JsonArray sn && sn.Count == nodes.Count)
            for (int i = 0; i < nodes.Count; i++)
            {
                double nx = (Float(sn[i]?["x"]) + 0.5) * 8, ny = (roomRows - Float(sn[i]?["y"]) - 0.5) * 8;
                if (Math.Abs(nx - nodes[i].Num("x")) >= 1) nodes[i].Set("x", (int)Math.Round(nx));
                if (Math.Abs(ny - nodes[i].Num("y")) >= 1) nodes[i].Set("y", (int)Math.Round(ny));
            }
        return el;
    }

    private static bool ReadAttrs(BinElement e, string line, Func<string, string?>? property)
    {
        if (line.Length == 0) return true;
        foreach (string entry in line.Split(';'))
        {
            int eq = entry.IndexOf('=');
            if (eq <= 0 || eq + 1 >= entry.Length) return false;
            string key = Unesc(entry[..eq]);
            int colon = entry.IndexOf(':', eq);
            if (!int.TryParse(colon < 0 ? entry[(eq + 1)..] : entry[(eq + 1)..colon], out int kind) || kind is < 0 or > 7) return false;
            string? value = colon >= 0 ? Unesc(entry[(colon + 1)..]) : property?.Invoke(key);
            if (value == null) continue;   // the property was removed in the Studio
            e.Attrs.Add(Typed(key, (BinType)kind, value));
        }
        return true;
    }

    private static BinAttr Typed(string key, BinType type, string text)
    {
        switch (type)
        {
            case BinType.Bool:
                return bool.TryParse(text, out bool b) ? new BinAttr(key, type, b) : new BinAttr(key, BinType.String, text);
            case BinType.Float:
                return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? new BinAttr(key, type, f) : new BinAttr(key, BinType.String, text);
            case BinType.Byte or BinType.Short or BinType.Int:
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n))
                {
                    if (type == BinType.Byte && n is >= 0 and <= 255 || type == BinType.Short && n is >= short.MinValue and <= short.MaxValue || type == BinType.Int && n is >= int.MinValue and <= int.MaxValue)
                        return new BinAttr(key, type, (int)n);
                    return n is >= int.MinValue and <= int.MaxValue ? new BinAttr(key, BinType.Int, (int)n) : new BinAttr(key, BinType.Float, (float)n);
                }
                return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float d) ? new BinAttr(key, BinType.Float, d) : new BinAttr(key, BinType.String, text);
            default:
                return new BinAttr(key, type, text);
        }
    }

    private static string Unesc(string s)
    {
        if (s.IndexOf('%') < 0) return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
            if (s[i] == '%' && i + 2 < s.Length && int.TryParse(s.AsSpan(i + 1, 2), NumberStyles.HexNumber, null, out int c)) { sb.Append((char)c); i += 2; }
            else sb.Append(s[i]);
        return sb.ToString();
    }

    /// <summary>The bridge's lossless element JSON: {"n":name,"a":[[key,kind,value],…],"c":[child,…]}.</summary>
    private static BinElement ReadBinJson(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 });
        return ReadBinJson(doc.RootElement);
    }

    private static BinElement ReadBinJson(JsonElement j)
    {
        var e = new BinElement(j.GetProperty("n").GetString() ?? "");
        if (j.TryGetProperty("a", out var attrs))
            foreach (var a in attrs.EnumerateArray())
            {
                string key = a[0].GetString() ?? "";
                var type = (BinType)a[1].GetInt32();
                var raw = a[2];
                object value = type switch
                {
                    BinType.Bool => raw.GetBoolean(),
                    BinType.Byte or BinType.Short or BinType.Int => raw.GetInt32(),
                    BinType.Float => raw.ValueKind == JsonValueKind.String ? float.Parse(raw.GetString()!, CultureInfo.InvariantCulture) : raw.GetSingle(),
                    _ => raw.GetString() ?? "",
                };
                e.Attrs.Add(new BinAttr(key, type, value));
            }
        if (j.TryGetProperty("c", out var children))
            foreach (var c in children.EnumerateArray()) e.Children.Add(ReadBinJson(c));
        return e;
    }
}
