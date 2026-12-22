using MessagePack;
using StarTruckMP.Shared.Cmd;

namespace StarTruckMP.Shared.Dto;

[MessagePackObject]
public class PlayerRequestDto
{
    [Key(0)] public RequestKind Kind { get; set; }
    [Key(1)] public RequestAction Action { get; set; }
    /// <summary>The other player: who asks, answers or ended it.</summary>
    [Key(2)] public int From { get; set; }
}