using MessagePack;

namespace StarTruckMP.Shared.Dto;

/// <summary>One hitched trailer, front to back.</summary>
[MessagePackObject]
public class ContainerDto
{
    /// <summary>Key in the game's cargo catalogue.</summary>
    [Key(0)]
    public string CargoTypeId { get; set; } = string.Empty;
    [Key(1)]
    public string LiveryId { get; set; } = string.Empty;
    /// <summary>Hull condition, 1 = intact, 0 = wrecked (the game's CargoContainer.DamagePercent, which despite its name is what is left).</summary>
    [Key(2)]
    public float Condition { get; set; } = 1f;
}
