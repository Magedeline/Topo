namespace Celeste.Mod.ProceduralLevel;

public enum StyleChoice { Auto, Indoor, Outdoor, Summit }

public enum SpinnerChoice { Auto, Always, Never }

public enum AuthoredRoomMode { SurfaceDetail, FullRegeneration }

public class ProceduralLevelSettings : EverestModuleSettings
{
    /// <summary>Regenerate procedural rooms each time a chapter loads.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Rooms whose names start with this are generated.</summary>
    [SettingIgnore]
    public string RoomPrefix { get; set; } = "procgen";

    /// <summary>Tileset character for the primary terrain class (ForegroundTiles.xml id).</summary>
    [SettingIgnore]
    public string PrimaryTile { get; set; } = "1";

    /// <summary>Tileset character for the secondary terrain class.</summary>
    [SettingIgnore]
    public string SecondaryTile { get; set; } = "3";

    /// <summary>How much layouts vary between loads, in tenths of a logit (0 = always the model's top choice).</summary>
    [SettingRange(0, 40)]
    public int Variation { get; set; } = 15;

    /// <summary>Shape of the generated terrain. Auto reads it from the room's tilesets (then the chapter's):
    /// Indoor = City, Old Site, Resort, Temple, Core; Outdoor = Prologue, Cliffside, Reflection; Summit (open space) = Summit, Farewell.</summary>
    public StyleChoice Style { get; set; } = StyleChoice.Auto;

    /// <summary>How strongly the terrain follows its style, in tenths (10 = the model's plain output; higher makes
    /// indoor rooms more enclosed and open-space rooms airier).</summary>
    [SettingRange(10, 40)]
    public int StyleStrength { get; set; } = 20;

    /// <summary>What happens to a procedural room that already has terrain. SurfaceDetail keeps its shape and route:
    /// only wall faces roughen by about a tile, no hazards are added and the tilesets stay. FullRegeneration lets the
    /// model rebuild the terrain (sections of big rooms). Empty rooms are always generated in full.</summary>
    public AuthoredRoomMode AuthoredRooms { get; set; } = AuthoredRoomMode.SurfaceDetail;

    /// <summary>Rooms with terrain that are bigger than this many screens (40x23 tiles each) are regenerated in
    /// screen-sized sections, stitched to the authored terrain around them, instead of all at once.</summary>
    [SettingRange(1, 16)]
    public int SectionScreens { get; set; } = 4;

    /// <summary>Sections regenerated per load in a sectioned room; the others keep their authored terrain.</summary>
    [SettingRange(1, 32)]
    public int MaxSections { get; set; } = 6;

    /// <summary>Place spikes where the model predicts hazards.</summary>
    public bool Hazards { get; set; } = true;

    /// <summary>Hazards floating in open air become spinners. Auto: only where the tilesets are ones vanilla
    /// uses spinners with (Resort, Temple, Reflection, Summit, Farewell); City, Old Site, cliffside and Core get
    /// spikes only. Hazards on a surface are always spikes.</summary>
    public SpinnerChoice Spinners { get; set; } = SpinnerChoice.Auto;

    /// <summary>Fixed seed for repeatable layouts; 0 = a new layout every load.</summary>
    [SettingIgnore]
    public int Seed { get; set; } = 0;
}
