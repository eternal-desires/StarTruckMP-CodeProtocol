using MessagePack;

namespace StarTruckMP.Shared.Dto;

/// <summary>Where a shared item is: floating in space, or lying in somebody's truck.</summary>
[MessagePackObject]
public class ItemPlaceDto
{
    /// <summary>Net id of the player whose truck it is in, or -1 for space.</summary>
    [Key(0)] public int Vehicle { get; set; } = -1;
    /// <summary>In the truck's own axes, or in world space.</summary>
    [Key(1)] public Vector3 Position { get; set; }
    [Key(2)] public Quaternion Rotation { get; set; }
    [Key(3)] public Vector3 Velocity { get; set; }
    [Key(4)] public Vector3 AngVel { get; set; }
}

public enum ItemEvent : byte
{
    /// <summary>A loose item everyone can see and take.</summary>
    Added,
    /// <summary>Somebody took it: it is gone for the others.</summary>
    Taken,
    /// <summary>It lies or floats somewhere else now.</summary>
    Moved,
    /// <summary>Gone without anybody taking it: its owner left or it was destroyed.</summary>
    Removed
}

/// <summary>Something happened to a shared loose item (protocol 7+).</summary>
[MessagePackObject]
public class SharedItemDto
{
    [Key(0)] public ItemEvent Event { get; set; }
    /// <summary>Given out by the server.</summary>
    [Key(1)] public int ItemId { get; set; }
    /// <summary>Who did it. For <see cref="ItemEvent.Added"/>: who let go of the item.</summary>
    [Key(2)] public int By { get; set; }
    /// <summary>Whose game the item belongs to until somebody takes it.</summary>
    [Key(3)] public int Owner { get; set; }
    /// <summary>The number the sender of the Drop used, so it can tell which of its items this is.</summary>
    [Key(4)] public int Key { get; set; }
    [Key(5)] public ItemPlaceDto? Place { get; set; }
    [Key(6)] public ItemDto? Item { get; set; }
}