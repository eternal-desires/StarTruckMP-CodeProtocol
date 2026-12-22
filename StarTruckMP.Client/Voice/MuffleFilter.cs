namespace StarTruckMP.Client.Voice;

/// <summary>A voice through a wall: only the low part of it is left. Fades in and out without a click.</summary>
internal sealed class MuffleFilter
{
    private const float Closed = 0.12f; // about 1000 Hz at 48 kHz
    private const float Speed = 0.0006f;

    private float _first, _second, _amount;

    internal void Process(float[] samples, bool muffled)
    {
        var target = muffled ? 1f : 0f;
        for (var i = 0; i < samples.Length; i++)
        {
            _amount += (target - _amount) * Speed;
            var open = 1f + (Closed - 1f) * _amount;
            _first += open * (samples[i] - _first);
            _second += open * (_first - _second);
            samples[i] = _second;
        }
    }

    internal void Reset(bool muffled)
    {
        _first = _second = 0f;
        _amount = muffled ? 1f : 0f;
    }
}