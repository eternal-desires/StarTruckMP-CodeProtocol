using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using StarTruckMP.Client.Synchronization;
using UnityEngine;

namespace StarTruckMP.Client.Voice;

/// <summary>
/// Reads the microphone in frames of 20 ms, 48 kHz mono. It is only open while it is needed, because an open
/// microphone shows up in Windows and switches many Bluetooth headsets to telephone quality. Main thread only.
/// </summary>
internal sealed class MicrophoneCapture
{
    internal const int SampleRate = 48000, FrameSamples = 960;
    private const double StallTimeout = 1.5, RetryInterval = 3.0; // seconds

    private readonly Action<float[]> _onFrame;
    private string _device; // null is the system default
    private AudioClip _clip;
    private int _channels, _block, _readPos;
    private double _lastProgress, _nextTry;
    private Il2CppStructArray<float> _buffer;

    // Resampling to 48 kHz, and the frame that is being filled.
    private float[] _frame = new float[FrameSamples];
    private int _filled;
    private float _previous;
    private double _phase, _step;

    internal MicrophoneCapture(Action<float[]> onFrame) => _onFrame = onFrame;

    internal bool IsOpen => _clip != null;

    /// <summary>Why there is no sound, in words for the player, or null.</summary>
    internal string Problem { get; private set; }

    internal static string[] Devices => Microphone.devices?.ToArray() ?? Array.Empty<string>();

    internal void Open()
    {
        if (IsOpen || FrameClock.Now < _nextTry) return;
        foreach (var device in Candidates())
        {
            if (!TryOpen(device)) continue;
            Problem = null;
            return;
        }
        Problem = Devices.Length == 0 ? "No microphone found" : "The microphone can't be opened";
        _nextTry = FrameClock.Now + RetryInterval;
        App.Log.LogWarning("[Voice] " + Problem);
    }

    private static IEnumerable<string> Candidates()
    {
        var devices = Devices;
        if (devices.Length == 0) yield break;
        var chosen = App.MicrophoneDeviceName.Value.Trim();
        var match = devices.FirstOrDefault(d => string.Equals(d, chosen, StringComparison.OrdinalIgnoreCase));
        if (match != null) yield return match;
        else if (chosen.Length > 0) App.Log.LogWarning($"[Voice] Microphone '{chosen}' isn't there, using the system default");
        yield return null;
        foreach (var device in devices)
            if (device != match) yield return device;
    }

    private bool TryOpen(string device)
    {
        try
        {
            Microphone.GetDeviceCaps(device, out var min, out var max);
            var rate = min == 0 && max == 0 ? SampleRate : Math.Clamp(SampleRate, min, max);
            var clip = Microphone.Start(device, true, 1, rate);
            if (clip == null) return false;

            _device = device;
            _clip = clip;
            rate = clip.frequency;
            _channels = Math.Max(1, clip.channels);
            // Blocks that fit the one second clip evenly, so reading never runs over its end.
            _block = rate % 100 == 0 ? rate / 100 : rate % 50 == 0 ? rate / 50 : rate / 25;
            _buffer = new Il2CppStructArray<float>(_block * _channels);
            _step = (double)rate / SampleRate;
            _phase = 0;
            _previous = 0f;
            _filled = 0;
            _readPos = 0;
            _lastProgress = FrameClock.Now;
            App.Log.LogInfo($"[Voice] Microphone open: {device ?? "system default"}, {rate} Hz, {_channels} channel(s)");
            return true;
        }
        catch (Exception ex)
        {
            App.Log.LogWarning($"[Voice] Microphone {device ?? "system default"} can't be opened: {ex.Message}");
            return false;
        }
    }

    internal void Close()
    {
        _nextTry = 0;
        Problem = null;
        if (!IsOpen) return;
        _clip = null;
        Microphone.End(_device);
        App.Log.LogInfo("[Voice] Microphone closed");
    }

    /// <summary>Hands over what was recorded since the last call.</summary>
    internal void Read()
    {
        if (!IsOpen) return;
        var available = Available();
        if (available >= _block) _lastProgress = FrameClock.Now;
        else if (FrameClock.Now - _lastProgress > StallTimeout)
        {
            // Unplugged, or Windows gave it to somebody else.
            App.Log.LogWarning("[Voice] The microphone stopped, opening it again");
            Close();
            return;
        }
        for (; available >= _block; available -= _block)
        {
            if (_clip.GetData(_buffer, _readPos)) Resample();
            _readPos = (_readPos + _block) % _clip.samples;
        }
    }

    /// <summary>Forgets what was recorded since the last call.</summary>
    internal void Skip()
    {
        if (!IsOpen) return;
        var available = Available();
        if (available >= _block) _lastProgress = FrameClock.Now;
        _readPos = (_readPos + available - available % _block) % _clip.samples;
        _filled = 0;
    }

    private int Available()
    {
        var available = Microphone.GetPosition(_device) - _readPos;
        return available < 0 ? available + _clip.samples : available;
    }

    private void Resample()
    {
        for (var i = 0; i < _block; i++)
        {
            var sample = 0f;
            for (var c = 0; c < _channels; c++) sample += _buffer[i * _channels + c];
            sample /= _channels;

            for (; _phase < 1; _phase += _step) Add(_previous + (sample - _previous) * (float)_phase);
            _phase -= 1;
            _previous = sample;
        }
    }

    private void Add(float sample)
    {
        _frame[_filled++] = sample;
        if (_filled < FrameSamples) return;
        var full = _frame;
        _frame = new float[FrameSamples];
        _filled = 0;
        _onFrame(full);
    }
}