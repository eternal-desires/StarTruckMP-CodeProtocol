using NodeCanvas.StateMachines;
using StarTruckMP.Client.Interaction;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using UnityEngine;
using Quaternion = UnityEngine.Quaternion;
using Vector3 = UnityEngine.Vector3;

namespace StarTruckMP.Client.Characters;

/// <summary>Tells the others what our character does: where it stands, sits or floats and where it looks.</summary>
internal sealed class PoseSender
{
    private const double SendInterval = 0.05, Heartbeat = 1.0; // seconds
    private const float MinMove = 0.01f, MinTurn = 1f;         // metres, degrees
    private const float EyesAbove = 0.9f;
    private const float HeadTurn = 35f;      // degrees the head turns before the feet follow
    private const float HeadRange = 1.5f;    // metres; a camera farther away is not our eyes but a map or a cutscene

    private readonly Boarding _boarding;
    private PlayerPoseCmd _last;
    private Vector3 _lastPosition;
    private Quaternion _lastRotation;
    private float _bodyYaw, _lookYaw, _lookPitch;
    private double _nextSend;
    private FSMOwner _states;

    internal PoseSender(Boarding boarding) => _boarding = boarding;

    internal void Reset() => _last = null;

    internal void Tick()
    {
        var now = FrameClock.Now;
        if (now < _nextSend || !Network.IsConnected || PlayerState.Player == null || PlayerState.Truck == null || PlayerLocation.instance == null) return;
        _nextSend = now + SendInterval;

        var pose = Sample(out var position, out var rotation);
        pose.Time = now;

        var same = _last != null && _last.Vehicle == pose.Vehicle;
        var elapsed = same ? (float)(now - _last.Time) : 0f;
        if (same && _last.State == pose.State && _last.HeldItem == pose.HeldItem && elapsed < Heartbeat &&
            (position - _lastPosition).sqrMagnitude < MinMove * MinMove && Quaternion.Angle(rotation, _lastRotation) < MinTurn &&
            Mathf.Abs(pose.LookYaw - _last.LookYaw) < MinTurn && Mathf.Abs(pose.LookPitch - _last.LookPitch) < MinTurn) return;

        if (same && elapsed is > 0.001f and < 0.5f) pose.Velocity = ((position - _lastPosition) / elapsed).ToShared();
        pose.Position = position.ToShared();
        pose.Rotation = rotation.ToShared();
        _last = pose;
        _lastPosition = position;
        _lastRotation = rotation;
        Network.SendServerMessage(pose, PacketType.PlayerPose);
    }

    private PlayerPoseCmd Sample(out Vector3 position, out Quaternion rotation)
    {
        var held = Items.Held;
        var pose = new PlayerPoseCmd { HeldItem = held != null ? held.catalogueId ?? "" : "" };
        var player = PlayerState.Player.transform;
        var frame = _boarding.IsAboard ? _boarding.Frame : PlayerState.Truck.transform;

        if (PlayerLocation.instance.playerInSeat.Get())
        {
            // The game leaves the player object where they stood before sitting down.
            pose.State = PoseState.Seated;
            pose.Vehicle = Network.NetId;
            frame = PlayerState.Truck.transform;
            position = frame.InverseTransformPoint(TruckSeat.GetHeadScenePosition()) + Vector3.down * EyesAbove;
            rotation = Quaternion.identity;
            var eyes = frame.TransformPoint(position + Vector3.up * EyesAbove);
            if (TryLook(frame, eyes, out var yaw, out var pitch)) (_lookYaw, _lookPitch) = (yaw, pitch);
            pose.LookYaw = _lookYaw;
            pose.LookPitch = _lookPitch;
            _bodyYaw = 0f;
            return pose;
        }

        var inTruck = Boarding.IsPlayerInTruck || _boarding.IsAboard;
        var inAirlock = _boarding.IsInAirlock || InAirlock();
        if (!inTruck && !inAirlock)
        {
            pose.State = PoseState.SpaceWalk;
            pose.Vehicle = -1;
            position = NetCoords.ToWorld(player.position);
            rotation = FloatRotation(player, null);
            return pose;
        }

        pose.Vehicle = _boarding.IsAboard ? _boarding.HostId : Network.NetId;
        position = frame.InverseTransformPoint(player.position);
        if (inAirlock)
        {
            pose.State = PoseState.SpaceWalk;
            rotation = FloatRotation(player, frame);
            return pose;
        }

        pose.State = PoseState.Walking;
        if (TryLook(frame, player.position + frame.up * EyesAbove, out var lookYaw, out var lookPitch))
        {
            _lookPitch = lookPitch;
            // Standing still only the head turns at first; walking, the body faces the same way.
            var turn = Mathf.DeltaAngle(_bodyYaw, lookYaw);
            var moving = _last is { State: PoseState.Walking } && (position - _lastPosition).sqrMagnitude > MinMove * MinMove;
            if (moving) _bodyYaw += turn * 0.4f;
            else if (Mathf.Abs(turn) > HeadTurn) _bodyYaw += turn - Mathf.Sign(turn) * HeadTurn;
            _bodyYaw = Mathf.DeltaAngle(0f, _bodyYaw);
            _lookYaw = Mathf.DeltaAngle(_bodyYaw, lookYaw);
        }
        rotation = Quaternion.Euler(0f, _bodyYaw, 0f);
        pose.LookYaw = _lookYaw;
        pose.LookPitch = _lookPitch;
        return pose;
    }

    /// <summary>In the airlock on the way in or out, floating rather than walking.</summary>
    private bool InAirlock()
    {
        if (_states == null) _states = PlayerState.Player.GetComponent<FSMOwner>();
        return _states != null && _states.currentRootStateName is { } state && state.StartsWith("Airlock", System.StringComparison.Ordinal);
    }

    private static Quaternion FloatRotation(Transform player, Transform frame)
    {
        var camera = Camera.main;
        var rotation = camera != null && (camera.transform.position - player.position).sqrMagnitude < HeadRange * HeadRange * 2f
            ? camera.transform.rotation
            : player.rotation;
        return frame != null ? Quaternion.Inverse(frame.rotation) * rotation : rotation;
    }

    private static bool TryLook(Transform frame, Vector3 eyes, out float yaw, out float pitch)
    {
        yaw = pitch = 0f;
        var camera = Camera.main;
        if (camera == null || (camera.transform.position - eyes).sqrMagnitude > HeadRange * HeadRange) return false;
        var forward = frame.InverseTransformDirection(camera.transform.forward);
        yaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
        pitch = -Mathf.Asin(Mathf.Clamp(forward.y, -1f, 1f)) * Mathf.Rad2Deg;
        return true;
    }
}