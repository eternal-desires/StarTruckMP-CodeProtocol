using System.Collections.Generic;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;
using UnityEngine;
using Quaternion = UnityEngine.Quaternion;
using Vector3 = UnityEngine.Vector3;

namespace StarTruckMP.Client.Interaction;

/// <summary>
/// One truck pulling another. The game of the player who pulls works out where the other truck is behind
/// it; everybody shows it there, relative to where they see the pulling truck, so the two never drift apart.
/// </summary>
internal sealed class TowLink
{
    private const float Settle = 12f; // how fast the shown place follows the newest one, per second

    internal readonly int Tower, Towed;
    internal double LastUpdate = FrameClock.Now;

    private readonly NetworkEventsComponent.RemotePlayer _tower; // null when it is us
    private Vector3 _position, _newPosition;
    private Quaternion _rotation = Quaternion.identity, _newRotation = Quaternion.identity;
    private double _steppedAt;

    internal bool HasPlace { get; private set; }
    internal GameObject Beam;

    internal TowLink(int tower, int towed, NetworkEventsComponent.RemotePlayer towerPlayer)
    {
        Tower = tower;
        Towed = towed;
        _tower = towerPlayer;
    }

    /// <summary>The place of the towed truck in the axes of the one that pulls it.</summary>
    internal void SetPlace(Vector3 position, Quaternion rotation, bool rightAway)
    {
        _newPosition = position;
        _newRotation = rotation;
        LastUpdate = FrameClock.Now;
        if (HasPlace && !rightAway) return;
        HasPlace = true;
        _position = position;
        _rotation = rotation;
    }

    internal bool TryGetTowerPose(double time, out Vector3 worldPos, out Quaternion rotation, out Vector3 velocity)
    {
        worldPos = velocity = Vector3.zero;
        rotation = Quaternion.identity;
        if (_tower != null) return _tower.TruckMover != null && _tower.TruckMover.TryGetPose(time, out worldPos, out rotation, out velocity);
        if (PlayerState.Truck == null) return false;
        PlayerState.Truck.transform.GetPositionAndRotation(out var scenePos, out rotation);
        worldPos = NetCoords.ToWorld(scenePos);
        var body = PlayerState.Truck.GetComponent<Rigidbody>();
        if (body != null) velocity = body.velocity;
        return true;
    }

    internal bool TryGetTowedPose(double time, out Vector3 worldPos, out Quaternion rotation, out Vector3 velocity)
    {
        worldPos = velocity = Vector3.zero;
        rotation = Quaternion.identity;
        if (!HasPlace || !TryGetTowerPose(time, out var towerPos, out var towerRot, out velocity)) return false;

        var now = FrameClock.Now;
        if (now > _steppedAt)
        {
            var share = 1f - Mathf.Exp(-Settle * Mathf.Min((float)(now - _steppedAt), 0.2f));
            _position = Vector3.Lerp(_position, _newPosition, share);
            _rotation = Quaternion.Slerp(_rotation, _newRotation, share);
            _steppedAt = now;
        }
        worldPos = towerPos + towerRot * _position;
        rotation = towerRot * _rotation;
        return true;
    }
}

/// <summary>Taking other trucks in tow with the maglock, being towed, and showing others who do.</summary>
internal sealed class Towing
{
    // In a truck's own axes: the maglock at the back, and where the other truck's nose ends up behind it.
    private static readonly Vector3 Maglock = new(0f, 4.85f, -13.65f), Hook = new(0f, 0f, -19.5f);
    private static readonly Vector3 Nose = new(0f, 0f, 14.2f), NoseBeam = new(0f, 3.4f, 13.4f);
    private const float NoseToPivot = 19f;       // the towed truck turns around a point behind its middle
    private const float MaxBend = 45f;           // degrees between the two trucks
    private const float Straighten = 0.35f;      // how fast it swings back in line by itself, per second
    private const float PullInTime = 5f;         // seconds until it hangs behind us
    private const float Range = 55f, MaxSpeedApart = 15f;
    private const double SendInterval = 0.05, LinkTimeout = 2.0, StartTimeout = 6.0;

    private readonly Interactions _interactions;
    private readonly NetworkEventsComponent _net;
    private readonly Dictionary<int, TowLink> _links = new(); // by the towed player
    private TowLink _mine;                                    // we pull or are pulled

    private Vector3 _pivot, _startPosition;                   // of the truck we pull; world space, and relative to ours
    private Quaternion _startRotation;
    private Vector3 _up;
    private float _pulledIn;
    private double _nextSend;
    private bool _held;                                       // our truck is out of the physics while it is towed
    private Vector3 _towSpeed;

    internal Towing(Interactions interactions, NetworkEventsComponent net)
    {
        _interactions = interactions;
        _net = net;
    }

    internal bool IsActive => _mine != null;
    internal bool IsPulling => _mine != null && _mine.Tower == Network.NetId;
    internal bool IsPulled => _mine != null && _mine.Towed == Network.NetId;
    internal int PartnerId => _mine == null ? -1 : IsPulling ? _mine.Towed : _mine.Tower;

    /// <summary>The truck behind us that we could take in tow, or null.</summary>
    internal NetworkEventsComponent.RemotePlayer FindCandidate()
    {
        var truck = StarTruck.instance;
        if (IsActive || truck == null || truck.HitchedTrailersCount > 0 || truck.IsDocked || !PlayerLocation.instance.playerInSeat.Get()) return null;
        var own = truck.transform;
        var speed = truck.velocity;

        NetworkEventsComponent.RemotePlayer best = null;
        var bestDistance = Range;
        foreach (var player in _net.Players)
        {
            if (!player.CanInteract || player.Vehicle == null || !player.HasTruckState || player.TrailerCount > 0 || _links.ContainsKey(player.NetId)) continue;
            var local = own.InverseTransformPoint(player.Vehicle.position);
            var distance = (local - Maglock).magnitude;
            if (local.z > Maglock.z || distance > bestDistance || (player.TruckVel - speed).magnitude > MaxSpeedApart) continue;
            best = player;
            bestDistance = distance;
        }
        return best;
    }

    /// <summary>Both agreed. False when it isn't possible any more.</summary>
    internal bool Start(int tower, int towed)
    {
        var other = _net.Find(tower == Network.NetId ? towed : tower);
        var truck = StarTruck.instance;
        if (_mine != null || truck == null || truck.IsDocked || truck.HitchedTrailersCount > 0 || other?.TruckMover == null || !other.HasTruckState) return false;

        Remove(towed);
        _mine = _links[towed] = new TowLink(tower, towed, tower == Network.NetId ? null : other);
        if (IsPulling)
        {
            var own = truck.transform;
            var theirs = other.TruckObj.transform;
            _startPosition = Quaternion.Inverse(own.rotation) * (theirs.position - own.position);
            _startRotation = Quaternion.Inverse(own.rotation) * theirs.rotation;
            _pivot = NetCoords.ToWorld(own.position + own.rotation * (Hook + Vector3.back * NoseToPivot));
            _up = own.up;
            _pulledIn = 0f;
            _mine.SetPlace(_startPosition, _startRotation, true);
            other.TruckMover.Tow = _mine;
        }
        App.Log.LogInfo($"[Tow] Player {tower} tows player {towed}");
        return true;
    }

    internal void Stop()
    {
        if (_mine != null) Remove(_mine.Towed);
    }

    private void Remove(int towed)
    {
        if (!_links.Remove(towed, out var link)) return;
        if (link.Beam != null) Object.Destroy(link.Beam);
        if (_net.Find(towed) is { TruckMover: not null } player) player.TruckMover.Tow = null;
        if (link != _mine) return;
        _mine = null;
        SetHeld(false);
        App.Log.LogInfo("[Tow] Released");
    }

    internal void Reset()
    {
        foreach (var towed in new List<int>(_links.Keys)) Remove(towed);
    }

    internal void Forget(int netId)
    {
        foreach (var link in new List<TowLink>(_links.Values))
            if (link.Tower == netId || link.Towed == netId) Remove(link.Towed);
    }

    internal void Handle(TowPositionDto dto)
    {
        if (dto.Tower == Network.NetId || dto.Position == null) return;
        var towed = dto.Position.Target;
        if (!_links.TryGetValue(towed, out var link) || link.Tower != dto.Tower)
        {
            if (towed == Network.NetId || _net.Find(dto.Tower) is not { } tower) return; // ours only after we agreed
            Remove(towed);
            link = _links[towed] = new TowLink(dto.Tower, towed, tower);
        }
        link.SetPlace(dto.Position.Position.ToUnity(), dto.Position.Rotation.ToUnity(), false);
    }

    internal void Tick()
    {
        foreach (var link in new List<TowLink>(_links.Values))
        {
            if (link != _mine && FrameClock.Now - link.LastUpdate > LinkTimeout)
            {
                Remove(link.Towed);
                continue;
            }
            if (link.Towed != Network.NetId && _net.Find(link.Towed) is { TruckMover: not null } towed) towed.TruckMover.Tow = link;
        }

        if (_mine != null)
        {
            var truck = StarTruck.instance;
            var partner = _net.Find(PartnerId);
            var stale = IsPulled && FrameClock.Now - _mine.LastUpdate > (_mine.HasPlace ? LinkTimeout : StartTimeout);
            if (truck == null || partner?.TruckObj == null || truck.IsDocked || truck.HitchedTrailersCount > 0 || partner.TrailerCount > 0 || stale)
                _interactions.EndTow();
            else if (IsPulling) Pull(truck.transform);
            else FollowTower(truck);
        }
        foreach (var link in _links.Values) UpdateBeam(link);
    }

    /// <summary>
    /// The towed truck behaves like a trailer: its nose stays behind our maglock and the rest follows the
    /// nose. That can't jam or tear the way a physical joint between two games could.
    /// </summary>
    private void Pull(Transform own)
    {
        var dt = Mathf.Min(Time.deltaTime, 0.1f);
        var position = NetCoords.ToWorld(own.position);
        var rotation = own.rotation;
        var hook = position + rotation * Hook;
        var straight = rotation * Vector3.forward;

        var along = hook - _pivot;
        var forward = along.sqrMagnitude > 1f && along.sqrMagnitude < 1e6f ? along.normalized : straight; // far off after a jump
        forward = Vector3.RotateTowards(straight, forward, MaxBend * Mathf.Deg2Rad, 0f);
        forward = Vector3.Slerp(forward, straight, 1f - Mathf.Exp(-Straighten * dt));
        _pivot = hook - forward * NoseToPivot;
        _up = Vector3.Slerp(_up, rotation * Vector3.up, 1f - Mathf.Exp(-1.5f * dt));

        var towedRotation = Quaternion.LookRotation(forward, _up);
        var towedPosition = hook - towedRotation * Nose;
        var toOwn = Quaternion.Inverse(rotation);
        var localPosition = toOwn * (towedPosition - position);
        var localRotation = toOwn * towedRotation;

        if (_pulledIn < 1f)
        {
            _pulledIn += dt / PullInTime;
            var share = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(_pulledIn));
            localPosition = Vector3.Lerp(_startPosition, localPosition, share);
            localRotation = Quaternion.Slerp(_startRotation, localRotation, share);
        }
        _mine.SetPlace(localPosition, localRotation, true);

        if (FrameClock.Now < _nextSend) return;
        _nextSend = FrameClock.Now + SendInterval;
        Network.SendServerMessage(new TowPositionCmd
        {
            Target = _mine.Towed, Time = FrameClock.Now, Position = localPosition.ToShared(), Rotation = localRotation.ToShared()
        }, PacketType.TowPosition);
    }

    private void FollowTower(StarTruck truck)
    {
        if (!_mine.TryGetTowedPose(FrameClock.Now, out var worldPos, out var rotation, out var velocity)) return;
        SetHeld(true);
        _towSpeed = velocity;
        var position = NetCoords.ToScene(worldPos);
        truck.transform.SetPositionAndRotation(position, rotation);
        var body = truck.physics != null ? truck.physics.rb : null;
        if (body != null)
        {
            body.position = position;
            body.rotation = rotation;
        }
        // We sit in it; see Boarding.MoveAlong.
        PhysicsTracker.ForceUpdateAll();
        GrabbableTracker.ForceSyncPositions();
    }

    private void SetHeld(bool held)
    {
        if (_held == held) return;
        _held = held;
        var truck = StarTruck.instance;
        if (truck == null) return;
        truck.SetKinematic(held);
        if (!held && !truck.IsDocked) truck.ForceVelocity(_towSpeed); // roll on instead of stopping dead
    }

    /// <summary>The game's own maglock beam, between the two trucks.</summary>
    private void UpdateBeam(TowLink link)
    {
        if (link.Beam != null || !link.HasPlace || StarTruck.instance == null) return;
        var tower = _net.GetVehicle(link.Tower);
        var towed = _net.GetVehicle(link.Towed);
        var source = StarTruck.instance.GetComponentInChildren<MaglockHitchVFX>(true);
        if (tower == null || towed == null || source == null) return;

        link.Beam = Object.Instantiate(source.gameObject, tower);
        link.Beam.name = "StarTruckMP_TowBeam";
        link.Beam.transform.localPosition = Maglock;
        link.Beam.transform.localRotation = Quaternion.identity;
        link.Beam.SetActive(true);
        link.Beam.GetComponent<MaglockHitchVFX>().Activate(tower, tower.TransformPoint(Maglock), towed, towed.TransformPoint(NoseBeam));
    }
}