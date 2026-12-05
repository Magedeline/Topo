namespace Celeste.Mod.ProceduralLevel;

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

    /// <summary>Place spikes where the model predicts hazards.</summary>
    public bool Hazards { get; set; } = true;

    /// <summary>Fixed seed for repeatable layouts; 0 = a new layout every load.</summary>
    [SettingIgnore]
    public int Seed { get; set; } = 0;
}
