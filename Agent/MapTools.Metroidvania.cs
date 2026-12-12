using System.Text.Json.Nodes;

namespace CELMapViewer.Agent;

// The metroidvania world generator (Metroidvania.cs) as an agent tool.
public sealed partial class MapTools
{
    private const string MetroidvaniaTool = "generate_metroidvania";

    private void RegisterMetroidvania()
    {
        Add(MetroidvaniaTool, "Generate a whole connected metroidvania world as new rooms in one undo step: areas that each lead to an ability, the ability opening " +
            "the way to the area's boss, the next area behind that ability or a key the boss guards, a goal behind all bosses, shortcuts and optional challenge paths. " +
            "Rooms get walls/terrain with doorways only where planned, spawns, strawberries in loot rooms and a crystal heart in the goal. Locks, one-way doors, " +
            "abilities, keys and bosses become progression tags ONLY: nothing physical blocks the player until you build the gates, pickups and boss fights the tags " +
            "describe (see the notes in the progression tool). Room names carry the role, e.g. world-a2-boss.", false,
            Props(("rooms", P("integer", $"Rooms, {Metroidvania.MinRooms}-{Metroidvania.MaxRooms} (default 40).")),
                  ("areas", P("integer", "Areas, 1-6 (default: from the room count).")),
                  ("abilities", ArrayP("Ability names in the order they are found, one per area. Use what the mod has (default: " + string.Join(", ", Metroidvania.DefaultAbilities) + ").", new JsonObject { ["type"] = "string" })),
                  ("shortcuts", P("boolean", "One-way shortcuts from each ability back to the area's start (default true).")),
                  ("challenges", P("boolean", "Optional challenge paths with loot (default true).")),
                  ("seed", P("integer", "Seed (default random; reported back).")),
                  ("terrain", Enum("full = generated terrain (default), walls = blocked-out rooms, none = empty rooms.", "full", "walls", "none")),
                  ("difficulty", Enum("Terrain difficulty (default normal).", RoomTerrain.Difficulties.Select(d => d.ToLowerInvariant()).ToArray())),
                  ("tile", P("string", "Foreground tileset char for all rooms (default: one tileset per area).")),
                  ("prefix", P("string", "Room name prefix (default 'world').")),
                  ("replace", P("boolean", "Remove all existing rooms and progression tags first (default false: add beside them)."))), None, GenerateMetroidvania);
    }

    private ToolResult GenerateMetroidvania(JsonObject a)
    {
        int difficulty = Array.FindIndex(RoomTerrain.Difficulties, d => d.Equals(S(a, "difficulty") ?? "normal", StringComparison.OrdinalIgnoreCase));
        if (difficulty < 0) throw new ToolException("difficulty is easy, normal, hard or progressive.");
        string terrain = (S(a, "terrain") ?? "full").ToLowerInvariant();
        if (terrain is not ("full" or "walls" or "none")) throw new ToolException("terrain is full, walls or none.");
        string prefix = S(a, "prefix") is { Length: > 0 } p ? p : "world";
        string? tile = S(a, "tile") is { Length: > 0 } t ? t : null;
        bool replace = B(a, "replace");
        var names = a["abilities"] is JsonArray list ? Metroidvania.ParseAbilities(string.Join(",", list.Select(n => n?.ToString()))) : null;
        var options = new Metroidvania.Options
        {
            Rooms = I(a, "rooms") ?? 40, Areas = I(a, "areas") ?? 0, Seed = I(a, "seed") ?? Random.Shared.Next(1, int.MaxValue),
            Shortcuts = B(a, "shortcuts", true), Challenges = B(a, "challenges", true),
            Abilities = names is { Count: > 0 } ? names : Metroidvania.DefaultAbilities,
        };
        _host.Invoke(() => { MapOrThrow(); return 0; });
        WorldLayout.World world;
        try { world = Metroidvania.Generate(options); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { throw new ToolException(ex.Message); }

        return Edit(() =>
        {
            var map = MapOrThrow();
            if (replace) MapModel.Levels(map).Children.Clear();
            var added = WorldLayout.AddToMap(map, world, WorldLayout.OriginBeside(map), prefix, terrain == "walls", tile?[0] ?? '1');
            if (terrain == "full") RoomTerrain.Fill(map, added, difficulty, options.Seed, tile != null ? _ => tile[0] : RoomTerrain.RegionTiles(_host.FgTiler, '1'), '0');
            if (terrain != "none") Metroidvania.PlaceCollectibles(map, world, added);
            string check = terrain == "none" ? "skipped, empty rooms have no walls yet" : Metroidvania.Check(world, added, movement: false);
            Metroidvania.SaveTags(_host.Path, world, added, prefix, replace);
            return (added[0], $"Generated a metroidvania world of {added.Count} rooms (seed {options.Seed}), start {new Room(added[0]).Name}, goal {new Room(added[world.Plan!.Goal]).Name}.\n" +
                string.Join("\n", Metroidvania.Describe(world.Plan)) + $"\nProgression check: {check}.\n" +
                "The locks are progression tags, not obstacles: read them with the progression tool and build each gate, pickup and boss.");
        }, withTags: true);
    }
}
