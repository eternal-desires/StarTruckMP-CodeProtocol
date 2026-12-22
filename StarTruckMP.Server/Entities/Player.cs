using StarTruckMP.Server.Crypto;

namespace StarTruckMP.Server.Entities;

/// <summary>
/// This contains the player information, it shouldn't be constructed.
/// </summary>
public class Player(int id)
{
    public int Id { get; set; } = id;
    public bool HandshakeCompleted { get; set; }
    public ushort ProtocolVersion { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Sector { get; set; } = "none";
    public string Livery { get; set; } = string.Empty;
    public StarTruckMP.Shared.Dto.ExteriorDto Exterior { get; set; } = new();

    /// <summary>When this player's recent chat messages were sent, for rate limiting.</summary>
    public Queue<DateTime> ChatTimes { get; } = new();

    /// <summary>
    /// Per-player ChaCha20-Poly1305 session cipher, available after the ECDH handshake.
    /// </summary>
    public SessionCipher? Cipher { get; set; }

    /// <summary>True when the network handshake and key exchange are both complete.</summary>
    public bool EncryptionReady => Cipher is not null && HandshakeCompleted;

    public StarTruckMP.Shared.Vector3 PlayerPosition { get; set; }
    public StarTruckMP.Shared.Quaternion PlayerRotation { get; set; }
    public StarTruckMP.Shared.Vector3 PlayerVelocity { get; set; }
    public StarTruckMP.Shared.Vector3 PlayerAngVel { get; set; }

    public StarTruckMP.Shared.Vector3 TruckPosition { get; set; }
    public StarTruckMP.Shared.Quaternion TruckRotation { get; set; }
    public StarTruckMP.Shared.Vector3 TruckVelocity { get; set; }
    public StarTruckMP.Shared.Vector3 TruckAngVel { get; set; }
    
    public int TrailerCount { get; set; }
    public string TrailerLivery { get; set; } = string.Empty;
    public string TrailerCargoTypeId { get; set; } = string.Empty;
    public StarTruckMP.Shared.Dto.ContainerDto[] Containers { get; set; } = [];

    /// <summary>Whose truck this player is aboard, or -1.</summary>
    public int Visiting { get; set; } = -1;
    /// <summary>Whose truck this player's truck is pulling, or -1.</summary>
    public int Towing { get; set; } = -1;
    /// <summary>Whose truck is pulling this player's truck, or -1.</summary>
    public int TowedBy { get; set; } = -1;
    /// <summary>When this player last asked somebody something, for rate limiting.</summary>
    public DateTime LastAsk { get; set; }

    /// <summary>What their character did last, or null while that isn't known.</summary>
    public StarTruckMP.Shared.Cmd.PlayerPoseCmd? Pose { get; set; }

    /// <summary>Speech they may still send right now, in frames, and when that was last counted.</summary>
    public double VoiceBudget { get; set; }
    public DateTime LastVoice { get; set; }
    /// <summary>Numbers the frames of clients that don't do it themselves.</summary>
    public ushort OldVoiceSequence { get; set; }
}