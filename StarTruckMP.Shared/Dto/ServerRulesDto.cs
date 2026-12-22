using MessagePack;

namespace StarTruckMP.Shared.Dto;

/// <summary>
/// Gameplay rules the server sets for everyone (protocol 6+). Sent right after the welcome and
/// again whenever the owner changes them while the server is running.
/// </summary>
[MessagePackObject(true)]
public class ServerRulesDto
{
    /// <summary>Trucks and trailers of other players are solid.</summary>
    public bool Collisions { get; set; }

    /// <summary>Other trucks turn see-through and can't be hit while crowding a cargo zone or docking bay.</summary>
    public bool GhostMode { get; set; } = true;
}
