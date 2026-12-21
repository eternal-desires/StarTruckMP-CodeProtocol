using MessagePack;

namespace StarTruckMP.Shared.Dto;

[MessagePackObject(true)]
public class ChatDto
{
    /// <summary>Sender, or -1 for a server message.</summary>
    public int NetId { get; set; } = -1;
    public string Name { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    /// <summary>Join/leave and other notices from the server.</summary>
    public bool System { get; set; }
}
