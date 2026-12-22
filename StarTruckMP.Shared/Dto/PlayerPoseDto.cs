using MessagePack;
using StarTruckMP.Shared.Cmd;

namespace StarTruckMP.Shared.Dto;

/// <summary>A player's pose as sent on to the others in the sector.</summary>
[MessagePackObject]
public class PlayerPoseDto
{
    [Key(0)] public int NetId { get; set; }
    [Key(1)] public PlayerPoseCmd Pose { get; set; } = new();
}