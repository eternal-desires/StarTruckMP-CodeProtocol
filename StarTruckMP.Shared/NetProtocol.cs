namespace StarTruckMP.Shared;

public static class NetProtocol
{
    // 3: positions are sent in floating-origin world space instead of scene space,
    //    and position packets carry the sender's sample time.
    // 4: player names, and per-trailer cargo (type, livery, damage).
    // 5: text chat, and the full truck exterior (paint colours, finish, parts, licence plate).
    // 6: the server sends its rules (truck collisions, ghost mode). Protocol 5 clients can still join;
    //    they are not sent the rules and keep driving through other trucks.
    // 7: animated characters (poses), boarding and towing requests, and shared loose items. Older clients can
    //    still join; the server doesn't send them any of this and they keep getting the old suit positions.
    // 8: voice over the radio and to players nearby, with numbered frames; each direction of the encryption
    //    has its own nonces. Older clients can still join and use the radio.
    public const ushort MinSupportedVersion = 5;
    public const ushort CurrentVersion = 8;

    /// <summary>First version that understands <see cref="PacketType.ServerRules"/>.</summary>
    public const ushort ServerRulesVersion = 6;

    /// <summary>First version that understands poses, player requests, shared items and tow positions.</summary>
    public const ushort InteractionVersion = 7;

    /// <summary>First version that sends <see cref="PacketType.VoiceFrame"/> and hears players nearby.</summary>
    public const ushort VoiceVersion = 8;

    /// <summary>First version whose nonces say which way a packet goes (see SessionCipher).</summary>
    public const ushort NonceDirectionVersion = 8;
}

