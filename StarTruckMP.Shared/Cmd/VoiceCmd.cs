using MessagePack;

namespace StarTruckMP.Shared.Cmd;

public enum VoiceChannel : byte
{
    /// <summary>The CB radio: heard in every truck, however far away.</summary>
    Radio,
    /// <summary>Spoken out loud: heard by whoever is close enough (protocol 8+).</summary>
    Nearby
}

/// <summary>20 ms of speech from one player (protocol 8+, unreliable, 50 times a second while they talk).</summary>
[MessagePackObject]
public class VoiceCmd
{
    [Key(0)] public VoiceChannel Channel { get; set; }
    /// <summary>Counts up by one per frame, for each channel separately, so lost and swapped frames are noticed.</summary>
    [Key(1)] public ushort Sequence { get; set; }
    /// <summary>The player stopped talking after this frame.</summary>
    [Key(2)] public bool Last { get; set; }
    /// <summary>One Opus packet, 48 kHz mono.</summary>
    [Key(3)] public byte[] OpusData { get; set; } = [];
}