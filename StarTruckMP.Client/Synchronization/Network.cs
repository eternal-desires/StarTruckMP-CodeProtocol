using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Crypto;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;

namespace StarTruckMP.Client.Synchronization;

public class Network
{
    public static event Action<int> OnConnected;
    public static event Action OnDisconnected;
    public static event Action<UpdatePositionDto> OnPlayerPositionUpdate;
    public static event Action<UpdateLiveryDto> OnTruckLiveryUpdate;
    public static event Action<UpdateSectorDto> OnPlayerSectorUpdate;
    public static event Action<int> OnPlayerDisconnected;
    public static event Action<UpdateTrailerDto> OnTrailerUpdate;
    public static event Action<VoiceDto> OnVoiceReceived;
    /// <summary>Who a player is and which protocol their mod speaks, from the server's player snapshot.</summary>
    public static event Action<PlayerSnapshotDto> OnPlayerInfo;
    public static event Action<PlayerPoseDto> OnPlayerPose;
    public static event Action<PlayerRequestDto> OnPlayerRequest;
    public static event Action<SharedItemDto> OnSharedItem;
    public static event Action<TowPositionDto> OnTowPosition;
    /// <summary>A chat line from a player or the server (network thread).</summary>
    public static event Action<ChatDto> OnChat;

    private static bool _lastDisconnectWasRejection;
    private static NetManager _client;
    private static NetPeer _server;
    private static bool _handshakeCompleted = false;
    private static int _netId = -1;

    // ── Encryption ────────────────────────────────────────────────────────────
    /// <summary>Ephemeral ECDH key pair generated before connecting. Disposed after session key derivation.</summary>
    private static ECDiffieHellman? _ephemeralKey;
    /// <summary>ChaCha20-Poly1305 session cipher, ready after <see cref="HandleWelcome"/>.</summary>
    private static SessionCipher? _sessionCipher;

    public static int NetId => _netId;
    /// <summary>Round-trip time to the server in milliseconds, or -1 when not connected.</summary>
    public static int Ping => IsConnected ? _server.Ping : -1;
    public static bool IsConnected => _handshakeCompleted && _server != null &&
                                      (_server.ConnectionState & ConnectionState.Connected) != 0;

    private const int PollIntervalMs = 5;
    private const int ReconnectDelayMs = 5000;
    
    /// <summary>
    /// This should only run once, on plugin startup. The connection itself is made when the player
    /// joins a server from the menu (see <see cref="MultiplayerSession"/>) and is in a loaded save.
    /// </summary>
    public static void SetupConnection()
    {
        Plugin.StartAttachedThread(Polling);
    }

    public static void SendServerMessage<T>(T data, PacketType packetType)
    {
        try
        {
            var deliveryMethod = packetType switch
            {
                PacketType.UpdatePosition => DeliveryMethod.Unreliable,
                PacketType.PlayerPose     => DeliveryMethod.Unreliable,
                PacketType.TowPosition    => DeliveryMethod.Unreliable,
                PacketType.ProtocolHello  => DeliveryMethod.ReliableOrdered,
                PacketType.Chat           => DeliveryMethod.ReliableOrdered,
                PacketType.PlayerRequest  => DeliveryMethod.ReliableOrdered,
                PacketType.SharedItem     => DeliveryMethod.ReliableOrdered,
                _                         => DeliveryMethod.ReliableSequenced
            };

            // ProtocolHello is sent before the cipher exists - always plaintext.
            if (_server == null) return;
            var serialized = data.Serialize(packetType);
            _server.Send(packetType == PacketType.ProtocolHello || _sessionCipher is null
                ? serialized
                : BuildEncryptedPacket(serialized), deliveryMethod);

            if (packetType is not (PacketType.UpdatePosition or PacketType.PlayerPose or PacketType.TowPosition or PacketType.SharedItem))
                App.Log.LogInfo($"Packet:{packetType} out {serialized.Length} bytes");
        }
        catch (Exception e)
        {
            App.Log.LogError("Failed to send message to server:");
            App.Log.LogError(e);
        }
    }

    /// <summary>Do not use this for normal messages.</summary>
    public static void SendOpusFrame(byte[] opusFrame)
    {
        if (_sessionCipher is null || !IsConnected)
        {
            // Cipher not ready yet - drop the frame; it will be missed but that's acceptable.
            return;
        }

        // Build plaintext: [1-byte PacketType][opus bytes]
        var plain = new byte[1 + opusFrame.Length];
        plain[0] = (byte)PacketType.Voice;
        opusFrame.CopyTo(plain, 1);

        _server.Send(BuildEncryptedPacket(plain), DeliveryMethod.Unreliable);
    }

    /// <summary>
    /// Wraps <paramref name="serializedPacket"/> (which already contains the 1-byte PacketType header)
    /// in an EncryptedPayload frame using the current session cipher.
    /// </summary>
    private static byte[] BuildEncryptedPacket(byte[] serializedPacket)
    {
        var encrypted = _sessionCipher!.Encrypt(serializedPacket);
        var frame = new byte[1 + encrypted.Length];
        frame[0] = (byte)PacketType.EncryptedPayload;
        encrypted.CopyTo(frame, 1);
        return frame;
    }

    private static void Polling()
    {
        // Runs for the whole game session. It connects while the player wants to be on a server and
        // is in a loaded save, reconnects after drops (e.g. a server restart), and disconnects when
        // the player leaves, switches servers or quits to the main menu.
        while (true)
        {
            try
            {
                PollOnce();
            }
            catch (Exception e)
            {
                App.Log.LogError("Network loop error:");
                App.Log.LogError(e);
                Thread.Sleep(1000);
            }
        }
    }

    private static void PollOnce()
    {
        if (!MultiplayerSession.WantsConnection || string.IsNullOrEmpty(PlayerState.Token))
        {
            Thread.Sleep(100);
            return;
        }

        if (!GameEventsComponent.InWorld)
        {
            MultiplayerSession.SetState(SessionState.WaitingForWorld, $"Signed in to {MultiplayerSession.ServerLabel}. Load a save to join.");
            Thread.Sleep(200);
            return;
        }

        var generation = MultiplayerSession.Generation;
        MultiplayerSession.SetState(SessionState.Connecting, $"Connecting to {MultiplayerSession.ServerLabel}...");
        if (!Connect())
        {
            MultiplayerSession.SetState(SessionState.Connecting, $"Can't reach {MultiplayerSession.ServerLabel}, retrying...");
            SleepUnlessCancelled(ReconnectDelayMs, generation);
            return;
        }

        var connectStarted = DateTime.UtcNow;
        while (_server.ConnectionState != ConnectionState.Disconnected)
        {
            _client.PollEvents();
            Thread.Sleep(PollIntervalMs);

            if (MultiplayerSession.Generation != generation || !GameEventsComponent.InWorld)
            {
                // Left the server, switched servers, or went back to the main menu.
                _server.Disconnect();
                break;
            }

            // LiteNetLib gives up after its own timeout; a handshake that never completes is treated the same way.
            if (!_handshakeCompleted && (DateTime.UtcNow - connectStarted).TotalSeconds > 15)
            {
                App.Log.LogWarning("Handshake timed out, reconnecting.");
                _server.Disconnect();
            }
        }
        _client.PollEvents(); // deliver the disconnect event
        _client.Stop();

        if (MultiplayerSession.Generation != generation)
            return; // the player asked for this, nothing to retry

        if (!GameEventsComponent.InWorld)
            return; // reconnects once a save is loaded again

        if (_lastDisconnectWasRejection)
        {
            // Token no longer valid (server restarted or session expired): authenticate again.
            _lastDisconnectWasRejection = false;
            PlayerState.Token = "";
            PlayerState.ServerPublicKey = null;
            MultiplayerSession.SetState(SessionState.Authenticating, $"Signing in to {MultiplayerSession.ServerLabel} again...");
            MultiplayerSession.Authenticate?.Invoke();
            return;
        }

        App.Log.LogWarning($"Disconnected from server, retrying in {ReconnectDelayMs / 1000}s...");
        MultiplayerSession.SetState(SessionState.Connecting, $"Lost connection to {MultiplayerSession.ServerLabel}, reconnecting...");
        SleepUnlessCancelled(ReconnectDelayMs, generation);
    }

    private static void SleepUnlessCancelled(int ms, int generation)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until && MultiplayerSession.Generation == generation)
            Thread.Sleep(50);
    }

    private static bool Connect()
    {
        try
        {
            if (string.IsNullOrEmpty(PlayerState.Token))
            {
                App.Log.LogWarning("No session token yet (authentication pending), waiting before connecting.");
                return false;
            }

            if (!TryResolveEndPoint(out var endPoint))
            {
                App.Log.LogError($"Invalid or unresolvable server address {App.ServerAddress.Value}:{App.ServerPort.Value}");
                return false;
            }

            if (_client == null)
            {
                var listener = new EventBasedNetListener();
                _client = new NetManager(listener)
                {
                    DisconnectTimeout = 10000,
                    UpdateTime = 10
                };
                listener.PeerConnectedEvent += ListenerOnPeerConnectedEvent;
                listener.PeerDisconnectedEvent += ListenerOnPeerDisconnectedEvent;
                listener.NetworkErrorEvent += ListenerOnNetworkErrorEvent;
                listener.NetworkReceiveEvent += ListenerOnNetworkReceiveEvent;
            }

            _client.Start();
            _handshakeCompleted = false;

            // Generate ephemeral ECDH key pair before connecting.
            _ephemeralKey?.Dispose();
            _ephemeralKey = ClientKeyExchange.GenerateEphemeralKeyPair();

            var data = new ProtocolAuthenticateCmd { Token = PlayerState.Token };
            _server = _client.Connect(endPoint, data.Serialize(PacketType.ProtocolAuthenticate));
            return _server != null;
        }
        catch (Exception e)
        {
            App.Log.LogError("Failed to connect to server:");
            App.Log.LogError(e);
            return false;
        }
    }

    /// <summary>Accepts an IP address or a host name (e.g. a domain pointing at the server).</summary>
    private static bool TryResolveEndPoint(out IPEndPoint endPoint)
    {
        endPoint = null;
        if (!int.TryParse(App.ServerPort.Value, out var port)) return false;
        var host = App.ServerAddress.Value.Trim();
        if (IPAddress.TryParse(host, out var ip))
        {
            endPoint = new IPEndPoint(ip, port);
            return true;
        }
        try
        {
            foreach (var address in Dns.GetHostAddresses(host))
            {
                if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                endPoint = new IPEndPoint(address, port);
                return true;
            }
        }
        catch (SocketException) { }
        return false;
    }

    private static void ListenerOnNetworkReceiveEvent(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod deliveryMethod)
    {
        try
        {
            var firstByte = reader.GetByte();
            var packetType = (PacketType)firstByte;

            byte[] raw;

            if (packetType == PacketType.EncryptedPayload)
            {
                if (_sessionCipher is null)
                {
                    App.Log.LogError("Received EncryptedPayload but session cipher is not ready - dropping.");
                    return;
                }

                var encFrame = reader.GetRemainingBytes();
                try
                {
                    var plaintext = _sessionCipher.Decrypt(encFrame);
                    if (plaintext.Length < 1) return;
                    packetType = (PacketType)plaintext[0];
                    raw = plaintext[1..];
                }
                catch (CryptographicException ex)
                {
                    App.Log.LogError("Decryption failed: " + ex.Message);
                    return;
                }
            }
            else
            {
                raw = reader.GetRemainingBytes();
            }

            if (packetType is not PacketType.ProtocolWelcome and not PacketType.ProtocolMismatch &&
                !_handshakeCompleted)
                return;

            if (packetType is not (PacketType.UpdatePosition or PacketType.PlayerPose or PacketType.TowPosition or PacketType.SharedItem or PacketType.Voice))
                App.Log.LogInfo($"Packet:{packetType} in {raw.Length} bytes");
            
            switch (packetType)
            {
                // ordered by most common to less common
                case PacketType.UpdatePosition:
                    HandlePositionUpdate(raw.Deserialize<UpdatePositionDto>());
                    break;
                case PacketType.PlayerPose:
                    OnPlayerPose?.Invoke(raw.Deserialize<PlayerPoseDto>());
                    break;
                case PacketType.TowPosition:
                    OnTowPosition?.Invoke(raw.Deserialize<TowPositionDto>());
                    break;
                case PacketType.Voice:
                    HandleVoice(raw);
                    break;
                case PacketType.SharedItem:
                    OnSharedItem?.Invoke(raw.Deserialize<SharedItemDto>());
                    break;
                case PacketType.PlayerRequest:
                    OnPlayerRequest?.Invoke(raw.Deserialize<PlayerRequestDto>());
                    break;
                case PacketType.UpdateTrailer:
                    HandleTrailerUpdate(raw.Deserialize<UpdateTrailerDto>());
                    break;
                case PacketType.UpdateLivery:
                    HandleUpdateLivery(raw.Deserialize<UpdateLiveryDto>());
                    break;
                case PacketType.UpdateSector:
                    HandleSectorUpdate(raw.Deserialize<UpdateSectorDto>());
                    break;
                case PacketType.SyncPlayers:
                    HandleSyncPlayers(raw.Deserialize<SyncPlayersDto>());
                    break;
                case PacketType.PlayerConnected:
                    HandlePlayerConnected(raw.Deserialize<PlayerSnapshotDto>());
                    break;
                case PacketType.PlayerDisconnected:
                    HandlePlayerDisconnected(raw.Deserialize<PlayerDisconnectedDto>());
                    break;
                case PacketType.ProtocolWelcome:
                    HandleWelcome(raw.Deserialize<ProtocolWelcomeDto>());
                    break;
                case PacketType.ProtocolMismatch:
                    HandleMismatch(raw.Deserialize<ProtocolMismatchDto>());
                    break;
                case PacketType.Chat:
                    OnChat?.Invoke(raw.Deserialize<ChatDto>());
                    break;
                case PacketType.ServerRules:
                    ServerRules.Apply(raw.Deserialize<ServerRulesDto>());
                    break;
                default:
                    App.Log.LogError($"Received not handled packet type {packetType}");
                    break;
            }
        }
        catch (Exception ex)
        {
            App.Log.LogError("Error handling network message:");
            App.Log.LogError(ex);
        }
        finally
        {
            reader.Recycle();
        }
    }

    private static void HandleVoice(byte[] raw)
    {
        var dto = raw.Deserialize<VoiceDto>();
        OnVoiceReceived?.Invoke(dto);
    }

    private static void HandlePlayerDisconnected(PlayerDisconnectedDto disconnected)
    {
        OnPlayerDisconnected?.Invoke(disconnected.NetId);
    }

    private static void HandlePlayerConnected(PlayerSnapshotDto snapshot)
    {
        if (snapshot.NetId == _netId)
        {
            App.Log.LogInfo("Received own player snapshot, ignoring.");
            return;
        }

        OnPlayerInfo?.Invoke(snapshot);

        OnPlayerSectorUpdate?.Invoke(new UpdateSectorDto
        {
            NetId = snapshot.NetId,
            Sector = snapshot.Sector
        });
        
        OnPlayerPositionUpdate?.Invoke(new UpdatePositionDto
        {
            NetId = snapshot.NetId,
            Position = snapshot.Truck.Position,
            Rotation = snapshot.Truck.Rotation,
            Velocity = snapshot.Truck.Velocity,
            AngVel = snapshot.Truck.AngVel,
            IsTruck = true,
            InSeat = false
        });

        OnPlayerPositionUpdate?.Invoke(new UpdatePositionDto
        {
            NetId = snapshot.NetId,
            Position = snapshot.Player.Position,
            Rotation = snapshot.Player.Rotation,
            Velocity = snapshot.Player.Velocity,
            AngVel = snapshot.Player.AngVel,
            IsTruck = false,
            InSeat = false
        });
        
        OnTruckLiveryUpdate?.Invoke(new UpdateLiveryDto
        {
            NetId = snapshot.NetId,
            Livery = snapshot.Livery,
            Exterior = snapshot.Exterior
        });
        
        OnTrailerUpdate?.Invoke(new UpdateTrailerDto
        {
            NetId = snapshot.NetId,
            TrailerCount = snapshot.TrailersCount,
            LiveryId = snapshot.TrailerLivery,
            CargoTypeId = snapshot.TrailerCargoTypeId,
            Containers = snapshot.Containers
        });
    }

    private static void HandleSyncPlayers(SyncPlayersDto syncPlayers)
    {
        foreach (var snapshot in syncPlayers.Players) HandlePlayerConnected(snapshot);
    }

    private static void HandleSectorUpdate(UpdateSectorDto sector)
    {
        OnPlayerSectorUpdate?.Invoke(sector);
    }

    private static void HandleUpdateLivery(UpdateLiveryDto livery)
    {
        OnTruckLiveryUpdate?.Invoke(livery);
    }

    private static void HandlePositionUpdate(UpdatePositionDto position)
    {
        OnPlayerPositionUpdate?.Invoke(position);
    }

    private static void HandleMismatch(ProtocolMismatchDto mismatch)
    {
        App.Log.LogError($"Protocol mismatch with server ({mismatch.ServerVersion}). Please update your client (min {mismatch.MinSupportedVersion}).");
        _handshakeCompleted = false;
        MultiplayerSession.SetFailed(mismatch.ServerVersion > NetProtocol.CurrentVersion
            ? $"The server runs a newer StarTruckMP (protocol {mismatch.ServerVersion}, yours is {NetProtocol.CurrentVersion}). Update the mod."
            : $"The server runs an older StarTruckMP (protocol {mismatch.ServerVersion}, yours is {NetProtocol.CurrentVersion}). The server needs updating.");
        _server.Disconnect();
    }

    private static void HandleWelcome(ProtocolWelcomeDto welcome)
    {
        // Derive session key from the server's public key received during HTTPS auth.
        if (_ephemeralKey is not null && PlayerState.ServerPublicKey is { Length: > 0 })
        {
            try
            {
                var sessionKey = ClientKeyExchange.DeriveSessionKey(_ephemeralKey, PlayerState.ServerPublicKey);
                _sessionCipher?.Dispose();
                _sessionCipher = new SessionCipher(sessionKey);
                App.Log.LogInfo("[Crypto] Session cipher established.");
            }
            catch (Exception ex)
            {
                App.Log.LogError("[Crypto] Failed to derive session key: " + ex.Message);
            }
            finally
            {
                _ephemeralKey.Dispose();
                _ephemeralKey = null;
                // The server public key is kept: it is valid for the server's lifetime and needed to reconnect.
            }
        }
        else
        {
            App.Log.LogWarning("[Crypto] No ephemeral key or server public key available - UDP traffic will be unencrypted.");
        }

        _handshakeCompleted = true;
        _netId = welcome.NetId;
        MultiplayerSession.SetState(SessionState.Connected, $"Connected to {MultiplayerSession.ServerLabel}");
        OnConnected?.Invoke(_netId);
        App.Log.LogInfo("Handshake completed with server. NetId: " + _netId);
    }

    private static void HandleTrailerUpdate(UpdateTrailerDto trailer)
    {
        OnTrailerUpdate?.Invoke(trailer);
    }

    private static void ListenerOnNetworkErrorEvent(IPEndPoint endPoint, SocketError socketError)
    {
        App.Log.LogError($"Network error: {socketError}");
    }

    private static void ListenerOnPeerDisconnectedEvent(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        App.Log.LogInfo($"Disconnected from server {peer.Address}:{peer.Port} ({disconnectInfo.Reason})");
        _lastDisconnectWasRejection = disconnectInfo.Reason == DisconnectReason.ConnectionRejected;
        _handshakeCompleted = false;
        _netId = -1;
        ServerRules.Reset();
        OnDisconnected?.Invoke();
    }

    private static void ListenerOnPeerConnectedEvent(NetPeer peer)
    {
        _handshakeCompleted = false;
        _sessionCipher?.Dispose();
        _sessionCipher = null;

        var hello = new ProtocolHelloCmd
        {
            ProtocolVersion = NetProtocol.CurrentVersion,
            ClientPublicKey = _ephemeralKey is not null
                ? ClientKeyExchange.ExportPublicKeyBytes(_ephemeralKey)
                : Array.Empty<byte>(),
            Name = MultiplayerSession.LocalName
        };
        SendServerMessage(hello, PacketType.ProtocolHello);
        App.Log.LogInfo($"Connected to server {peer.Address}:{peer.Port}, waiting for handshake...");
    }
}