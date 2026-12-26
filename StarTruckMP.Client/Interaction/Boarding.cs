using System;
using Cinemachine;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Shared.Cmd;
using UnityEngine;

namespace StarTruckMP.Client.Interaction;

/// <summary>
/// Being aboard another player's truck.
///
/// The game simulates walking in a truck in a separate copy of the cabin that never moves, and then shows
/// the player at the same place in the real truck. All trucks have the same cabin, so a visit only takes
/// telling the game to show us in the other truck. That truck has no inside here, so it gets a copy of ours.
/// The way in and out is the game's own airlock sequence, moved over to the other truck in the same way
/// (see Airlock_Patch), and so are the door buttons and the airlock lever (see CabinDoors).
/// </summary>
internal sealed class Boarding
{
    // In the truck's own axes.
    private static readonly Vector3 HatchOutside = new(0f, 9.4f, -7.4f), AirlockInside = new(0f, 6.6f, -6.9f);
    private const float HatchRange = 14f, HatchRangeWhenAccepted = 45f, AirlockRange = 3f;
    private const double SequenceTimeout = 10.0; // seconds; the airlock takes about three

    private enum Phase { Home, Entering, Aboard, Leaving }

    private static Boarding _active; // for the patch
    private static int _patchDepth;

    private readonly Interactions _interactions;
    private Phase _phase;
    private double _phaseStarted;
    private NetworkEventsComponent.RemotePlayer _host;
    private InteriorCopy _interior;
    private CabinDoors _doors;
    private Transform _ownEyes, _eyes; // see Look
    private CinemachineVehiclePOV _pointOfView;
    private bool _failsafeStopped;

    internal Boarding(Interactions interactions)
    {
        _interactions = interactions;
        _active = this;
    }

    /// <summary>We are shown in another truck, on the way in or out included.</summary>
    internal bool IsAboard => _phase != Phase.Home;

    /// <summary>For the patches: we are in another truck, not on the way in or out.</summary>
    internal static bool IsVisiting => _active is { _phase: Phase.Aboard };

    /// <summary>For the patches: our own truck is about to be towed to a recovery bay, with us in it.</summary>
    internal static void OwnTruckRecovers()
    {
        if (_active is { IsAboard: true }) _active._interactions.EndVisit();
    }

    /// <summary>Whose truck we are aboard, or -1.</summary>
    internal int HostId => IsAboard ? _host.NetId : -1;

    /// <summary>The truck we are aboard. Its axes are the same as those of our own truck.</summary>
    internal Transform Frame { get; private set; }

    /// <summary>On the way in or out, floating rather than walking.</summary>
    internal bool IsInAirlock => _phase is Phase.Entering or Phase.Leaving;

    internal static bool IsPlayerInTruck => PlayerLocation.instance != null && PlayerLocation.instance.playerInTruck.Get();

    private static bool IsWearingSuit => PlayerSpaceWalk.instance != null && PlayerSpaceWalk.instance.wearingSuitBinding.Get();

    internal bool IsAtAirlock => _phase == Phase.Aboard && PlayerState.Player != null && Frame != null &&
                                 (Frame.InverseTransformPoint(PlayerState.Player.transform.position) - AirlockInside).sqrMagnitude < AirlockRange * AirlockRange;

    /// <summary>How far we float from the hatch of a truck, or infinity when it can't be boarded.</summary>
    internal float DistanceToHatch(NetworkEventsComponent.RemotePlayer player)
    {
        if (player.Vehicle == null || PlayerState.Player == null || !player.HasTruckState || IsPlayerInTruck || IsAboard) return float.PositiveInfinity;
        return Vector3.Distance(player.Vehicle.TransformPoint(HatchOutside), PlayerState.Player.transform.position);
    }

    internal bool CanBoard(NetworkEventsComponent.RemotePlayer player) => DistanceToHatch(player) < HatchRange;

    /// <summary>They let us in. False when we drifted away in the meantime.</summary>
    internal bool Enter(NetworkEventsComponent.RemotePlayer host)
    {
        if (!(DistanceToHatch(host) < HatchRangeWhenAccepted) || GrabController.instance == null) return false;
        _host = host;
        SetPhase(Phase.Entering);
        Attach(host.Vehicle);
        GrabController.instance.onEnterTruck.Invoke(null);
        App.Log.LogInfo($"[Boarding] Entering the truck of player {host.NetId}");
        return true;
    }

    /// <summary>Goes out through the airlock. Needs nobody's permission, and works whatever the doors do.</summary>
    internal void Leave()
    {
        if (_phase != Phase.Aboard || GrabController.instance == null) return;
        if (!IsWearingSuit)
        {
            SendHome();
            return;
        }
        SetPhase(Phase.Leaving);
        GrabController.instance.onExitTruck.Invoke(null);
    }

    /// <summary>Straight back to the driver's seat of our own truck, from wherever we are.</summary>
    internal void SendHome()
    {
        if (!IsAboard) return;
        App.Log.LogInfo("[Boarding] Back to our own truck");
        Detach();
        PlayerLocation.instance?.failsafePutPlayerInTruckEvent.Invoke(null);
    }

    internal void Tick()
    {
        if (!IsAboard) return;
        if (PlayerState.Truck == null || PlayerState.Player == null)
        {
            // Back in the main menu; the game threw everything away itself.
            _failsafeStopped = false;
            Detach();
            return;
        }
        if (_host.Vehicle == null)
        {
            _interactions.EndVisit();
            return;
        }
        if (Frame != _host.Vehicle) Attach(_host.Vehicle); // their truck was rebuilt, for example with other cargo
        _interior?.Mirror();

        var inTruck = IsPlayerInTruck;
        if (_phase == Phase.Entering && inTruck) SetPhase(Phase.Aboard);
        else if (_phase == Phase.Leaving && !inTruck) FinishLeaving();
        else if (_phase == Phase.Aboard && !inTruck) _interactions.EndVisit(); // the game moved us
        else if (_phase is Phase.Entering or Phase.Leaving && FrameClock.Now - _phaseStarted > SequenceTimeout)
        {
            App.Log.LogWarning($"[Boarding] The airlock got stuck while {_phase}");
            _interactions.EndVisit();
        }
    }

    private void SetPhase(Phase phase)
    {
        _phase = phase;
        _phaseStarted = FrameClock.Now;
    }

    private void FinishLeaving()
    {
        // The game pushes us off with the speed of our own truck, which may be parked somewhere.
        var body = PlayerState.Player.GetComponent<Rigidbody>();
        var own = PlayerState.Truck.GetComponent<Rigidbody>();
        var theirs = Vector3.zero;
        _host.TruckMover?.TryGetPose(FrameClock.Now, out _, out _, out theirs);
        var turn = Frame.rotation * Quaternion.Inverse(PlayerState.Truck.transform.rotation);
        if (body != null && !body.isKinematic)
            body.velocity = theirs + turn * (body.velocity - (own != null ? own.velocity : Vector3.zero));
        Detach();
        _interactions.VisitLeft();
    }

    #region Being shown in the other truck

    private void Attach(Transform frame)
    {
        if (_host.TruckMover != null) _host.TruckMover.Moved = MoveAlong;
        Frame = frame;
        ShowIn(frame);
        if (PlayerLocation.instance != null && !_failsafeStopped)
        {
            // It would put us back as soon as we are more than a few metres from our own truck.
            PlayerLocation.instance.StopAllCoroutines();
            _failsafeStopped = true;
        }
        DestroyInterior();
        var own = PlayerState.Truck.transform;
        _doors ??= new CabinDoors(own);
        _interior = new InteriorCopy(own, frame, _doors.Movers);
    }

    private void Detach()
    {
        if (_host?.TruckMover != null) _host.TruckMover.Moved = null;
        var from = Frame;
        _phase = Phase.Home;
        _host = null;
        Frame = null;
        DestroyInterior();
        _doors?.Restore();
        _doors = null;
        if (PlayerState.Truck == null || PlayerLocation.instance == null) return;

        ShowIn(PlayerState.Truck.transform);
        _interactions.Items.BringHome(from);
        if (!_failsafeStopped) return;
        _failsafeStopped = false;
        PlayerLocation.instance.StartCoroutine(PlayerLocation.instance.FailsafePlayerOutsideTruckCheck());
    }

    private void DestroyInterior()
    {
        _interior?.Destroy();
        _interior = null;
    }

    private void ShowIn(Transform vehicle)
    {
        var tracker = PlayerWalk.instance != null ? PlayerWalk.instance.physicsTracker : null;
        if (tracker == null) return;
        tracker._worldVehicle = vehicle;
        if (tracker.twin != null) tracker.twin.worldVehicle = vehicle;

        if (_pointOfView == null)
        {
            var camera = PlayerWalk.instance.walkingCamera;
            _pointOfView = camera != null ? camera.GetComponentInChildren<CinemachineVehiclePOV>(true) : null;
        }
        if (_pointOfView != null) _pointOfView.vehicleTransform = vehicle;
    }

    /// <summary>
    /// The other truck was moved for this frame: take everything in it along right away. The game does this at
    /// a moment that suits our own truck, which would leave us a frame behind and make the cabin shake.
    /// </summary>
    private void MoveAlong()
    {
        if (_phase != Phase.Aboard) return;
        PhysicsTracker.ForceUpdateAll();
        GrabbableTracker.ForceSyncPositions();
    }

    #endregion

    #region Doors

    /// <summary>
    /// The game is about to find out what we look at. The copy of the cabin around us has nothing to click on, so
    /// when there is a door button or the lever in front of us, the game looks from the same place in our own truck.
    /// </summary>
    internal static void BeforeLook(InteractRaycaster raycaster) => _active?.Look(raycaster);

    internal static void AfterLook(InteractRaycaster raycaster)
    {
        if (_active?._eyes == null) return;
        raycaster.cameraTransform = _active._eyes;
        _active._eyes = null;
    }

    /// <summary>The way out stays usable, also while the tutorial allows only what it is talking about.</summary>
    internal static bool IsWayOut(InteractTarget target) => _active is { _phase: Phase.Aboard, _doors: { } doors } && doors.Contains(target);

    private void Look(InteractRaycaster raycaster)
    {
        if (_phase != Phase.Aboard || _doors == null || Frame == null || PlayerState.Truck == null) return;
        var eyes = raycaster.cameraTransform;
        if (eyes == null) return;
        var own = PlayerState.Truck.transform;
        var position = own.TransformPoint(Frame.InverseTransformPoint(eyes.position));
        var rotation = own.rotation * Quaternion.Inverse(Frame.rotation) * eyes.rotation;
        if (!Physics.Raycast(position, rotation * Vector3.forward, out var hit, raycaster.range, raycaster.layers) ||
            !_doors.Contains(hit.collider.GetComponentInParent<InteractTarget>())) return;

        if (_ownEyes == null)
        {
            _ownEyes = new GameObject("StarTruckMP_Eyes").transform;
            _ownEyes.SetParent(own, false);
        }
        _ownEyes.SetPositionAndRotation(position, rotation);
        _eyes = eyes;
        raycaster.cameraTransform = _ownEyes;
    }

    #endregion

    #region Airlock

    /// <summary>The airlock lets us out: somebody pulled the lever.</summary>
    internal static void LaunchStarts()
    {
        if (_active is { _phase: Phase.Aboard }) _active.SetPhase(Phase.Leaving);
    }

    /// <summary>
    /// The game's airlock sequence moves the player relative to our own truck. Around each of its steps the
    /// player is put at the same place there, and brought back afterwards.
    /// </summary>
    internal static void BeforeAirlockStep()
    {
        if (_patchDepth++ == 0) _active?.Shift(true);
    }

    internal static void AfterAirlockStep()
    {
        if (--_patchDepth == 0) _active?.Shift(false);
    }

    private void Shift(bool toOwnTruck)
    {
        if (_phase is not (Phase.Entering or Phase.Leaving) || Frame == null || PlayerState.Truck == null || PlayerState.Player == null) return;
        var own = PlayerState.Truck.transform;
        var (from, to) = toOwnTruck ? (Frame, own) : (own, Frame);
        var player = PlayerState.Player.transform;
        var position = to.TransformPoint(from.InverseTransformPoint(player.position));
        var rotation = to.rotation * Quaternion.Inverse(from.rotation) * player.rotation;
        player.SetPositionAndRotation(position, rotation);
    }

    #endregion
}