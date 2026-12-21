using MessagePack;
using StarTruckMP.Shared.Dto;

namespace StarTruckMP.Shared.Cmd;

[MessagePackObject]
public class UpdateTrailerCmd
{
    [Key(0)]
    public int TrailerCount { get; set; }
    [Key(1)]
    public string LiveryId { get; set; }
    [Key(2)]
    public string CargoTypeId { get; set; }
    /// <summary>Every hitched trailer, front to back. The fields above describe the first one.</summary>
    [Key(3)]
    public ContainerDto[] Containers { get; set; } = [];
}