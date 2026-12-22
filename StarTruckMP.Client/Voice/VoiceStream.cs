using System;
using System.Collections.Generic;
using Concentus;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using StarTruckMP.Client.Audio;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Shared.Dto;
using UnityEngine;
using Object = UnityEngine.Object;

namespace StarTruckMP.Client.Voice;

internal enum VoiceSound { Clear, Muffled, Radio }

/// <summary>
/// Plays what one player says on one channel. Speech is written into a looping clip a little ahead of where the
/// game is playing it. That distance is the buffer against packets that arrive unevenly: it starts at 80 ms and
/// grows when that isn't enough. Everything behind the playing position is silenced again, so a gap is silent
/// instead of repeating old speech. Main thread only.
/// </summary>
internal sealed class VoiceStream
{
    private const int Rate = MicrophoneCapture.SampleRate, Frame = MicrophoneCapture.FrameSamples;
    private const int RingFrames = 100, RingSamples = RingFrames * Frame; // 2 s
    private const int MinDelay = 4, MaxDelay = 15;                        // frames
    private const int SafeSamples = 1300;    // the sound card is up to this much ahead of the reported position
    private const float QuietFrame = 0.004f; // RMS; can be left out to catch up without anyone noticing
    private const double Silence = 0.4;      // seconds without packets that end a transmission
    private const double LateWindow = 1.0;

    private static Il2CppStructArray<float> _chunk, _silent;

    private readonly string _name;
    private readonly Transform _holder;
    private readonly Dictionary<long, VoiceDto> _waiting = new();
    private readonly float[] _pcm = new float[Rate * 120 / 1000]; // the longest Opus frame
    private readonly MuffleFilter _muffle = new();
    private IOpusDecoder _decoder;
    private RadioVoiceEffectProcessor _radio;

    private GameObject _object;
    private AudioSource _source;
    private AudioClip _clip;

    private bool _active, _ending, _placed;
    private long _next;          // the packet to play next
    private long _writeFrame;    // where it goes, in frames since the start
    private long _clearFrame;    // everything before this is silent again
    private long _played;        // samples since the start
    private int _lastPosition;
    private int _delay = MinDelay;
    private double _lastPacket = -100, _lastTick, _stoppedAt = -100, _calmSince;

    internal VoiceStream(string name, Transform holder)
    {
        _name = name;
        _holder = holder;
    }

    internal VoiceSound Sound { get; set; }
    /// <summary>Set by the player, up to four times louder.</summary>
    internal float Gain { get; set; } = 1f;
    /// <summary>How bad the radio reception is, 0 to 1.</summary>
    internal float Interference { get; set; }
    internal bool IsActive => _active;
    internal bool IsTalking => _active && !_ending && FrameClock.Now - _lastPacket < 0.3;

    // For tests and the log.
    internal int Played { get; private set; }
    internal int Repaired { get; private set; }
    internal int RanDry { get; private set; }
    internal int Skipped { get; private set; }
    internal float DelayMs => _active ? (_writeFrame * Frame - _played) * 1000f / Rate : 0f;
    internal float Volume => _source != null ? _source.volume : 0f;
    internal float Pan => _source != null ? _source.panStereo : 0f;

    #region Receiving

    internal void Receive(VoiceDto packet)
    {
        if (!_active)
        {
            // A straggler from the last sentence must not start a new one.
            if (FrameClock.Now - _stoppedAt < LateWindow && (short)(packet.Sequence - (ushort)_next) < 0) return;
            if (!Begin()) return;
            _next = packet.Sequence;
        }
        var number = _next + (short)(packet.Sequence - (ushort)_next);
        if (number < _next) return; // its time has passed
        if (number - _next > RingFrames / 2)
        {
            _waiting.Clear();
            _next = number;
        }
        _waiting[number] = packet;
        _lastPacket = FrameClock.Now;
        Decode();
    }

    /// <summary>Plays samples that never went over the network.</summary>
    internal void Receive(float[] samples)
    {
        if (!_active && !Begin()) return;
        _lastPacket = FrameClock.Now;
        Write(samples);
    }

    private void Decode()
    {
        _decoder ??= OpusCodecFactory.CreateDecoder(Rate, 1);
        while (_waiting.Count > 0)
        {
            if (_waiting.Remove(_next, out var packet))
            {
                if (_ending)
                {
                    // They started again right away.
                    _ending = false;
                    _decoder.ResetState();
                    _writeFrame = Math.Max(_writeFrame, _played / Frame + 1 + _delay);
                }
                _next++;
                Play(packet.OpusData, false);
                if (packet.Last) End();
                continue;
            }
            // One is missing. It may still come, as long as there is something left to play.
            if (_waiting.Count < 4 && _writeFrame * Frame - _played > 3 * Frame) return;
            Repaired++;
            _waiting.TryGetValue(_next + 1, out var following);
            _next++;
            Play(following?.OpusData, true);
        }
    }

    /// <param name="repair">Make up for a lost packet, from the copy in the one after it if there is one.</param>
    private void Play(byte[] data, bool repair)
    {
        int length;
        try
        {
            length = data == null
                ? _decoder.Decode(ReadOnlySpan<byte>.Empty, _pcm.AsSpan(), Frame, false)
                : _decoder.Decode(data.AsSpan(), _pcm.AsSpan(), repair ? Frame : _pcm.Length, repair);
        }
        catch (Exception)
        {
            length = 0; // broken packet
        }
        if (length < Frame)
        {
            Array.Clear(_pcm, 0, Frame);
            length = Frame;
        }
        for (var from = 0; from + Frame <= length; from += Frame) Write(_pcm.AsSpan(from, Frame).ToArray());
    }

    #endregion

    #region Playing

    private bool Begin()
    {
        if (!CreateSource()) return false;
        _active = true;
        _ending = false;
        _placed = false;
        _waiting.Clear();
        _decoder?.ResetState();
        _muffle.Reset(Sound == VoiceSound.Muffled);
        _played = _lastPosition = 0;
        _clearFrame = 0;
        _writeFrame = _delay;
        _lastTick = _calmSince = FrameClock.Now;
        _source.timeSamples = 0;
        _source.Play();
        if (Sound == VoiceSound.Radio)
        {
            // The radio opens with a click in the time that is buffered anyway.
            _writeFrame -= 2;
            foreach (var frame in RadioEffect.Squelch(2)) Put(frame);
        }
        return true;
    }

    private RadioVoiceEffectProcessor RadioEffect => _radio ??= CreateRadioEffect();

    private static RadioVoiceEffectProcessor CreateRadioEffect() => new(Rate, 4f);

    /// <summary>
    /// The first use of the codec and the effects takes about a second. Done in the background when the game
    /// starts, so nobody's first words are lost to it.
    /// </summary>
    internal static void WarmUp()
    {
        var samples = new float[Frame];
        for (var i = 0; i < Frame; i++) samples[i] = 0.1f * MathF.Sin(i * 0.05f);
        var packet = new byte[1500];
        using var encoder = OpusCodecFactory.CreateEncoder(Rate, 1, Concentus.Enums.OpusApplication.OPUS_APPLICATION_VOIP);
        using var decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
        var length = encoder.Encode(samples, Frame, packet, packet.Length);
        decoder.Decode(packet.AsSpan(0, length), samples.AsSpan(), Frame, false);
        var effect = CreateRadioEffect();
        effect.Squelch(1);
        effect.Process(samples);
        new MuffleFilter().Process(samples, true);
    }

    private void Write(float[] samples)
    {
        var ahead = _writeFrame * Frame - _played;
        if (ahead < SafeSamples)
        {
            // Too late for its place: start over with more distance.
            RanDry++;
            _delay = Math.Min(_delay + 1, MaxDelay);
            _calmSince = FrameClock.Now;
            _writeFrame = _played / Frame + 1 + _delay;
        }
        else if (ahead > (_delay + 3) * Frame && (IsQuiet(samples) || ahead > (_delay + 25) * Frame))
        {
            Skipped++; // catches up after a burst of packets
            return;
        }

        if (Sound == VoiceSound.Radio)
        {
            RadioEffect.Interference = Interference;
            samples = RadioEffect.Process(samples);
        }
        else _muffle.Process(samples, Sound == VoiceSound.Muffled);
        Put(samples);
        Played++;
    }

    private void Put(float[] samples)
    {
        for (var i = 0; i < Frame; i++) _chunk[i] = VoiceSender.Limit(samples[i] * Gain);
        _clip.SetData(_chunk, (int)(_writeFrame % RingFrames) * Frame);
        _writeFrame++;
    }

    private static bool IsQuiet(float[] samples)
    {
        var sum = 0f;
        foreach (var sample in samples) sum += sample * sample;
        return sum < samples.Length * QuietFrame * QuietFrame;
    }

    /// <summary>They stopped talking: what is buffered still plays, on the radio with the noise of the closing channel.</summary>
    private void End()
    {
        if (_ending) return;
        _ending = true;
        if (Sound == VoiceSound.Radio && _writeFrame * Frame - _played > SafeSamples)
            foreach (var frame in RadioEffect.Squelch(5)) Put(frame);
    }

    internal void Tick()
    {
        if (!_active) return;
        var now = FrameClock.Now;
        if (_source == null || _clip == null || !_source.isPlaying || now - _lastTick > 1.5)
        {
            // The sound system started over (another output device), or the game stood still for too long.
            Dispose();
            return;
        }
        _lastTick = now;

        var position = _source.timeSamples;
        _played += (position - _lastPosition + RingSamples) % RingSamples;
        _lastPosition = position;

        Decode();
        if (now - _calmSince > 15 && _delay > MinDelay)
        {
            _delay--; // takes effect when they speak the next time
            _calmSince = now;
        }
        if (!_ending && now - _lastPacket > Silence) End();

        if (_clearFrame < _played / Frame - RingFrames / 2) _clearFrame = _played / Frame - RingFrames / 2;
        for (; _clearFrame < _writeFrame && (_clearFrame + 1) * Frame + SafeSamples < _played; _clearFrame++)
            _clip.SetData(_silent, (int)(_clearFrame % RingFrames) * Frame);

        if (_ending && _played > _writeFrame * Frame + 2 * SafeSamples) Stop();
    }

    /// <summary>How loud and from which side, as the listener stands right now.</summary>
    internal void Place(float volume, float pan)
    {
        if (!_active || _source == null) return;
        var blend = _placed ? 1f - Mathf.Exp(-14f * Mathf.Min(Time.unscaledDeltaTime, 0.1f)) : 1f;
        _source.volume = Mathf.Lerp(_source.volume, volume, blend);
        _source.panStereo = Mathf.Lerp(_source.panStereo, pan, blend);
        _placed = true;
    }

    private void Stop()
    {
        _active = false;
        _stoppedAt = FrameClock.Now;
        _waiting.Clear();
        _source.Stop();
        for (; _clearFrame < _writeFrame; _clearFrame++) _clip.SetData(_silent, (int)(_clearFrame % RingFrames) * Frame);
    }

    #endregion

    private bool CreateSource()
    {
        _chunk ??= new Il2CppStructArray<float>(Frame);
        _silent ??= new Il2CppStructArray<float>(Frame);
        if (_source != null && _clip != null) return true;
        var mixer = AudioManager.s_instance != null ? AudioManager.s_instance.masterMixer : null;
        if (mixer == null) return false;

        Dispose();
        _object = new GameObject(_name);
        _object.transform.SetParent(_holder, false);
        _clip = AudioClip.Create(_name, RingSamples, 1, Rate, false);
        _source = _object.AddComponent<AudioSource>();
        _source.playOnAwake = false;
        _source.clip = _clip;
        _source.loop = true;
        _source.volume = 0f;
        _source.priority = 0;
        // Distance and direction are set by hand (see VoiceChatComponent.Place): the trucks move so fast that
        // Unity would hear people at the wrong place whenever it isn't updated at the very same moment.
        _source.spatialBlend = 0f;
        _source.ignoreListenerPause = true;
        _source.bypassReverbZones = true;
        // Follows the dialogue volume in the game's settings.
        foreach (var group in mixer.FindMatchingGroups("Dialogue Group"))
        {
            _source.outputAudioMixerGroup = group;
            break;
        }
        return true;
    }

    internal void Dispose()
    {
        if (_active) _stoppedAt = FrameClock.Now;
        _active = false;
        _waiting.Clear();
        if (_object != null) Object.Destroy(_object);
        if (_clip != null) Object.Destroy(_clip);
        _object = null;
        _source = null;
        _clip = null;
    }
}