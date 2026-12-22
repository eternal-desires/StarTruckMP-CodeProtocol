using System;
using Il2CppInterop.Runtime.Attributes;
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
/// - A character inside a truck is a child of that truck and its snapshots are places in it (<see cref="Local"/>).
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
    private const float History = 0.6f;            // seconds; the physics clock can be this far behind the picture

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

    /// <summary>The snapshots are relative to the parent object instead of world space.</summary>
    internal bool Local;

    /// <summary>While this truck is towed it is shown behind the truck that pulls it.</summary>
    internal Interaction.TowLink Tow
    {
        [HideFromIl2Cpp] get => _tow;
        [HideFromIl2Cpp] set
        {
            if (_tow == value) return;
            if (value == null && _count > 0)
            {
                // Its own snapshots continue from a slightly different spot: ease over to them.
                Sample(FrameClock.Now - _delay, out var pos, out var rot, out _);
                _easeOffset = _shownPos - pos;
                _easeTurn = _shownRot * Quaternion.Inverse(rot);
                _easeLeft = _easeOffset.sqrMagnitude < TeleportDistance * TeleportDistance ? EaseTime : 0f;
            }
            _tow = value;
        }
    }

    /// <summary>Called right after the object was moved, for whatever has to stay in step with it.</summary>
    internal Action Moved;

    private const float EaseTime = 1.5f;
    private Interaction.TowLink _tow;
    private Vector3 _shownPos, _easeOffset;
    private Quaternion _shownRot = Quaternion.identity, _easeTurn = Quaternion.identity;
    private float _easeLeft;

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

    /// <summary>Forgets where the object was, for when its positions start to mean something else.</summary>
    [HideFromIl2Cpp]
    internal void Restart(bool local)
    {
        Local = local;
        _count = 0;
        _hasState = false;
        _easeLeft = 0f;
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
        // Ease the delay instead of jumping it: a jump would move the object back/forward in time.
        var frameDt = _lastUpdateTime > 0 ? (float)(FrameClock.Now - _lastUpdateTime) : 0f;
        _lastUpdateTime = FrameClock.Now;

        if (_tow != null && _tow.TryGetTowedPose(FrameClock.Now, out var towPos, out var towRot, out _))
        {
            Apply(towPos, towRot);
            Moved?.Invoke();
            return;
        }
        if (_count == 0) return;
        _delay = Mathf.MoveTowards(_delay, _targetDelay, DelayAdjustRate * frameDt);
        var renderTime = FrameClock.Now - _delay;
        var used = Sample(renderTime, out var pos, out var rot, out _);
#if DEBUG
        if (used == _count - 1) DebugFramesExtrapolated++;
        else if (used >= 0) DebugFramesInterpolated++;
#endif

        // Drop snapshots older than the pair in use, except for some history: the physics steps ask for
        // moments well before this frame when the game runs them in bursts.
        var drop = 0;
        while (drop < Math.Min(used, _count - 2) && _buffer[drop + 1].Time < renderTime - History) drop++;
        if (drop > 0)
        {
            Array.Copy(_buffer, drop, _buffer, 0, _count - drop);
            _count -= drop;
        }

        if (_easeLeft > 0f)
        {
            _easeLeft -= frameDt;
            var share = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(_easeLeft / EaseTime));
            pos += _easeOffset * share;
            rot = Quaternion.Slerp(Quaternion.identity, _easeTurn, share) * rot;
        }
        Apply(pos, rot);
        Moved?.Invoke();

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

    /// <summary>
    /// The position and speed at a moment on the snapshots' time line. Returns the index of the snapshot before it:
    /// the newest one when the position is extrapolated, -1 when the moment is older than all of them.
    /// </summary>
    [HideFromIl2Cpp]
    private int Sample(double time, out Vector3 pos, out Quaternion rot, out Vector3 vel)
    {
        ref var newest = ref _buffer[_count - 1];
        if (_count == 1 || time >= newest.Time)
        {
            var ahead = (float)(time - newest.Time);
            pos = newest.WorldPos + newest.Vel * Mathf.Clamp(ahead, 0f, MaxExtrapolation);
            rot = newest.Rot;
            vel = ahead < MaxExtrapolation ? newest.Vel : Vector3.zero; // it waits there for the next packet
            return _count - 1;
        }

        if (time <= _buffer[0].Time)
        {
            pos = _buffer[0].WorldPos;
            rot = _buffer[0].Rot;
            vel = Vector3.zero;
            return -1;
        }

        var i = _count - 2;
        while (i > 0 && _buffer[i].Time > time) i--;
        ref var a = ref _buffer[i];
        ref var b = ref _buffer[i + 1];
        var span = (float)(b.Time - a.Time);
        var t = Mathf.Clamp01((float)(time - a.Time) / span);
        pos = Hermite(a.WorldPos, a.Vel * span, b.WorldPos, b.Vel * span, t);
        rot = Quaternion.Slerp(a.Rot, b.Rot, t);
        vel = Vector3.Lerp(a.Vel, b.Vel, t);
        return i;
    }

    /// <summary>
    /// Where the object is shown at the given local time (FrameClock seconds), in world space, and its speed
    /// at that moment. False until the first position has arrived.
    /// </summary>
    [HideFromIl2Cpp]
    internal bool TryGetPose(double localTime, out Vector3 worldPos, out Quaternion rot, out Vector3 velocity)
    {
        if (_tow != null && _tow.TryGetTowedPose(localTime, out worldPos, out rot, out velocity)) return true;
        if (_count == 0)
        {
            worldPos = velocity = Vector3.zero;
            rot = Quaternion.identity;
            return false;
        }
        Sample(localTime - _delay, out worldPos, out rot, out velocity);
        return true;
    }

    private void Apply(Vector3 worldPos, Quaternion rot)
    {
        _shownPos = worldPos;
        _shownRot = rot;
        if (Local)
        {
            transform.localPosition = worldPos;
            transform.localRotation = rot;
            return;
        }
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
