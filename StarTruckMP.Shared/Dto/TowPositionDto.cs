using MessagePack;
using StarTruckMP.Shared.Cmd;

namespace StarTruckMP.Shared.Dto;

[MessagePackObject]
public class TowPositionDto
{
    /// <summary>The player whose truck is pulling.</summary>
    [Key(0)] public int Tower { get; set; }
    [Key(1)] public TowPositionCmd Position { get; set; } = new();
}