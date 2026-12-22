using System;
using NWaves.Filters.Base;
using NWaves.Filters.Fda;
using NWaves.Operations;
using NWaves.Signals;
using BandPassFilter = NWaves.Filters.Butterworth.BandPassFilter;
using Random = System.Random;

namespace StarTruckMP.Client.Audio;

public sealed class RadioVoiceEffectProcessor
{
    private const float CompressorThresholdDb = -24f;
    private const float CompressorRatio = 3.5f;
    private const float CompressorAttackSeconds = 0.005f;
    private const float CompressorReleaseSeconds = 0.2f;
    private const float NoiseGateThresholdDb = -48f;
    private const float NoiseGateRatio = 4f;
    // Higher than this at the bottom, or steeper, and words are hard to make out.
    private const double LowestFrequency = 350.0, HighestFrequency = 3600.0;
    private const int FilterOrder = 2;
    private const float Drive = 1.6f;
    private const float NoiseGateAttackSeconds = 0.003f;
    private const float NoiseGateReleaseSeconds = 0.08f;
    private const float CrackleActivityThreshold = 0.018f;
    private const float CrackleBurstsPerSecond = 2.5f;
    private const float CrackleMinAmplitude = 0.008f;
    private const float CrackleMaxAmplitude = 0.02f;

    private readonly int _sampleRate;
    private readonly FilterChain _bandpass;
    private readonly DynamicsProcessor _compressor;
    private readonly DynamicsProcessor _noiseGate;
    private readonly Random _random = new();
    private float _hiss;

    /// <summary>How bad the reception is, 0 to 1: adds a hiss under the voice and more crackling.</summary>
    public float Interference { get; set; }

    /// <param name="outputGain">In dB.</param>
    public RadioVoiceEffectProcessor(int sampleRate = 48000, float outputGain = 1f)
    {
        _sampleRate = sampleRate;

        var lowNorm = LowestFrequency / sampleRate;
        var highNorm = HighestFrequency / sampleRate;

        var tf = new BandPassFilter(lowNorm, highNorm, FilterOrder).Tf;
        var sos = DesignFilter.TfToSos(tf);
        _bandpass = new FilterChain(sos);
        _compressor = new DynamicsProcessor(
            DynamicsMode.Compressor,
            sampleRate,
            CompressorThresholdDb,
            CompressorRatio,
            outputGain,
            CompressorAttackSeconds,
            CompressorReleaseSeconds);
        _noiseGate = new DynamicsProcessor(
            DynamicsMode.NoiseGate,
            sampleRate,
            NoiseGateThresholdDb,
            NoiseGateRatio,
            0f,
            NoiseGateAttackSeconds,
            NoiseGateReleaseSeconds);
    }

    public float[] Process(float[] pcmSamples)
    {
        var signal = new DiscreteSignal(_sampleRate, pcmSamples);

        // 1. Bandpass
        var filtered = _bandpass.ApplyTo(signal);

        // 2. vintage-style compression
        var compressed = _compressor.ApplyTo(filtered);

        // 3. kill the constant hiss brought up by compression
        var gated = _noiseGate.ApplyTo(compressed);

        // 4. a small speaker that is turned up a little too far
        var samples = gated.Samples;
        for (var i = 0; i < samples.Length; i++) samples[i] = MathF.Tanh(samples[i] * Drive) * 0.8f;

        // 5. CB radio crackle should be intermittent, not a constant hiss
        AddRfCrackle(samples);
        if (Interference > 0f)
            for (var i = 0; i < samples.Length; i++)
                samples[i] = Math.Clamp(samples[i] + Hiss() * 0.05f * Interference, -1f, 1f);

        return samples;
    }

    /// <summary>The short burst of noise when a channel opens or closes, in frames of 20 ms.</summary>
    public float[][] Squelch(int frames)
    {
        var size = _sampleRate / 50;
        var total = size * frames;
        var result = new float[frames][];
        for (var f = 0; f < frames; f++)
        {
            result[f] = new float[size];
            for (var i = 0; i < size; i++)
            {
                var at = (f * size + i) / (float)total;
                var envelope = Math.Min(1f, at * 25f) * (1f - at) * (1f - at);
                result[f][i] = Hiss() * 0.35f * envelope;
            }
        }
        return result;
    }

    /// <summary>White noise without its lowest and highest parts, like the voices.</summary>
    private float Hiss()
    {
        var noise = (float)_random.NextDouble() * 2f - 1f;
        var before = _hiss;
        _hiss += 0.35f * (noise - _hiss);
        return _hiss - before * 0.9f;
    }

    private void AddRfCrackle(float[] samples)
    {
        if (samples.Length == 0)
            return;

        var peak = 0f;
        for (var i = 0; i < samples.Length; i++)
        {
            var magnitude = MathF.Abs(samples[i]);
            if (magnitude > peak)
                peak = magnitude;
        }

        if (peak < CrackleActivityThreshold)
            return;

        var burstProbability = CrackleBurstsPerSecond * (1f + 5f * Interference) * samples.Length / _sampleRate;
        if (_random.NextDouble() >= burstProbability)
            return;

        var burstStart = _random.Next(samples.Length);
        var burstLength = Math.Min(samples.Length - burstStart, _random.Next(6, 18));
        var burstAmplitude = CrackleMinAmplitude + (float)_random.NextDouble() * (CrackleMaxAmplitude - CrackleMinAmplitude);

        for (var i = 0; i < burstLength; i++)
        {
            var envelope = 1f - i / (float)burstLength;
            var polarity = _random.NextDouble() > 0.5 ? 1f : -1f;
            var crackle = polarity * burstAmplitude * envelope * (0.35f + (float)_random.NextDouble() * 0.65f);
            samples[burstStart + i] = Math.Clamp(samples[burstStart + i] + crackle, -1f, 1f);
        }
    }
}

