using LiteNetLib;
using StarTruckMP.Server.Entities;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;

namespace StarTruckMP.Server.Server;

/// <summary>
/// Passes speech on to the players who can hear it: the radio reaches everyone (or everyone in the sector),
/// speaking out loud only who is near. Nothing is decoded or kept. Runs on the polling thread.
/// </summary>
public partial class ServerManager
{
    private const int MaxVoiceBytes = 400;         // 20 ms of Opus is about 80
    private const double VoiceFramesPerSecond = 55, VoiceBurst = 75;
    private const float MinVoiceRange = 5f, MaxVoiceRange = 500f;
    private const float VoiceRangeMargin = 40f;    // the client fades by exact distance, this only saves traffic

    /// <summary>Clients before protocol 8 send bare Opus data, always over the radio.</summary>
    private void HandleOldVoice(Player player, byte[] raw) =>
        RelayVoice(player, new VoiceCmd { Channel = VoiceChannel.Radio, Sequence = player.OldVoiceSequence++, OpusData = raw });

    private void HandleVoice(Player player, byte[] raw) => RelayVoice(player, PacketSerializer.Deserialize<VoiceCmd>(raw));

    private void RelayVoice(Player player, VoiceCmd voice)
    {
        if (!_settings.VoiceChat || voice.OpusData is not { Length: > 0 and <= MaxVoiceBytes } || !MayTalk(player)) return;
        if (voice.Channel is not (VoiceChannel.Radio or VoiceChannel.Nearby)) return;

        var payload = new VoiceDto
        {
            NetId = player.Id, OpusData = voice.OpusData, Channel = voice.Channel, Sequence = voice.Sequence, Last = voice.Last
        }.Serialize(PacketType.Voice);

        foreach (var other in _playerContainer.SnapshotPlayers())
        {
            if (other.Id == player.Id || !other.HandshakeCompleted) continue;
            var hears = voice.Channel == VoiceChannel.Radio ? HearsRadio(player, other) : HearsNearby(player, other);
            if (hears) QueueSendToPeer(payload, other.Id, ReliableChannel, DeliveryMethod.Unreliable);
        }
    }

    /// <summary>A little more than real time is allowed, so a client can't flood the others.</summary>
    private static bool MayTalk(Player player)
    {
        var now = DateTime.UtcNow;
        var refill = (now - player.LastVoice).TotalSeconds * VoiceFramesPerSecond;
        player.LastVoice = now;
        player.VoiceBudget = Math.Min(VoiceBurst, player.VoiceBudget + refill);
        if (player.VoiceBudget < 1) return false;
        player.VoiceBudget--;
        return true;
    }

    private bool HearsRadio(Player speaker, Player listener) =>
        _settings.RadioAcrossSectors || (speaker.Sector == listener.Sector && speaker.Sector != "none");

    private bool HearsNearby(Player speaker, Player listener)
    {
        if (listener.ProtocolVersion < NetProtocol.VoiceVersion || speaker.Sector == "none" || speaker.Sector != listener.Sector) return false;
        var vehicle = VehicleOf(speaker);
        if (vehicle != -1 && vehicle == VehicleOf(listener)) return true;
        var (a, b) = (PlaceOf(speaker), PlaceOf(listener));
        float dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z, range = VoiceRange + VoiceRangeMargin;
        return dx * dx + dy * dy + dz * dz < range * range;
    }

    private float VoiceRange => Math.Clamp(_settings.VoiceRange, MinVoiceRange, MaxVoiceRange);

    /// <summary>Whose truck the player is in, or -1. A player in a menu is where their truck is.</summary>
    private static int VehicleOf(Player player) => player.Pose is { State: not PoseState.Hidden } pose ? pose.Vehicle : player.Id;

    /// <summary>Within a truck's length; good enough to decide who gets the sound.</summary>
    private Vector3 PlaceOf(Player player)
    {
        var vehicle = VehicleOf(player);
        if (vehicle == -1) return player.Pose!.Position;
        return vehicle != player.Id && _playerContainer.TryGetPlayer(vehicle, out var host) && host is not null
            ? host.TruckPosition
            : player.TruckPosition;
    }
}