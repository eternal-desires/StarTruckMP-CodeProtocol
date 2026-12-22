using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Concentus;
using Concentus.Enums;
using RNNoise.NET;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;

namespace StarTruckMP.Client.Voice;

/// <summary>What the player wants to do with their voice at the moment.</summary>
internal enum Talk : byte
{
    Off,
    Radio,
    Nearby,
    /// <summary>Nearby, whenever they say something.</summary>
    OpenMic
}

/// <summary>
/// Turns microphone frames into packets on a thread of its own: volume, noise suppression, deciding whether
/// somebody speaks, Opus.
/// </summary>
internal sealed class VoiceSender
{
    internal const float SilenceDb = -60f;     // the bottom of the level meter
    private const int KeyTail = 6;             // frames that still go out after the key is released; people let go early
    private const int OpenMicTail = 25;        // frames of silence before an open microphone counts as quiet
    private const int PreRoll = 5;             // frames from before an open microphone noticed the first word
    private const int Bitrate = 32000;

    private readonly record struct Frame(float[] Samples, Talk Talk, bool Monitor);

    private readonly ConcurrentQueue<Frame> _frames = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Queue<float[]> _before = new();
    private readonly ushort[] _sequence = new ushort[2];
    private readonly byte[] _packet = new byte[1500];
    private IOpusEncoder _encoder;
    private Denoiser _denoiser;
    private bool _denoiserFailed;

    private VoiceChannel? _channel;
    private int _hold;
    private volatile int _speaking = -1;
    private volatile float _level;

    /// <summary>Gets the frames as others hear them while the player tests the microphone (encoder thread).</summary>
    internal Action<float[]> Monitored;

    /// <summary>Where our voice goes right now, or null.</summary>
    internal VoiceChannel? Channel => _speaking < 0 ? null : (VoiceChannel)_speaking;

    /// <summary>How loud the last frame was: 0 is silence, 1 the loudest there is.</summary>
    internal float Level => _level;

    internal void Start() => Plugin.StartAttachedThread(Run);

    internal void Push(float[] samples, Talk talk, bool monitor)
    {
        _frames.Enqueue(new Frame(samples, talk, monitor));
        _wake.Set();
    }

    /// <summary>There won't be more frames for now.</summary>
    internal void Stop() => Push(null, Talk.Off, false);

    private void Run()
    {
        try { VoiceStream.WarmUp(); }
        catch (Exception ex)
        {
            App.Log.LogError("[Voice] The voice codec isn't available:");
            App.Log.LogError(ex);
        }

        var reported = false;
        while (true)
        {
            _wake.WaitOne();
            while (_frames.TryDequeue(out var frame))
            {
                try { Process(frame); }
                catch (Exception ex)
                {
                    if (reported) continue;
                    reported = true;
                    App.Log.LogError("[Voice] Could not send speech (reported once):");
                    App.Log.LogError(ex);
                }
            }
        }
    }

    private void Process(Frame frame)
    {
        if (frame.Samples == null)
        {
            _hold = 0;
            _level = 0f;
            _before.Clear();
            if (_channel is { } open) Finish(open, new float[MicrophoneCapture.FrameSamples]);
            return;
        }

        var samples = frame.Samples;
        var gain = App.MicrophoneVolume.Value;
        for (var i = 0; i < samples.Length; i++) samples[i] = Limit(samples[i] * gain);
        Denoise(samples);
        _level = ToLevel(samples);
        if (frame.Monitor) Monitored?.Invoke((float[])samples.Clone());

        VoiceChannel? next = frame.Talk switch
        {
            Talk.Radio => VoiceChannel.Radio,
            Talk.Nearby => VoiceChannel.Nearby,
            Talk.OpenMic when _level >= App.OpenMicLevel.Value => VoiceChannel.Nearby,
            _ => null
        };
        if (next != null) _hold = frame.Talk == Talk.OpenMic ? OpenMicTail : KeyTail;
        else
        {
            if (frame.Talk == Talk.Off) _hold = Math.Min(_hold, KeyTail);
            if (_channel != null && _hold-- > 0) next = _channel;
        }

        if (_channel is { } current && next != current)
        {
            Finish(current, samples); // the other channel starts with the next frame
            return;
        }
        if (next is not { } channel)
        {
            if (frame.Talk == Talk.OpenMic) Remember(samples);
            else _before.Clear();
            return;
        }
        if (_channel == null)
        {
            _channel = channel;
            _speaking = (int)channel;
            _encoder?.ResetState();
            if (frame.Talk == Talk.OpenMic)
                foreach (var earlier in _before) Send(channel, earlier, false);
            else FadeIn(samples);
            _before.Clear();
        }
        Send(channel, samples, false);
    }

    private void Finish(VoiceChannel channel, float[] samples)
    {
        for (var i = 0; i < samples.Length; i++) samples[i] *= 1f - i / (float)samples.Length;
        Send(channel, samples, true);
        _channel = null;
        _speaking = -1;
    }

    private static void FadeIn(float[] samples)
    {
        const int length = 240;
        for (var i = 0; i < length; i++) samples[i] *= i / (float)length;
    }

    private void Remember(float[] samples)
    {
        _before.Enqueue(samples);
        if (_before.Count > PreRoll) _before.Dequeue();
    }

    private void Send(VoiceChannel channel, float[] samples, bool last)
    {
        if (_encoder == null)
        {
            _encoder = OpusCodecFactory.CreateEncoder(MicrophoneCapture.SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
            _encoder.Bitrate = Bitrate;
            _encoder.Complexity = 5;
            _encoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
            // Every packet also carries a rough copy of the one before it, for when that gets lost.
            _encoder.UseInbandFEC = true;
            _encoder.PacketLossPercent = 10;
        }
        var length = _encoder.Encode(samples, samples.Length, _packet, _packet.Length);
        if (length <= 0) return;
        Network.SendVoice(new VoiceCmd
        {
            Channel = channel, Sequence = _sequence[(int)channel]++, Last = last, OpusData = _packet.AsSpan(0, length).ToArray()
        });
    }

    private void Denoise(float[] samples)
    {
        if (!App.NoiseSuppression.Value || _denoiserFailed) return;
        try
        {
            _denoiser ??= new Denoiser();
            _denoiser.Denoise(samples.AsSpan(), false);
        }
        catch (Exception ex)
        {
            _denoiserFailed = true;
            App.Log.LogWarning("[Voice] Noise suppression isn't available: " + ex.Message);
        }
    }

    /// <summary>Quiet sounds stay as they are, loud ones approach full volume without crackling.</summary>
    internal static float Limit(float sample)
    {
        const float knee = 0.7f;
        var size = Math.Abs(sample);
        return size <= knee ? sample : Math.Sign(sample) * (knee + (1f - knee) * MathF.Tanh((size - knee) / (1f - knee)));
    }

    private static float ToLevel(float[] samples)
    {
        var sum = 0f;
        foreach (var sample in samples) sum += sample * sample;
        var db = 10f * MathF.Log10(sum / samples.Length + 1e-9f);
        return Math.Clamp(1f - db / SilenceDb, 0f, 1f);
    }
}