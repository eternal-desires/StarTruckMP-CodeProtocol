using MessagePack;

namespace StarTruckMP.Shared.Dto;

/// <summary>
/// One of the game's items with its condition, enough to make the same item in another player's game.
/// Values the item doesn't have are -1.
/// </summary>
[MessagePackObject]
public class ItemDto
{
    /// <summary>Key of the game's inventory catalogue.</summary>
    [Key(0)] public string Id { get; set; } = string.Empty;
    [Key(1)] public int HitPoints { get; set; } = -1;
    [Key(2)] public int PowerPoints { get; set; } = -1;
    [Key(3)] public int FillAmount { get; set; } = -1;
    [Key(4)] public int UsesLeft { get; set; } = -1;
    [Key(5)] public float Temperature { get; set; } = float.NaN;
    /// <summary>What is packed in it, for boxes.</summary>
    [Key(6)] public PackedItemDto[] Contents { get; set; } = [];
}

/// <summary>An item in a box, and the cells of the box it takes up.</summary>
[MessagePackObject]
public class PackedItemDto
{
    [Key(0)] public int[] Cells { get; set; } = [];
    [Key(1)] public float Rotation { get; set; }
    [Key(2)] public ItemDto Item { get; set; } = new();
}