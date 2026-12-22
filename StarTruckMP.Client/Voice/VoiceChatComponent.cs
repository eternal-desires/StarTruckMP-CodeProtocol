using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Il2CppInterop.Runtime.Attributes;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Interaction;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Client.UI;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;
using UnityEngine;
using Vector3 = UnityEngine.Vector3;

namespace StarTruckMP.Client.Voice;

/// <summary>How talking to players nearby starts.</summary>
public enum NearbyMode { PushToTalk, OpenMic }

/// <summary>
/// Voice chat. Over the CB radio everyone hears each other: from the radio on the dashboard, or in the helmet
/// while outside. Talking out loud is heard from the player's head by whoever is near, muffled through the hull
/// when only one of the two is inside. Main thread, except where the sender works.
/// </summary>
public class VoiceChatComponent : MonoBehaviour
{
    private const double KeepOpen = 30.0;    // seconds the microphone stays open after somebody talked
    private const double NoticeTime = 3.0;
    private const float FullVolume = 3f;     // metres
    private const float RadioReach = 14f;    // metres; the cabin is about 10 long
    private const float HullVolume = 0.75f;

    internal readonly record struct Speaker(int NetId, string Name, VoiceChannel Channel);

    /// <summary>What we set for one player. Kept by name until the game closes.</summary>
    internal sealed class PlayerVoice
    {
        internal bool Muted;
        internal float Volume = 1f;
    }

    internal static VoiceChatComponent Instance { get; private set; }

    private readonly ConcurrentQueue<VoiceDto> _received = new();
    private readonly ConcurrentQueue<float[]> _monitored = new();
    private readonly ConcurrentQueue<int> _left = new();
    private readonly Dictionary<(int NetId, VoiceChannel Channel), VoiceStream> _streams = new();
    private readonly Dictionary<string, PlayerVoice> _playerVoices = new();
    private readonly List<Speaker> _speakers = new();
    private readonly VoiceSender _sender = new();
    private MicrophoneCapture _microphone;
    private VoiceStream _monitorStream;
    private CBRadioController _radio;
    private AudioSource _clicks;
    private double _nextLook, _lastUse = -100, _noticeUntil;
    private string _notice;
    private Talk _talk;
    private bool _radioKeyDown;
    private double _meterUntil;

    /// <summary>The player listens to themselves to check the microphone.</summary>
    internal bool IsTesting { get; set; }

    /// <summary>Where our voice goes right now, or null.</summary>
    internal VoiceChannel? Channel { [HideFromIl2Cpp] get => _sender.Channel; }
    internal float Level => _microphone is { IsOpen: true } ? _sender.Level : 0f;
    internal bool IsMicrophoneOpen => _microphone is { IsOpen: true };
    internal string MicrophoneProblem => _microphone?.Problem;

    /// <summary>Something the player should know because they are trying to talk, or null.</summary>
    internal string Notice => FrameClock.Now < _noticeUntil ? _notice : _talk is Talk.Radio or Talk.Nearby ? MicrophoneProblem : null;

    /// <summary>Everyone who can be heard at the moment.</summary>
    internal IReadOnlyList<Speaker> Speakers { [HideFromIl2Cpp] get => _speakers; }

    private void Awake()
    {
        DontDestroyOnLoad(gameObject);
        Instance = this;
        _microphone = new MicrophoneCapture(OnRecorded);
        _sender.Monitored = _monitored.Enqueue;
        _sender.Start();
        Network.OnVoiceReceived += _received.Enqueue;
        Network.OnPlayerDisconnected += _left.Enqueue;
        Network.OnDisconnected += () => _left.Enqueue(-1);
    }

    [HideFromIl2Cpp]
    private void OnRecorded(float[] samples) => _sender.Push(samples, _talk, IsTesting);

    private void Update()
    {
        FindRadio();
        UpdateTalk();
        UpdateMicrophone();
        Receive();
        _speakers.Clear();
        foreach (var (key, stream) in _streams)
        {
            stream.Tick();
            if (stream.IsTalking && NetworkEventsComponent.Instance?.Find(key.NetId) is { } player && !SettingsOf(player).Muted)
                _speakers.Add(new Speaker(key.NetId, player.Name, key.Channel));
        }
        _monitorStream?.Tick();
    }

    #region Talking

    private void UpdateTalk()
    {
        var typing = MultiplayerMenuComponent.Instance is { IsUsingKeyboard: true };
        var handset = !typing && _radio != null && _radio.cbHeldBinding != null && _radio.cbHeldBinding.Get() &&
                      ControlBindings.cbTalk != null && ControlBindings.cbTalk.Held();
        var radioKey = !typing && Input.GetKey(App.RadioKey.Value);
        var nearbyKey = !typing && Input.GetKey(App.NearbyKey.Value);

        var allowed = Network.IsConnected && GameEventsComponent.InWorld && ServerRules.VoiceChat && App.VoiceEnabled.Value;
        if (!allowed && Network.IsConnected && (radioKey || nearbyKey))
            Tell(ServerRules.VoiceChat ? $"Voice chat is off, you can turn it on in the menu ({App.MenuKey.Value}, Voice)" : "Voice chat is off on this server");

        _talk = !allowed ? Talk.Off
            : handset || radioKey ? Talk.Radio
            : nearbyKey ? Talk.Nearby
            : App.NearbyMode.Value == NearbyMode.OpenMic && HasListener() ? Talk.OpenMic
            : Talk.Off;

        // The handset clicks by itself, the key needs its sound from here.
        var byKey = _talk == Talk.Radio && radioKey && !handset;
        if (byKey == _radioKeyDown) return;
        _radioKeyDown = byKey;
        var controller = _radio != null ? _radio.handset : null;
        if (controller != null) Click(byKey ? controller.holdButtonClip : controller.releaseButtonClip);
    }

    private void Tell(string text)
    {
        _notice = text;
        _noticeUntil = FrameClock.Now + NoticeTime;
    }

    /// <summary>An open microphone is only worth it with somebody around.</summary>
    private static bool HasListener()
    {
        var net = NetworkEventsComponent.Instance;
        return net != null && net.Players.Any(p => p.ProtocolVersion >= NetProtocol.VoiceVersion && p.Sector == net.LocalSector);
    }

    private void UpdateMicrophone()
    {
        var needed = _talk != Talk.Off || _sender.Channel != null || IsTesting || FrameClock.Now < _meterUntil;
        if (needed) _lastUse = FrameClock.Now;
        if (needed)
        {
            _microphone.Open();
            _microphone.Read();
            if (!_microphone.IsOpen && _sender.Channel != null) _sender.Stop();
            return;
        }
        if (!_microphone.IsOpen) return;
        if (FrameClock.Now - _lastUse < KeepOpen) _microphone.Skip();
        else CloseMicrophone();
    }

    /// <summary>The menu shows the level: listen, but don't send.</summary>
    internal void ShowLevel() => _meterUntil = FrameClock.Now + 0.5;

    /// <summary>Also after another device was picked; it opens again when it is needed.</summary>
    internal void CloseMicrophone()
    {
        _microphone.Close();
        _sender.Stop();
    }

    private void FindRadio()
    {
        if (_radio != null || PlayerState.Truck == null || FrameClock.Now < _nextLook) return;
        _nextLook = FrameClock.Now + 1.0;
        _radio = PlayerState.Truck.GetComponentInChildren<CBRadioController>(true);
    }

    [HideFromIl2Cpp]
    private void Click(AudioClip clip)
    {
        if (clip == null) return;
        if (_clicks == null)
        {
            _clicks = gameObject.AddComponent<AudioSource>();
            _clicks.playOnAwake = false;
            _clicks.spatialBlend = 0f;
            _clicks.volume = 0.5f;
        }
        _clicks.clip = clip;
        _clicks.Play();
    }

    #endregion

    #region Listening

    private void Receive()
    {
        while (_left.TryDequeue(out var netId))
            foreach (var key in _streams.Keys.Where(k => netId == -1 || k.NetId == netId).ToArray())
            {
                _streams[key].Dispose();
                _streams.Remove(key);
            }

        while (_received.TryDequeue(out var packet))
        {
            if (!App.VoiceEnabled.Value || packet.OpusData is not { Length: > 0 }) continue;
            if (NetworkEventsComponent.Instance?.Find(packet.NetId) is not { } player || SettingsOf(player).Muted) continue;
            var key = (packet.NetId, packet.Channel);
            if (!_streams.TryGetValue(key, out var stream))
                _streams[key] = stream = new VoiceStream($"Voice-{packet.NetId}-{packet.Channel}", transform);
            Prepare(player, packet.Channel, stream);
            stream.Receive(packet);
        }

        while (_monitored.TryDequeue(out var samples))
        {
            if (!IsTesting) continue;
            _monitorStream ??= new VoiceStream("Voice-Test", transform);
            _monitorStream.Gain = App.NearbyVolume.Value;
            _monitorStream.Receive(samples);
        }
    }

    [HideFromIl2Cpp]
    private void Prepare(NetworkEventsComponent.RemotePlayer player, VoiceChannel channel, VoiceStream stream)
    {
        var ours = OurVehicle();
        var theirs = VehicleOf(player);
        // Somebody next to us in the same truck is heard directly, not a moment later from the radio as well.
        var direct = channel == VoiceChannel.Nearby || (theirs == ours && ours != -1);
        stream.Sound = !direct ? VoiceSound.Radio : theirs == ours ? VoiceSound.Clear : VoiceSound.Muffled;
        stream.Gain = SettingsOf(player).Volume * (direct ? App.NearbyVolume.Value : App.RadioVolume.Value);
        stream.Interference = player.Sector == NetworkEventsComponent.Instance.LocalSector ? 0f : 0.4f;
    }

    /// <summary>Whose truck we are in, or -1.</summary>
    private static int OurVehicle()
    {
        var boarding = NetworkEventsComponent.Instance.Interactions.Boarding;
        return boarding.IsAboard ? boarding.HostId : Boarding.IsPlayerInTruck ? Network.NetId : -1;
    }

    /// <summary>Whose truck they are in, or -1. While they are in a menu they are in their own.</summary>
    [HideFromIl2Cpp]
    private static int VehicleOf(NetworkEventsComponent.RemotePlayer player) =>
        player.Character is { State: not PoseState.Hidden } character ? character.Vehicle : player.NetId;

    /// <summary>
    /// Sets volume and direction of everyone who talks. Called right after a frame was drawn: only then the
    /// camera, the trucks and the people in them are all at the places that belong together.
    /// </summary>
    internal void Place()
    {
        _monitorStream?.Place(1f, 0f);
        var camera = Camera.main;
        if (camera == null || NetworkEventsComponent.Instance == null) return;
        var view = camera.transform;
        var seated = PlayerLocation.instance != null && PlayerLocation.instance.playerInSeat.Get();
        var ears = seated ? TruckSeat.GetHeadScenePosition() : view.position; // not at a camera outside the truck

        foreach (var (key, stream) in _streams)
        {
            if (!stream.IsActive || NetworkEventsComponent.Instance.Find(key.NetId) is not { } player) continue;
            Prepare(player, key.Channel, stream);
            Vector3 place;
            float volume;
            if (stream.Sound == VoiceSound.Radio)
            {
                if (!TryGetRadio(out place))
                {
                    stream.Place(0.85f, 0f); // in the helmet
                    continue;
                }
                volume = Mathf.Max(0.3f, Fade(Vector3.Distance(ears, place), RadioReach));
            }
            else
            {
                if (!TryGetHead(player, out place))
                {
                    stream.Place(0f, 0f);
                    continue;
                }
                volume = Fade(Vector3.Distance(ears, place), ServerRules.VoiceRange);
                if (stream.Sound == VoiceSound.Muffled) volume *= HullVolume;
            }
            stream.Place(volume, PanOf(view, place - ears));
        }
    }

    /// <summary>Full volume up close, nothing at the end of the range.</summary>
    internal static float Fade(float distance, float range)
    {
        var way = Mathf.Clamp01((distance - FullVolume) / Mathf.Max(1f, range - FullVolume));
        return (1f - way) * (1f - way);
    }

    private static float PanOf(Transform view, Vector3 to)
    {
        var distance = to.magnitude;
        if (distance < 0.05f) return 0f;
        // Somebody right beside us is heard with both ears.
        return Vector3.Dot(view.right, to) / distance * 0.8f * Mathf.Clamp01(distance / 1.5f);
    }

    /// <summary>The dashboard radio of the truck we are in; all trucks have it at the same place.</summary>
    [HideFromIl2Cpp]
    private bool TryGetRadio(out Vector3 place)
    {
        place = default;
        if (_radio == null || PlayerState.Truck == null || OurVehicle() == -1) return false;
        place = _radio.transform.position;
        var boarding = NetworkEventsComponent.Instance.Interactions.Boarding;
        if (boarding.IsAboard && boarding.Frame != null)
            place = boarding.Frame.TransformPoint(PlayerState.Truck.transform.InverseTransformPoint(place));
        return true;
    }

    [HideFromIl2Cpp]
    private static bool TryGetHead(NetworkEventsComponent.RemotePlayer player, out Vector3 place)
    {
        place = default;
        if (player.Character is { HasPlace: true, State: not PoseState.Hidden } character) place = character.Eyes;
        else if (player.TruckObj != null && player.HasTruckState)
            place = player.Vehicle != null ? player.Vehicle.TransformPoint(0f, 5.75f, 5f) : player.TruckObj.transform.position;
        else return false;
        return true;
    }

    #endregion

    [HideFromIl2Cpp]
    internal PlayerVoice SettingsOf(NetworkEventsComponent.RemotePlayer player)
    {
        var name = string.IsNullOrEmpty(player.Name) ? "#" + player.NetId : player.Name;
        if (!_playerVoices.TryGetValue(name, out var voice)) _playerVoices[name] = voice = new PlayerVoice();
        return voice;
    }

    [HideFromIl2Cpp]
    internal bool IsTalking(int netId)
    {
        foreach (var speaker in _speakers)
            if (speaker.NetId == netId) return true;
        return false;
    }

    private void OnDestroy() => _microphone?.Close();
}