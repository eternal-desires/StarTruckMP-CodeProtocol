namespace StarTruckMP.Shared;

public static class NetProtocol
{
    // 3: positions are sent in floating-origin world space instead of scene space,
    //    and position packets carry the sender's sample time.
    // 4: player names, and per-trailer cargo (type, livery, damage).
    // 5: text chat, and the full truck exterior (paint colours, finish, parts, licence plate).
    public const ushort MinSupportedVersion = 5;
    public const ushort CurrentVersion = 5;
}

