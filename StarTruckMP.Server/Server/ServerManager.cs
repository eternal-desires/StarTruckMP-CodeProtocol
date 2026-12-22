using System.Net;
using System.Net.Sockets;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using LiteNetLib;
using Microsoft.Extensions.Logging;
using StarTruckMP.Server.Controllers.Services;
using StarTruckMP.Server.Crypto;
using StarTruckMP.Server.Entities;
using StarTruckMP.Server.Server.Services;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;

namespace StarTruckMP.Server.Server;

public partial class ServerManager
{
    private const byte ReliableChannel = 0;
    private const int MaxIncomingPacketsPerTick = 256;
    private const int MaxOutgoingPacketsPerTick = 512;

    private readonly EventBasedNetListener _listener;
    private readonly NetManager _server;
    private readonly ILogger _logger;
    private readonly ServerSettings _settings;
    private readonly PlayerContainer _playerContainer;
    private readonly AuthService _authService;
    private readonly ServerKeyPair _serverKeyPair;
    private readonly ConcurrentQueue<IncomingPacketWorkItem> _incomingPackets = new();
    private readonly ConcurrentQueue<OutgoingSendWorkItem> _outgoingPackets = new();

    private readonly record struct IncomingPacketWorkItem(int PeerId, PacketType PacketType, byte[] Raw, byte Channel, DeliveryMethod DeliveryMethod);

    /// <param name="IsPlaintext">When true the payload is sent as-is (before encryption is established, or for handshake packets).</param>
    private readonly record struct OutgoingSendWorkItem(byte[] Payload, byte Channel, DeliveryMethod DeliveryMethod, int? TargetPeerId = null, int? ExceptPeerId = null, bool DisconnectTarget = false, bool IsPlaintext = false);

    public ServerManager(ILogger<ServerManager> logger, ServerSettings settings, PlayerContainer playerContainer, AuthService authService, ServerKeyPair serverKeyPair)
    {
        _listener = new EventBasedNetListener();
        _server = new NetManager(_listener);
        _logger = logger;
        _settings = settings;
        _playerContainer = playerContainer;
        _authService = authService;
        _serverKeyPair = serverKeyPair;

        _listener.ConnectionRequestEvent += ListenerOnConnectionRequestEvent;
        _listener.NetworkReceiveEvent += ListenerOnNetworkReceiveEvent;
        _listener.NetworkErrorEvent += ListenerOnNetworkErrorEvent;
        _listener.NetworkLatencyUpdateEvent += ListenerOnNetworkLatencyUpdateEvent;
        _listener.NetworkReceiveUnconnectedEvent += ListenerOnNetworkReceiveUnconnectedEvent;
        _listener.PeerConnectedEvent += ListenerOnPeerConnectedEvent;
        _listener.PeerAddressChangedEvent += ListenerOnPeerAddressChangedEvent;
        _listener.PeerDisconnectedEvent += ListenerOnPeerDisconnectedEvent;
        _listener.DeliveryEvent += ListenerOnDeliveryEvent;
    }

    #region Net Events

    #region Network

    private void ListenerOnNetworkReceiveUnconnectedEvent(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("Received unconnected message from {EndPoint}, type: {MessageType}", remoteEndPoint, messageType);
    }

    private void ListenerOnNetworkLatencyUpdateEvent(NetPeer peer, int latency) { }

    private void ListenerOnNetworkErrorEvent(IPEndPoint endPoint, SocketError socketError)
    {
        if (_logger.IsEnabled(LogLevel.Error))
            _logger.LogError("Network error from {EndPoint}, socket error: {SocketError}", endPoint, socketError);
    }

    private void ListenerOnNetworkReceiveEvent(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
    {
        try
        {
            var firstByte = reader.GetByte();
            var packetType = (PacketType)firstByte;

            // Encrypted payload: decrypt before enqueuing
            if (packetType == PacketType.EncryptedPayload)
            {
                if (!_playerContainer.TryGetPlayer(peer.Id, out var player) || player?.Cipher is null)
                {
                    if (_logger.IsEnabled(LogLevel.Warning))
                        _logger.LogWarning("Received EncryptedPayload from peer {PeerId} before cipher is ready — dropping.", peer.Id);
                    return;
                }

                var encryptedFrame = reader.GetRemainingBytes();
                byte[] plaintext;
                try
                {
                    plaintext = player.Cipher.Decrypt(encryptedFrame);
                }
                catch (CryptographicException ex)
                {
                    if (_logger.IsEnabled(LogLevel.Warning))
                        _logger.LogWarning("Decryption failed for peer {PeerId}: {Message}", peer.Id, ex.Message);
                    return;
                }

                // plaintext = [1-byte real PacketType][body...]
                if (plaintext.Length < 1) return;
                var realPacketType = (PacketType)plaintext[0];
                var body = plaintext[1..];
                _incomingPackets.Enqueue(new IncomingPacketWorkItem(peer.Id, realPacketType, body, channel, deliveryMethod));
                return;
            }

            // Plaintext path (only ProtocolHello and connection-level packets before cipher is ready)
            var raw = reader.GetRemainingBytes();
            _incomingPackets.Enqueue(new IncomingPacketWorkItem(peer.Id, packetType, raw, channel, deliveryMethod));
        }
        finally
        {
            reader.Recycle();
        }
    }

    #endregion

    #region Peer

    private void ListenerOnPeerDisconnectedEvent(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Peer {PeerId} disconnected from {EndPoint}, reason: {Reason}", peer.Id, peer.Address, disconnectInfo.Reason);

        _playerContainer.RemovePlayer(peer.Id, out var removedPlayer);
        removedPlayer?.Cipher?.Dispose();

        if (removedPlayer is not { HandshakeCompleted: true })
            return;

        EndInteractions(removedPlayer);
        var payload = new PlayerDisconnectedDto { NetId = peer.Id };
        QueueSendReliableToAllExcept(payload.Serialize(PacketType.PlayerDisconnected), peer.Id);
        SendSystemChat($"{removedPlayer.Name} left", peer.Id);
    }

    private void ListenerOnPeerAddressChangedEvent(NetPeer peer, IPEndPoint previousAddress)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("Peer {PeerId} changed address from {PreviousAddress} to {CurrentAddress}", peer.Id, previousAddress, peer.Address);
    }

    private void ListenerOnPeerConnectedEvent(NetPeer peer)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Peer {PeerId} connected from {EndPoint}", peer.Id, peer.Address);

        _playerContainer.RegisterPlayer(peer.Id);
    }

    #endregion

    #region Other

    private void ListenerOnDeliveryEvent(NetPeer peer, object userData)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("Delivered data to peer {PeerId}", peer.Id);
    }

    private void ListenerOnConnectionRequestEvent(ConnectionRequest request)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Connection request from {EndPoint}", request.RemoteEndPoint);

        var raw = request.Data.GetRemainingBytesSpan();
        if (!PacketSerializer.TrySplitPacket<ProtocolAuthenticateCmd>(raw, out var packetType, out var authenticate))
        {
            request.RejectForce();
            _logger.LogWarning("Rejected connection from {EndPoint} due to invalid initial packet!", request.RemoteEndPoint);
            return;
        }

        if (packetType != PacketType.ProtocolAuthenticate ||
            !_authService.IsTokenValid(authenticate.Token))
        {
            request.Reject();
            _logger.LogWarning("Rejected connection from {EndPoint} due to invalid token: {token}.", request.RemoteEndPoint, authenticate.Token);
            return;
        }

        var peer = request.Accept();

        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("Accepted connection, peer {peerId}", peer.Id);
    }

    #endregion

    #endregion

    public void Start()
    {
        _server.Start(_settings.Port);
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Server started on port {Port}", _settings.Port);
    }

    public void Polling()
    {
        _server.PollEvents();
        ProcessIncomingQueue();
        CheckRulesFile();
        ProcessOutgoingQueue();
    }

    #region Rules

    private const string SettingsFile = "server.json";
    private static readonly TimeSpan RulesCheckInterval = TimeSpan.FromSeconds(1);
    private DateTime _nextRulesCheck = DateTime.MinValue;
    private DateTime _settingsFileTime = DateTime.MinValue;

    /// <summary>
    /// Applies changes to the gameplay rules in server.json while the server runs: the in-game host
    /// menu writes them there, and so can the owner of a dedicated server. Other settings still need a restart.
    /// </summary>
    private void CheckRulesFile()
    {
        var now = DateTime.UtcNow;
        if (now < _nextRulesCheck) return;
        _nextRulesCheck = now + RulesCheckInterval;

        ServerSettings? edited;
        DateTime fileTime;
        try
        {
            fileTime = File.GetLastWriteTimeUtc(SettingsFile);
            if (fileTime == _settingsFileTime || !File.Exists(SettingsFile)) return;
            edited = JsonSerializer.Deserialize<ServerSettings>(File.ReadAllText(SettingsFile), App.JsonOptionsRead);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return; // being written right now, try again on the next check
        }
        catch (JsonException ex)
        {
            // Half-written or a typo: keep the current rules and look again when the file changes.
            _settingsFileTime = File.GetLastWriteTimeUtc(SettingsFile);
            _logger.LogWarning("server.json can't be read, keeping the current rules: {Message}", ex.Message);
            return;
        }

        _settingsFileTime = fileTime;
        if (edited is null) return;

        var notices = new List<string>();
        if (edited.Collisions != _settings.Collisions)
            notices.Add($"Truck collisions are now {(edited.Collisions ? "on" : "off")}");
        if (edited.GhostMode != _settings.GhostMode)
            notices.Add($"Ghost mode at cargo zones and bays is now {(edited.GhostMode ? "on" : "off")}");
        if (edited.VoiceChat != _settings.VoiceChat)
            notices.Add($"Voice chat is now {(edited.VoiceChat ? "on" : "off")}");
        if (edited.RadioAcrossSectors != _settings.RadioAcrossSectors)
            notices.Add($"The CB radio now reaches {(edited.RadioAcrossSectors ? "every sector" : "only the sector you are in")}");
        if (edited.VoiceRange != _settings.VoiceRange)
            notices.Add($"Talking nearby now carries {edited.VoiceRange:0} m");
        if (notices.Count == 0) return;

        _settings.Collisions = edited.Collisions;
        _settings.GhostMode = edited.GhostMode;
        _settings.VoiceChat = edited.VoiceChat;
        _settings.RadioAcrossSectors = edited.RadioAcrossSectors;
        _settings.VoiceRange = edited.VoiceRange;
        foreach (var player in _playerContainer.SnapshotPlayers())
            if (player.HandshakeCompleted) SendRules(player);
        foreach (var notice in notices)
        {
            _logger.LogInformation("{Notice}", notice);
            SendSystemChat(notice, -1);
        }
    }

    private void SendRules(Player player)
    {
        if (player.ProtocolVersion < NetProtocol.ServerRulesVersion) return;
        var rules = new ServerRulesDto
        {
            Collisions = _settings.Collisions, GhostMode = _settings.GhostMode,
            VoiceChat = _settings.VoiceChat, RadioAcrossSectors = _settings.RadioAcrossSectors, VoiceRange = VoiceRange
        };
        QueueSendToPeer(rules.Serialize(PacketType.ServerRules), player.Id, ReliableChannel, DeliveryMethod.ReliableOrdered);
    }

    #endregion

    public void Stop()
    {
        ClearQueues();
        _server.Stop();
    }

    private void ProcessIncomingQueue()
    {
        var processed = 0;
        while (processed < MaxIncomingPacketsPerTick && _incomingPackets.TryDequeue(out var packet))
        {
            ProcessIncomingPacket(packet);
            processed++;
        }
    }

    private void ProcessIncomingPacket(IncomingPacketWorkItem packet)
    {
        var player = GetKnownPlayerOrNull(packet.PeerId, packet.PacketType);
        if (player is null)
            return;

        if (packet.PacketType == PacketType.ProtocolHello)
        {
            HandleProtocolHello(packet.PeerId, player, packet.Raw);
            return;
        }

        if (!player.HandshakeCompleted)
        {
            _logger.LogWarning("Ignoring packet {PacketType} from peer {PeerId} before protocol handshake", packet.PacketType, packet.PeerId);
            return;
        }

        switch (packet.PacketType)
        {
            case PacketType.UpdatePosition:
                HandleUpdatePosition(packet.PeerId, player, packet.Raw, packet.Channel, packet.DeliveryMethod);
                break;
            case PacketType.VoiceFrame:
                HandleVoice(player, packet.Raw);
                break;
            case PacketType.Voice:
                HandleOldVoice(player, packet.Raw);
                break;
            case PacketType.UpdateSector:
                HandleUpdateSector(packet.PeerId, player, packet.Raw);
                break;
            case PacketType.UpdateLivery:
                HandleUpdateLivery(packet.PeerId, player, packet.Raw);
                break;
            case PacketType.UpdateTrailer:
                HandleUpdateTrailer(packet.PeerId, player, packet.Raw);
                break;
            case PacketType.Chat:
                HandleChat(packet.PeerId, player, packet.Raw);
                break;
            case PacketType.PlayerPose:
                HandlePlayerPose(player, packet.Raw);
                break;
            case PacketType.PlayerRequest:
                HandlePlayerRequest(player, packet.Raw);
                break;
            case PacketType.SharedItem:
                HandleSharedItem(player, packet.Raw);
                break;
            case PacketType.TowPosition:
                HandleTowPosition(player, packet.Raw);
                break;
            default:
                _logger.LogWarning("Unhandled packet type {PacketType} from peer {PeerId}", packet.PacketType, packet.PeerId);
                break;
        }
    }

    private void ProcessOutgoingQueue()
    {
        var processed = 0;
        while (processed < MaxOutgoingPacketsPerTick && _outgoingPackets.TryDequeue(out var send))
        {
            if (send.TargetPeerId.HasValue)
            {
                var targetPeer = _server.GetPeerById(send.TargetPeerId.Value);
                if (targetPeer is not null)
                {
                    var wirePayload = send.IsPlaintext
                        ? send.Payload
                        : TryEncryptForPeer(send.TargetPeerId.Value, send.Payload);

                    if (wirePayload is not null)
                        targetPeer.Send(wirePayload, send.DeliveryMethod);

                    if (send.DisconnectTarget)
                        targetPeer.Disconnect();
                }

                processed++;
                continue;
            }

            // Broadcast-except: iterate known players and encrypt individually.
            var knownPlayers = _playerContainer.SnapshotPlayers();
            foreach (var knownPlayer in knownPlayers)
            {
                if (send.ExceptPeerId.HasValue && knownPlayer.Id == send.ExceptPeerId.Value)
                    continue;

                var peer = _server.GetPeerById(knownPlayer.Id);
                if (peer is null) continue;

                var wirePayload = send.IsPlaintext
                    ? send.Payload
                    : TryEncryptForPeer(knownPlayer.Id, send.Payload);

                if (wirePayload is not null)
                    peer.Send(wirePayload, send.DeliveryMethod);
            }

            processed++;
        }
    }

    /// <summary>
    /// Wraps <paramref name="plainPayload"/> in an EncryptedPayload frame for the given peer.
    /// Returns null if the peer has no cipher yet (skips sending silently).
    /// </summary>
    private byte[]? TryEncryptForPeer(int peerId, byte[] plainPayload)
    {
        if (!_playerContainer.TryGetPlayer(peerId, out var player) || player?.Cipher is null)
            return null;

        var encrypted = player.Cipher.Encrypt(plainPayload);

        // Frame: [1-byte PacketType.EncryptedPayload][encrypted frame]
        var frame = new byte[1 + encrypted.Length];
        frame[0] = (byte)PacketType.EncryptedPayload;
        encrypted.CopyTo(frame, 1);
        return frame;
    }

    private void ClearQueues()
    {
        while (_incomingPackets.TryDequeue(out _)) { }
        while (_outgoingPackets.TryDequeue(out _)) { }
    }

    private static PlayerSnapshotDto ToSnapshot(Player player)
    {
        return new PlayerSnapshotDto
        {
            NetId = player.Id,
            Name = player.Name,
            Sector = player.Sector,
            Livery = player.Livery,
            Exterior = player.Exterior,
            Player = new TransformDto
            {
                Position = player.PlayerPosition,
                Rotation = player.PlayerRotation,
                Velocity = player.PlayerVelocity,
                AngVel = player.PlayerAngVel
            },
            Truck = new TransformDto
            {
                Position = player.TruckPosition,
                Rotation = player.TruckRotation,
                Velocity = player.TruckVelocity,
                AngVel = player.TruckAngVel
            },
            TrailerLivery = player.TrailerLivery,
            TrailersCount = player.TrailerCount,
            TrailerCargoTypeId = player.TrailerCargoTypeId,
            Containers = player.Containers,
            ProtocolVersion = player.ProtocolVersion
        };
    }

    private void HandleProtocolHello(int peerId, Player player, byte[] raw)
    {
        var hello = PacketSerializer.Deserialize<ProtocolHelloCmd>(raw);
        if (!IsVersionSupported(hello.ProtocolVersion))
        {
            var mismatch = new ProtocolMismatchDto
            {
                ClientVersion = hello.ProtocolVersion,
                MinSupportedVersion = NetProtocol.MinSupportedVersion,
                ServerVersion = NetProtocol.CurrentVersion
            };

            // ProtocolMismatch is sent before the cipher exists — always plaintext.
            QueueSendToPeer(mismatch.Serialize(PacketType.ProtocolMismatch), peerId, ReliableChannel, DeliveryMethod.ReliableOrdered, disconnectAfterSend: true, plaintext: true);
            return;
        }

        if (player.HandshakeCompleted)
            return;

        // ECDH key exchange
        if (hello.ClientPublicKey is not { Length: > 0 })
        {
            _logger.LogWarning("Peer {PeerId} sent ProtocolHello without a ClientPublicKey — rejecting.", peerId);
            _server.GetPeerById(peerId)?.Disconnect();
            return;
        }

        try
        {
            var sessionKey = _serverKeyPair.DeriveSessionKey(hello.ClientPublicKey);
            player.Cipher = new SessionCipher(sessionKey, hello.ProtocolVersion >= NetProtocol.NonceDirectionVersion);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("ECDH key derivation failed for peer {PeerId}: {Message}", peerId, ex.Message);
            _server.GetPeerById(peerId)?.Disconnect();
            return;
        }

        if (_playerContainer.SnapshotPlayers().Count(x => x.HandshakeCompleted) >= _settings.MaxPlayers)
        {
            _logger.LogWarning("Server full ({MaxPlayers} players), rejecting peer {PeerId}.", _settings.MaxPlayers, peerId);
            _server.GetPeerById(peerId)?.Disconnect();
            return;
        }

        player.HandshakeCompleted = true;
        player.ProtocolVersion = hello.ProtocolVersion;
        player.Name = SanitizeName(hello.Name, peerId);
        _logger.LogInformation("Peer {PeerId} joined as '{Name}'", peerId, player.Name);

        // ProtocolWelcome is sent in plaintext - the client will use its own local key derivation.
        // From this point on all other packets are encrypted.
        var welcome = new ProtocolWelcomeDto
        {
            NetId = peerId,
            ProtocolVersion = NetProtocol.CurrentVersion
        };
        QueueSendToPeer(welcome.Serialize(PacketType.ProtocolWelcome), peerId, ReliableChannel, DeliveryMethod.ReliableOrdered, plaintext: true);
        SendRules(player); // before the players, so their trucks are created with the right rules

        var existingPlayers = _playerContainer
            .SnapshotPlayers()
            .Where(x => x.Id != peerId && x.HandshakeCompleted)
            .Select(ToSnapshot)
            .ToArray();

        var sync = new SyncPlayersDto { Players = existingPlayers };
        QueueSendToPeer(sync.Serialize(PacketType.SyncPlayers), peerId, ReliableChannel, DeliveryMethod.ReliableOrdered);

        var connectedPayload = ToSnapshot(player);
        QueueSendReliableToAllExcept(connectedPayload.Serialize(PacketType.PlayerConnected), peerId);
        SendSystemChat($"{player.Name} joined", peerId);
    }

    private static string SanitizeName(string? name, int peerId)
    {
        var clean = new string((name ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length > 32) clean = clean[..32];
        return clean.Length == 0 ? $"Trucker {peerId}" : clean;
    }

    private static bool IsVersionSupported(ushort version)
    {
        return version >= NetProtocol.MinSupportedVersion && version <= NetProtocol.CurrentVersion;
    }

    private Player? GetKnownPlayerOrNull(int peerId, PacketType packetType)
    {
        if (_playerContainer.TryGetPlayer(peerId, out var player) && player is not null)
            return player;

        _logger.LogWarning("Ignoring packet {PacketType} from unknown peer {PeerId}", packetType, peerId);
        return null;
    }

    private void HandleUpdatePosition(int peerId, Player player, byte[] raw, byte channel, DeliveryMethod deliveryMethod)
    {
        var positionData = PacketSerializer.Deserialize<UpdatePositionCmd>(raw);

        if (positionData.IsTruck)
        {
            player.TruckPosition = positionData.Position;
            player.TruckRotation = positionData.Rotation;
            player.TruckVelocity = positionData.Velocity;
            player.TruckAngVel = positionData.AngVel;

            if (positionData.InSeat)
            {
                player.PlayerPosition = positionData.Position;
                player.PlayerRotation = positionData.Rotation;
                player.PlayerVelocity = positionData.Velocity;
                player.PlayerAngVel = positionData.AngVel;
            }
        }
        else
        {
            player.PlayerPosition = positionData.Position;
            player.PlayerRotation = positionData.Rotation;
            player.PlayerVelocity = positionData.Velocity;
            player.PlayerAngVel = positionData.AngVel;
        }

        var updateData = new UpdatePositionDto
        {
            NetId = peerId,
            Position = positionData.Position,
            Rotation = positionData.Rotation,
            Velocity = positionData.Velocity,
            AngVel = positionData.AngVel,
            IsTruck = positionData.IsTruck,
            InSeat = positionData.InSeat,
            Time = positionData.Time
        };

        QueueSendToAllExcept(updateData.Serialize(PacketType.UpdatePosition), peerId, channel, deliveryMethod);
    }

    private void HandleUpdateSector(int peerId, Player player, byte[] raw)
    {
        var sectorData = PacketSerializer.Deserialize<UpdateSectorCmd>(raw);
        EndInteractions(player); // before the change, so the ones left behind still hear about it
        player.Sector = string.IsNullOrWhiteSpace(sectorData.Sector) ? "none" : sectorData.Sector;
        player.Pose = null; // coordinates of the old sector

        var update = new UpdateSectorDto { NetId = peerId, Sector = player.Sector };
        QueueSendReliableToAllExcept(update.Serialize(PacketType.UpdateSector), peerId);
        SendSectorItems(player);

        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("Peer {peerId} updated sector to '{sector}'", peerId, sectorData.Sector);
    }

    private void HandleUpdateLivery(int peerId, Player player, byte[] raw)
    {
        var liveryData = PacketSerializer.Deserialize<UpdateLiveryCmd>(raw);
        player.Livery = Clip(liveryData.Livery, 64);
        player.Exterior = SanitizeExterior(liveryData.Exterior);
        if (player.Exterior.LiveryId.Length == 0) player.Exterior.LiveryId = player.Livery;

        var update = new UpdateLiveryDto { NetId = peerId, Livery = player.Livery, Exterior = player.Exterior };
        QueueSendReliableToAllExcept(update.Serialize(PacketType.UpdateLivery), peerId);

        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("Peer {peerId} updated livery to '{livery}'", peerId, liveryData.Livery);
    }

    private void HandleUpdateTrailer(int packetPeerId, Player player, byte[] packetRaw)
    {
        var trailerData = PacketSerializer.Deserialize<UpdateTrailerCmd>(packetRaw);
        player.TrailerCount = trailerData.TrailerCount;
        player.TrailerLivery = trailerData.LiveryId;
        player.TrailerCargoTypeId = trailerData.CargoTypeId;
        player.Containers = (trailerData.Containers ?? []).Take(16).ToArray();

        var update = new UpdateTrailerDto
        {
            NetId = packetPeerId,
            TrailerCount = trailerData.TrailerCount,
            LiveryId = trailerData.LiveryId,
            CargoTypeId = trailerData.CargoTypeId,
            Containers = player.Containers
        };
        QueueSendReliableToAllExcept(update.Serialize(PacketType.UpdateTrailer), packetPeerId);

        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("Peer {peerId} updated trailer, count {count} with livery {livery}", packetPeerId, trailerData.TrailerCount, trailerData.LiveryId);
    }

    private const int MaxChatLength = 200;
    private const int ChatBurst = 5;
    private static readonly TimeSpan ChatWindow = TimeSpan.FromSeconds(5);

    private void HandleChat(int peerId, Player player, byte[] raw)
    {
        var chat = PacketSerializer.Deserialize<ChatCmd>(raw);
        var text = new string((chat.Text ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (text.Length == 0) return;
        if (text.Length > MaxChatLength) text = text[..MaxChatLength];

        // At most ChatBurst messages per ChatWindow; the sender is told instead of the message being lost silently.
        var now = DateTime.UtcNow;
        while (player.ChatTimes.Count > 0 && now - player.ChatTimes.Peek() > ChatWindow) player.ChatTimes.Dequeue();
        if (player.ChatTimes.Count >= ChatBurst)
        {
            var slowDown = new ChatDto { Text = "You're sending messages too fast.", System = true };
            QueueSendToPeer(slowDown.Serialize(PacketType.Chat), peerId, ReliableChannel, DeliveryMethod.ReliableOrdered);
            return;
        }
        player.ChatTimes.Enqueue(now);

        _logger.LogInformation("[Chat] {Name}: {Text}", player.Name, text);
        // Echoed to the sender too, so everyone sees the same order.
        var dto = new ChatDto { NetId = peerId, Name = player.Name, Text = text };
        QueueSendToAllExcept(dto.Serialize(PacketType.Chat), -1, ReliableChannel, DeliveryMethod.ReliableOrdered);
    }

    private void SendSystemChat(string text, int exceptPeerId)
    {
        var dto = new ChatDto { Text = text, System = true };
        QueueSendToAllExcept(dto.Serialize(PacketType.Chat), exceptPeerId, ReliableChannel, DeliveryMethod.ReliableOrdered);
    }

    private static string Clip(string? value, int max)
    {
        var clean = new string((value ?? string.Empty).Where(c => !char.IsControl(c)).ToArray());
        return clean.Length > max ? clean[..max] : clean;
    }

    private static ExteriorDto SanitizeExterior(ExteriorDto? e)
    {
        e ??= new ExteriorDto();
        return new ExteriorDto
        {
            LiveryId = Clip(e.LiveryId, 64),
            Material = Clip(e.Material, 64),
            Colors = (e.Colors ?? []).Take(16).ToArray(),
            HoodOrnament = Clip(e.HoodOrnament, 64),
            HoodGrill = Clip(e.HoodGrill, 64),
            Exhausts = Clip(e.Exhausts, 64),
            HoodSensors = Clip(e.HoodSensors, 64),
            LicensePlate = Clip(e.LicensePlate, 64),
            LicensePlateLabel = Clip(e.LicensePlateLabel, 32),
            WindscreenDecal = Clip(e.WindscreenDecal, 64),
            SpaceSuit = Clip(e.SpaceSuit, 64)
        };
    }

    private void QueueSendReliableToAllExcept(byte[] payload, int exceptPeerId)
    {
        QueueSendToAllExcept(payload, exceptPeerId, ReliableChannel, DeliveryMethod.ReliableOrdered);
    }

    private void QueueSendToPeer(byte[] payload, int targetPeerId, byte channel, DeliveryMethod deliveryMethod, bool disconnectAfterSend = false, bool plaintext = false)
    {
        _outgoingPackets.Enqueue(new OutgoingSendWorkItem(payload, channel, deliveryMethod, TargetPeerId: targetPeerId, DisconnectTarget: disconnectAfterSend, IsPlaintext: plaintext));
    }

    private void QueueSendToAllExcept(byte[] payload, int exceptPeerId, byte channel, DeliveryMethod deliveryMethod)
    {
        _outgoingPackets.Enqueue(new OutgoingSendWorkItem(payload, channel, deliveryMethod, ExceptPeerId: exceptPeerId));
    }
}