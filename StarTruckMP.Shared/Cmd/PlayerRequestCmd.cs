using MessagePack;

namespace StarTruckMP.Shared.Cmd;

public enum RequestKind : byte
{
    /// <summary>Coming aboard another player's truck.</summary>
    Board,
    /// <summary>Taking another player's truck in tow.</summary>
    Tow
}

public enum RequestAction : byte
{
    /// <summary>May I? Sent by the visitor or the towing truck.</summary>
    Ask,
    Accept,
    Decline,
    /// <summary>It is over. Either side can send it, and the server does when one of them leaves.</summary>
    End
}

/// <summary>
/// Something between two players that needs both to agree (protocol 7+). The server passes it on and
/// remembers who is visiting or towing whom, so it can end it when a player leaves.
/// </summary>
[MessagePackObject]
public class PlayerRequestCmd
{
    [Key(0)] public RequestKind Kind { get; set; }
    [Key(1)] public RequestAction Action { get; set; }
    /// <summary>The other player.</summary>
    [Key(2)] public int Target { get; set; }
}