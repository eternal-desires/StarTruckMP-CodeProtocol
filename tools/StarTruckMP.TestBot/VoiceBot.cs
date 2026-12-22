using Concentus;
using Concentus.Enums;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;

/// <summary>
/// The bot's voice: says WAV files (48 kHz, 16 bit, mono) over the network, on request with lost, late and swapped
/// packets, and writes what it hears to WAV files (&lt;BOT_VOICE&gt;-&lt;player&gt;-&lt;channel&gt;-&lt;number&gt;.wav).
/// </summary>
internal sealed class VoiceBot(Action<VoiceCmd> send, Action<byte[]> sendOld, string? output)
{
    private const int Rate = 48000, Frame = 960;

    private sealed class Heard
    {
        public readonly IOpusDecoder Decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
        public readonly List<short> Samples = [];
        public int First = -1, Next, Frames, Lost, Bytes;
        public DateTime Started, Last;
    }

    private readonly record struct Due(double Time, VoiceCmd Voice, bool Old);

    private readonly PriorityQueue<Due, double> _due = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Dictionary<(int, VoiceChannel), Heard> _heard = new();
    private readonly ushort[] _sequence = new ushort[2];
    private readonly byte[] _packet = new byte[1500];
    private int _files;

    /// <summary>say radio|nearby|old file.wav [loss=percent] [jitter=ms] [repeat=n]</summary>
    public void Say(string[] args)
    {
        var channel = args[1] == "nearby" ? VoiceChannel.Nearby : VoiceChannel.Radio;
        double Option(string name) => args.FirstOrDefault(a => a.StartsWith(name + "="))?[(name.Length + 1)..] is { } v ? double.Parse(v) : 0;
        var file = string.Join(' ', args.Skip(2).TakeWhile(a => !a.Contains('=')));
        var bytes = File.ReadAllBytes(file);
        var start = 44; // the header .NET's speech synthesizer writes can be a little longer
        for (var i = 12; i < 200; i++) if (bytes[i] == 'd' && bytes[i + 1] == 'a' && bytes[i + 2] == 't' && bytes[i + 3] == 'a') { start = i + 8; break; }
        var samples = new float[(bytes.Length - start) / 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(bytes, start + i * 2) / 32768f;

        var encoder = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        encoder.Bitrate = 32000;
        encoder.UseInbandFEC = true;
        encoder.PacketLossPercent = 10;
        double loss = Option("loss") / 100, jitter = Option("jitter");
        var at = _clock.Elapsed.TotalMilliseconds;
        int frames = samples.Length / Frame, repeat = Math.Max(1, (int)Option("repeat")), lost = 0;
        for (var i = 0; i < frames * repeat; i++, at += 20)
        {
            var length = encoder.Encode(samples.AsSpan(i % frames * Frame, Frame), Frame, _packet, _packet.Length);
            var voice = new VoiceCmd { Channel = channel, Sequence = _sequence[(int)channel]++, Last = i == frames * repeat - 1, OpusData = _packet[..length] };
            if (Random.Shared.NextDouble() < loss) { lost++; continue; }
            var time = at + Random.Shared.NextDouble() * jitter;
            _due.Enqueue(new Due(time, voice, args[1] == "old"), time);
        }
        Console.WriteLine($"says {Path.GetFileName(file)} on {args[1]}: {frames * repeat} frames, {lost} lost on purpose, up to {jitter} ms late");
    }

    public void Tick()
    {
        while (_due.TryPeek(out var due, out var time) && time <= _clock.Elapsed.TotalMilliseconds)
        {
            _due.Dequeue();
            if (due.Old) sendOld(due.Voice.OpusData);
            else send(due.Voice);
        }
        foreach (var (key, heard) in _heard.ToArray())
            if ((DateTime.UtcNow - heard.Last).TotalSeconds > 1) Finish(key, heard, "(stopped)");
    }

    public void Hear(VoiceDto voice)
    {
        var key = (voice.NetId, voice.Channel);
        if (!_heard.TryGetValue(key, out var heard))
        {
            _heard[key] = heard = new Heard { First = voice.Sequence, Next = voice.Sequence, Started = DateTime.UtcNow };
            Console.WriteLine($"hears {voice.NetId} on {voice.Channel} from frame {voice.Sequence}");
        }
        heard.Last = DateTime.UtcNow;
        heard.Frames++;
        heard.Bytes += voice.OpusData.Length;
        var pcm = new float[5760];
        for (var gap = (short)(voice.Sequence - (ushort)heard.Next); gap > 0; gap--) { heard.Lost++; heard.Samples.AddRange(new short[Frame]); }
        heard.Next = voice.Sequence + 1;
        var length = heard.Decoder.Decode(voice.OpusData, pcm, pcm.Length, false);
        for (var i = 0; i < length; i++) heard.Samples.Add((short)(Math.Clamp(pcm[i], -1f, 1f) * 32767));
        if (voice.Last) Finish(key, heard, "");
    }

    private void Finish((int NetId, VoiceChannel Channel) key, Heard heard, string how)
    {
        _heard.Remove(key);
        var peak = heard.Samples.Count == 0 ? 0 : heard.Samples.Max(s => Math.Abs((int)s)) / 32768.0;
        Console.WriteLine($"heard {key.NetId} on {key.Channel} {how}: {heard.Frames} frames, {heard.Lost} missing, {(heard.Last - heard.Started).TotalSeconds:F2} s, peak {peak:F2}, {heard.Bytes * 8 / Math.Max(1, heard.Frames * 20)} kbit/s");
        if (output is null) return;
        using var file = new BinaryWriter(File.Create($"{output}-{key.NetId}-{key.Channel}-{++_files}.wav"));
        var size = heard.Samples.Count * 2;
        file.Write("RIFF"u8); file.Write(36 + size); file.Write("WAVEfmt "u8); file.Write(16); file.Write((short)1); file.Write((short)1);
        file.Write(Rate); file.Write(Rate * 2); file.Write((short)2); file.Write((short)16); file.Write("data"u8); file.Write(size);
        foreach (var sample in heard.Samples) file.Write(sample);
    }
}