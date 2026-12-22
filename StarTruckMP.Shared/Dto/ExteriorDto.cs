using MessagePack;

namespace StarTruckMP.Shared.Dto;

/// <summary>
/// How a player's truck and suit look from outside: the game's CustomizationStateData exterior fields.
/// Ids are keys of the game's customization catalogue; empty means "keep the default".
/// </summary>
[MessagePackObject]
public class ExteriorDto
{
    [Key(0)] public string LiveryId { get; set; } = string.Empty;
    /// <summary>Paint finish (e.g. "metallic").</summary>
    [Key(1)] public string Material { get; set; } = string.Empty;
    /// <summary>The six paint colours, 0xRRGGBB.</summary>
    [Key(2)] public int[] Colors { get; set; } = [];
    [Key(3)] public string HoodOrnament { get; set; } = string.Empty;
    [Key(4)] public string HoodGrill { get; set; } = string.Empty;
    [Key(5)] public string Exhausts { get; set; } = string.Empty;
    [Key(6)] public string HoodSensors { get; set; } = string.Empty;
    [Key(7)] public string LicensePlate { get; set; } = string.Empty;
    [Key(8)] public string LicensePlateLabel { get; set; } = string.Empty;
    [Key(9)] public string WindscreenDecal { get; set; } = string.Empty;
    /// <summary>The space suit, which is also what the player looks like (protocol 7+).</summary>
    [Key(10)] public string SpaceSuit { get; set; } = string.Empty;
}
