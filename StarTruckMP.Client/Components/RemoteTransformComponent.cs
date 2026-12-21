using System;
using StarTruckMP.Client.Synchronization;
using UnityEngine;

namespace StarTruckMP.Client.Components;

/// <summary>
/// Moves a remote object (truck or suit) smoothly between network snapshots.
///
/// - Snapshots are stored in floating-origin "world" space and converted to scene space every frame,
///   so origin shifts on this client never move remote objects.
/// - Each snapshot is placed on our clock using the sender's sample time, so frame hitches and
///   bursts of packets don't distort the spacing between them.
/// - Rendering runs a little behind the newest snapshot (one send interval plus the measured jitter)
///   and interpolates with the sent velocities (Hermite), with short extrapolation when packets are late.
///   The delay eases toward its target instead of jumping.
/// - Everything runs in Update on real time (FrameClock), so remote players keep moving while the
///   local game is paused.
/// </summary>
public class RemoteTransformComponent : MonoBehaviour
{
    private struct Snapshot
    {
        public double Time;
        public Vector3 WorldPos;
        public Quaternion Rot;
        public Vector3 Vel;
    }

    private const int BufferSize = 32;
    private const float MaxExtrapolation = 0.3f;   // seconds
    private const float TeleportDistance = 250f;   // metres; larger jumps (warps, respawns) snap
    private const float MinDelay = 0.05f, MaxDelay = 0.5f;

    private readonly Snapshot[] _buffer = new Snapshot[BufferSize];
    private int _count;           // number of valid snapshots, newest at index _count - 1
    private float _avgInterval = 0.05f;
    private float _delay = 0.1f;        // current render delay
    private float _targetDelay = 0.1f;  // where _delay is heading
    private const float DelayAdjustRate = 0.1f; // render clock runs at most 10% fast/slow while adapting
    private const float MaxIntervalSample = 0.25f; // longer gaps are hitches/packet loss, not the send rate
    private double _offset;     // local time - sender time, for the fastest packets
    private bool _hasOffset;
    private double _lastUpdateTime;
    private float _jitter;      // how late packets typically are compared to the fastest ones

    private Rigidbody _rb;
    private bool _hasState;

#if DEBUG
    // Smoothness counters, read by the debug script hook.
    public int DebugFramesInterpolated, DebugFramesExtrapolated, DebugSnaps;
    public float DebugMaxSpeedJump;
    public string DebugWorstFrame = "";
    private Vector3 _dbgLastPos, _dbgLastVel;
    private int _dbgFrames;
    private double _dbgLastTime;
    public void DebugReset() { DebugFramesInterpolated = DebugFramesExtrapolated = DebugSnaps = 0; DebugMaxSpeedJump = 0; _dbgFrames = 0; }
#endif

    /// <summary>Objects to show once the first position has been applied (hidden until then).</summary>
    public GameObject RevealOnFirstUpdate;

    private void Awake()
    {
        _rb = GetComponent<Rigidbody>();
        if (_rb != null)
        {
            _rb.isKinematic = true;
            _rb.detectCollisions = false;
            // We write the transform ourselves every frame; physics interpolation would fight it.
            _rb.interpolation = RigidbodyInterpolation.None;
        }
    }

    /// <summary>
    /// Adds a snapshot. <paramref name="worldPos"/> is in floating-origin world space.
    /// <paramref name="senderTime"/> is the sender's clock when it sampled the position (0 = unknown).
    /// </summary>
    public void PushState(Vector3 worldPos, Quaternion rot, Vector3 vel, double senderTime = 0)
    {
        var now = FrameClock.Now;
        var time = ToLocalTime(senderTime, now);

        if (_count > 0)
        {
            ref var last = ref _buffer[_count - 1];
            var interval = (float)(time - last.Time);
            if (interval < 0.001f)
            {
                // Same or older sample (duplicate / reordered packet): keep the newest data only.
                if (interval > -0.001f) { last.WorldPos = worldPos; last.Rot = Normalize(rot); last.Vel = vel; }
                return;
            }

            _avgInterval = Mathf.Lerp(_avgInterval, Mathf.Min(interval, MaxIntervalSample), 0.1f);

            if ((worldPos - last.WorldPos).sqrMagnitude > TeleportDistance * TeleportDistance)
            {
                _count = 0; // teleport: drop history so we don't sweep through the world
#if DEBUG
                DebugSnaps++;
                _dbgFrames = 0;
#endif
            }
        }

        // Enough delay to always have the next snapshot: one send interval plus the arrival jitter.
        _targetDelay = Mathf.Clamp(_avgInterval + 2.5f * _jitter + 0.015f, MinDelay, MaxDelay);

        if (_count == BufferSize)
        {
            Array.Copy(_buffer, 1, _buffer, 0, BufferSize - 1);
            _count--;
        }

        _buffer[_count++] = new Snapshot { Time = time, WorldPos = worldPos, Rot = Normalize(rot), Vel = vel };

        if (!_hasState)
        {
            _hasState = true;
            _delay = _targetDelay;
            Apply(worldPos, _buffer[0].Rot);
            if (RevealOnFirstUpdate != null) RevealOnFirstUpdate.SetActive(true);
        }
    }

    /// <summary>
    /// Maps the sender's sample time onto our clock. The offset tracks the fastest delivery seen
    /// (minimum of arrival - send), drifting up slowly so a lasting latency increase is followed;
    /// how late each packet is compared to that minimum is the jitter the render delay must absorb.
    /// Without sender times, packets processed in the same burst would get the same time stamp.
    /// </summary>
    private double ToLocalTime(double senderTime, double now)
    {
        if (senderTime <= 0) return now;

        var sample = now - senderTime;
        if (!_hasOffset || sample < _offset || sample - _offset > 2.0)
        {
            _offset = sample; // faster than ever seen, first packet, or clock reset (sender restarted)
            _hasOffset = true;
        }
        else
        {
            _offset += (sample - _offset) * 0.002; // follow lasting latency changes over ~10 s at 50 Hz
        }

        var lateness = (float)(sample - _offset);
        _jitter = Mathf.Lerp(_jitter, Mathf.Min(lateness, MaxIntervalSample), lateness > _jitter ? 0.2f : 0.02f);
        return senderTime + _offset;
    }

    private void Update()
    {
        if (_count == 0) return;

        // Ease the delay instead of jumping it: a jump would move the object back/forward in time.
        var frameDt = _lastUpdateTime > 0 ? (float)(FrameClock.Now - _lastUpdateTime) : 0f;
        _lastUpdateTime = FrameClock.Now;
        _delay = Mathf.MoveTowards(_delay, _targetDelay, DelayAdjustRate * frameDt);
        var renderTime = FrameClock.Now - _delay;
        Vector3 pos;
        Quaternion rot;

        ref var newest = ref _buffer[_count - 1];
        if (_count == 1 || renderTime >= newest.Time)
        {
            var ahead = Mathf.Min((float)(renderTime - newest.Time), MaxExtrapolation);
            pos = newest.WorldPos + newest.Vel * Mathf.Max(ahead, 0f);
            rot = newest.Rot;
#if DEBUG
            DebugFramesExtrapolated++;
#endif
        }
        else if (renderTime <= _buffer[0].Time)
        {
            pos = _buffer[0].WorldPos;
            rot = _buffer[0].Rot;
        }
        else
        {
            var i = _count - 2;
            while (i > 0 && _buffer[i].Time > renderTime) i--;
            ref var a = ref _buffer[i];
            ref var b = ref _buffer[i + 1];
            var span = (float)(b.Time - a.Time);
            var t = Mathf.Clamp01((float)(renderTime - a.Time) / span);
            pos = Hermite(a.WorldPos, a.Vel * span, b.WorldPos, b.Vel * span, t);
            rot = Quaternion.Slerp(a.Rot, b.Rot, t);
#if DEBUG
            DebugFramesInterpolated++;
#endif

            // Drop snapshots older than the pair in use.
            if (i > 0)
            {
                Array.Copy(_buffer, i, _buffer, 0, _count - i);
                _count -= i;
            }
        }

        Apply(pos, rot);

#if DEBUG
        var frameTime = FrameClock.Now;
        var dt = (float)(frameTime - _dbgLastTime);
        _dbgLastTime = frameTime;
        if (dt > 0.0001f)
        {
            var vel = (pos - _dbgLastPos) / dt;
            var jump = (vel - _dbgLastVel).magnitude;
            // Ignore frames after a hitch (>100 ms), those are the game's stalls, not ours.
            if (++_dbgFrames >= 3 && dt < 0.1f && jump > DebugMaxSpeedJump)
            {
                DebugMaxSpeedJump = jump;
                DebugWorstFrame = $"dt={dt * 1000:F1}ms count={_count} delay={_delay * 1000:F0}ms jitter={_jitter * 1000:F0}ms avgInt={_avgInterval * 1000:F0}ms vel={vel} prev={_dbgLastVel}";
            }
            _dbgLastPos = pos;
            _dbgLastVel = vel;
        }
#endif
    }

    private void Apply(Vector3 worldPos, Quaternion rot)
    {
        var scenePos = NetCoords.ToScene(worldPos);
        transform.SetPositionAndRotation(scenePos, rot);
        if (_rb != null)
        {
            _rb.position = scenePos;
            _rb.rotation = rot;
        }
    }

    private static Vector3 Hermite(Vector3 p0, Vector3 m0, Vector3 p1, Vector3 m1, float t)
    {
        var t2 = t * t;
        var t3 = t2 * t;
        return (2 * t3 - 3 * t2 + 1) * p0 + (t3 - 2 * t2 + t) * m0 + (-2 * t3 + 3 * t2) * p1 + (t3 - t2) * m1;
    }

    private static Quaternion Normalize(Quaternion q)
    {
        var mag = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
        return mag < 1e-6f ? Quaternion.identity : new Quaternion(q.x / mag, q.y / mag, q.z / mag, q.w / mag);
    }
}
