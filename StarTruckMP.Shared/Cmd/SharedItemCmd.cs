using MessagePack;
using StarTruckMP.Shared.Dto;

namespace StarTruckMP.Shared.Cmd;

public enum ItemAction : byte
{
    /// <summary>Share an item: dropped in space, handed over in another truck, or lying in our truck.</summary>
    Drop,
    /// <summary>Take a shared item. The first one gets it.</summary>
    Take,
    /// <summary>Its owner says where it is now.</summary>
    Move,
    /// <summary>Its owner doesn't share it any more.</summary>
    Withdraw
}

/// <summary>What a client wants to do with a loose item (protocol 7+).</summary>
[MessagePackObject]
public class SharedItemCmd
{
    [Key(0)] public ItemAction Action { get; set; }
    /// <summary>The server's number, for everything but <see cref="ItemAction.Drop"/>.</summary>
    [Key(1)] public int ItemId { get; set; }
    /// <summary>The sender's own number for a dropped item.</summary>
    [Key(2)] public int Key { get; set; }
    [Key(3)] public ItemPlaceDto? Place { get; set; }
    [Key(4)] public ItemDto? Item { get; set; }
}