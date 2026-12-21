using System;
using MessagePack;

namespace StarTruckMP.Shared.Cmd;

[MessagePackObject(true)]
public class ProtocolHelloCmd
{
    public ushort ProtocolVersion { get; set; } = NetProtocol.CurrentVersion;

    /// <summary>
    /// 32-byte X25519 ephemeral public key of the client.
    /// Sent in clear during the handshake so the server can derive the shared session key.
    /// </summary>
    public byte[] ClientPublicKey { get; set; } = Array.Empty<byte>();

    /// <summary>Name shown to other players (the Steam name by default).</summary>
    public string Name { get; set; } = string.Empty;
}

