using System.Text.Json.Nodes;

namespace CELMapViewer.Agent;

/// <summary>Metroidvania progression: tag items and gated openings, then check reachability in spheres, stranding and dead tags.</summary>
public sealed partial class MapTools
{
    private readonly object _progressionGate = new();

    private void RegisterProgression()
    {
        Add("progression", "Metroidvania progression check. Tag what the player picks up (tag_item: an ability, key or anything, in a room) and which " +
            "room openings need it (tag_gate: room, side, optional at = a cell on that side, needs = tokens). Tokens: item names (all needed), " +
            "'a|b' for either, 'key>=2' for a count, 'never' to block one direction (dir=in/out makes a one-way door). analyze walks the map " +
            "from the start in spheres (what each item opens), and reports items and goals that can't be reached, gates needing something no " +
            "item gives, and places where the player gets stranded with the items they have. Flags set in a room, crystal hearts, keys and " +
            "cassettes count as items automatically (flag:NAME, heart, key, cassette). Tags live in <map>.progression.json, not in the map.", true,
            Props(("action", Enum("What to do.", "analyze", "read", "tag_item", "untag_item", "tag_gate", "untag_gate", "set_goals", "clear")),
                  ("name", P("string", "Item name for tag_item/untag_item, e.g. dash2, grapple, flag:lever1.")),
                  ("room", RoomP),
                  ("side", Enum("Gate side (omit = every opening of the room).", "left", "right", "top", "bottom")),
                  ("at", P("integer", "Gate: a cell along the side that picks one opening when the side has several.")),
                  ("needs", new JsonObject { ["type"] = "array", ["items"] = P("string", "Token."), ["description"] = "Gate requirements, e.g. [\"dash2\", \"key>=2\"]." }),
                  ("dir", Enum("Gate direction: both (default), in (entering the room only), out (leaving only).", "both", "in", "out")),
                  ("note", P("string", "Optional note on the tag.")),
                  ("goals", new JsonObject { ["type"] = "array", ["items"] = P("string", "Room."), ["description"] = "set_goals: rooms that finish the map (empty = end markers)." }),
                  ("movement", P("boolean", "analyze: use the movement model inside rooms, so drops you can't climb back are one-way (slower; default false).")),
                  ("tech", Enum("analyze with movement: movement budget (default advanced).", "nodash", "basic", "advanced")),
                  ("auto", P("boolean", "analyze: count flags, hearts, keys and cassettes as items (default true).")),
                  ("list_rooms", P("boolean", "analyze: list the rooms of each sphere (default false: counts only)."))),
            new[] { "action" }, ProgressionTool);
    }

    private ProgressionSpec LoadProgression()
    {
        try { return ProgressionStore.Load(_host.Path); }
        catch (InvalidDataException ex) { throw new ToolException(ex.Message); }
    }

    private void SaveProgression(ProgressionSpec spec) => ProgressionStore.Save(_host.Path, spec);

    private ToolResult ProgressionTool(JsonObject a)
    {
        string action = Req(a, "action").ToLowerInvariant();
        lock (_progressionGate)
        {
            var spec = LoadProgression();
            string Room() => FindRoomName(Req(a, "room"));
            switch (action)
            {
                case "read":
                    return ToolResult.Json(spec.ToJson());
                case "analyze":
                    return _host.Invoke(() =>
                    {
                        var map = MapOrThrow();
                        var tech = (S(a, "tech") ?? "advanced").ToLowerInvariant() switch { "nodash" => Tech.NoDash, "basic" => Tech.Basic, _ => Tech.Advanced };
                        var res = Progression.Analyze(map, spec, B(a, "auto", true), B(a, "movement"), tech);
                        var j = Progression.ToJson(res, B(a, "list_rooms"));
                        j["tags"] = $"{spec.Items.Count} item(s), {spec.Gates.Count} gate(s)";
                        return ToolResult.Json(j);
                    });
                case "tag_item":
                {
                    string name = Req(a, "name"), room = Room();
                    spec.Items.Add(new ProgressionSpec.Item(name, room, S(a, "note")));
                    SaveProgression(spec);
                    return ToolResult.Text($"Item '{name}' in {room} tagged ({spec.Items.Count} item(s)).");
                }
                case "untag_item":
                {
                    string name = Req(a, "name");
                    string? room = S(a, "room") is { Length: > 0 } ? Room() : null;
                    int n = spec.Items.RemoveAll(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && (room == null || i.Room.Equals(room, StringComparison.OrdinalIgnoreCase)));
                    SaveProgression(spec);
                    return ToolResult.Text($"Removed {n} item tag(s).");
                }
                case "tag_gate":
                {
                    string room = Room();
                    var needs = ProgressionSpec.ParseNeeds(a["needs"]);
                    if (needs.Count == 0) throw new ToolException("tag_gate needs 'needs' (e.g. [\"dash2\"], or [\"never\"] with dir for a one-way door).");
                    string dir = (S(a, "dir") ?? "both").ToLowerInvariant();
                    if (dir is not ("both" or "in" or "out")) throw new ToolException("dir must be both, in or out.");
                    string? side = S(a, "side") is { Length: > 0 } sd ? sd.ToLowerInvariant() : null;
                    int? at = I(a, "at");
                    spec.Gates.RemoveAll(g => g.Room.Equals(room, StringComparison.OrdinalIgnoreCase) && g.Side == side && g.At == at && g.Dir == dir);
                    spec.Gates.Add(new ProgressionSpec.Gate(room, side, at, needs, dir, S(a, "note")));
                    SaveProgression(spec);
                    return ToolResult.Text($"Gate on {room}{(side != null ? " " + side : " (every opening)")}{(at != null ? " at " + at : "")}{(dir != "both" ? " (" + dir + ")" : "")} needs {string.Join(" + ", needs)}.");
                }
                case "untag_gate":
                {
                    string room = Room();
                    string? side = S(a, "side") is { Length: > 0 } sd ? sd.ToLowerInvariant() : null;
                    int n = spec.Gates.RemoveAll(g => g.Room.Equals(room, StringComparison.OrdinalIgnoreCase) && (side == null || g.Side == side));
                    SaveProgression(spec);
                    return ToolResult.Text($"Removed {n} gate tag(s).");
                }
                case "set_goals":
                {
                    spec.Goals.Clear();
                    foreach (var g in a["goals"] as JsonArray ?? new JsonArray())
                        if (g?.ToString() is { Length: > 0 } r) spec.Goals.Add(FindRoomName(r));
                    SaveProgression(spec);
                    return ToolResult.Text(spec.Goals.Count == 0 ? "Goals cleared: end markers count as goals." : "Goals: " + string.Join(", ", spec.Goals) + ".");
                }
                case "clear":
                    SaveProgression(new ProgressionSpec());
                    return ToolResult.Text("All progression tags removed.");
                default:
                    throw new ToolException("Unknown action.");
            }
        }
    }

    private string FindRoomName(string name) => _host.Invoke(() => FindRoom(name).Name);
}
