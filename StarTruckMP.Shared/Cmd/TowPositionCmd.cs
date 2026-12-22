using MessagePack;

namespace StarTruckMP.Shared.Cmd;

/// <summary>
/// Where a towed truck is behind the one pulling it, in the pulling truck's axes (protocol 7+,
/// unreliable, 20 times a second). Everyone puts the towed truck there, its own driver included.
/// </summary>
[MessagePackObject]
public class TowPositionCmd
{
    /// <summary>The towed player.</summary>
    [Key(0)] public int Target { get; set; }
    /// <summary>Sender's clock in seconds.</summary>
    [Key(1)] public double Time { get; set; }
    [Key(2)] public Vector3 Position { get; set; }
    [Key(3)] public Quaternion Rotation { get; set; }
}