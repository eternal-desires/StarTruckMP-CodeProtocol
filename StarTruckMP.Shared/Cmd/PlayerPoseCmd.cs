using MessagePack;

namespace StarTruckMP.Shared.Cmd;

public enum PoseState : byte
{
    /// <summary>Not to be shown (loading, docked in a menu).</summary>
    Hidden,
    /// <summary>On foot inside a truck.</summary>
    Walking,
    /// <summary>In the driver's seat.</summary>
    Seated,
    /// <summary>Outside in a space suit.</summary>
    SpaceWalk
}

/// <summary>
/// What a player's character is doing (protocol 7+, unreliable, 20 times a second while it moves).
/// Inside a truck everything is relative to that truck, so it stays in place however fast the truck goes.
/// </summary>
[MessagePackObject]
public class PlayerPoseCmd
{
    /// <summary>Sender's clock in seconds when the pose was sampled.</summary>
    [Key(0)] public double Time { get; set; }
    [Key(1)] public PoseState State { get; set; }
    /// <summary>Net id of the player whose truck this is relative to, or -1 for world space.</summary>
    [Key(2)] public int Vehicle { get; set; } = -1;
    /// <summary>The middle of the character: 0.84 m above the soles, 0.9 m below the eyes.</summary>
    [Key(3)] public Vector3 Position { get; set; }
    [Key(4)] public Quaternion Rotation { get; set; }
    [Key(5)] public Vector3 Velocity { get; set; }
    /// <summary>Where the player looks, in degrees from straight ahead of the body.</summary>
    [Key(6)] public float LookYaw { get; set; }
    [Key(7)] public float LookPitch { get; set; }
    /// <summary>Catalogue id of the item in the player's hands, or empty.</summary>
    [Key(8)] public string HeldItem { get; set; } = string.Empty;
}