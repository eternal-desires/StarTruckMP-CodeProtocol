using System;
using System.Collections.Generic;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Patches;
using UnityEngine;
using Object = UnityEngine.Object;

namespace StarTruckMP.Client.Synchronization;

/// <summary>
/// The solid shape of one remote truck and its trailers, used while the server allows collisions.
///
/// Every client only decides about its own truck. For the others there is an invisible body with the
/// weight of a real truck that is steered along the network position: in a crash both sides share the
/// momentum like two of the game's trucks would, and the body then finds its way back with limited
/// force while the other player's game works out the same crash for their truck. (A body that is simply
/// moved along acts like a wall instead, with twice the push and twice the hull damage.)
///
/// The bodies are separate from the visible truck, which is moved every frame, while physics needs
/// steady steps. They have no tag and no game scripts, so loading zones and gates ignore them.
///
/// A body only turns solid once it is clear of our truck. It would otherwise throw us aside when a
/// player appears on top of us, a ghost turns solid again, or the server switches collisions on.
/// </summary>
internal sealed class RemoteTruckBody
{
    // The game's own truck weight. Trailers get it too (they weigh 100 t): on its own a trailer would be
    // shoved aside, but it is hitched to a truck that holds it back.
    private const float Mass = 500000f;
    private const float SolidRange = 200f;       // metres; no need to be solid far away from our truck
    private const float ClearMargin = 0.5f;      // metres of free space needed before turning solid
    private const float StuckOverlap = -4f;      // overlapping by this much is not a normal crash...
    private const float StuckTime = 0.75f;       // ...and after this long the truck lets go of us
    private const float CabJump = 1.5f, TrailerJump = 4f; // metres off the expected path in one physics step
    private const float LostDistance = 6f;       // metres; knocked this far off the path, start over from it

    // Steering after a crash: no more than a truck's engines could do.
    private const float ContactTime = 0.5f;      // seconds
    private const float ContactAcceleration = 40f, ContactSpin = 4f; // m/s2, rad/s2

    // The body moves at the speed the other player reports, plus a little to stay on the path. Never more:
    // whatever is added is felt as extra speed in a crash. At high speed it needs more, because the game's
    // physics loses time when frames are slow and the body has to make up for that.
    private const float Pull = 6f;               // how fast the distance to the path is closed, per second
    private const float MaxPull = 3f, MaxPullPerSpeed = 0.2f; // m/s, and part of the truck's speed
    private const float MaxSpin = 2f;            // rad/s

    // A trailer's place behind its truck is averaged: the visible one lags by up to a frame's movement,
    // and in a stalling game that would look like sudden speed.
    private const float FollowTime = 0.1f, SwingTime = 0.2f; // seconds, for its place and for its speed
    private const float LongFrame = 0.15f;       // seconds; how far behind the visible trailer can be

    /// <summary>One rigid piece: the cab or a trailer.</summary>
    private sealed class Part
    {
        internal GameObject Object;
        internal Rigidbody Body;
        internal Rigidbody Source;      // trailers: the visible trailer this one follows
        internal Transform SourceRoot;  // trailers: where the game puts the container model
        internal BoxCollider Shape;     // trailers: resized once the container model has loaded
        internal bool Measured;
        internal Vector3 Center, Half;
        internal Vector3 WorldPos;      // where it should be, in world space (survives floating-origin shifts)
        internal Quaternion Rotation;
        internal bool Placed;
        internal Vector3 SetVelocity;   // what we told it last step; a crash makes it differ
        internal Vector3 Offset;        // trailers: place in the truck's own axes...
        internal Quaternion Twist;      // ...and rotation
        internal Vector3 Arm, Swing;    // trailers: the same place in world axes, and how fast it changes
        internal float Contact;         // seconds left of steering with limited force
        internal Collider[] Colliders;
    }

    private static readonly List<RemoteTruckBody> SolidOnes = new();

    private readonly GameObject _truck;
    private readonly RemoteTransformComponent _mover;
    private readonly List<Part> _parts = new();
    private readonly List<Box> _boxes = new();
    private double _nextMeasure;
    private float _stuckFor;
    private bool _active;

    /// <summary>Set by ghost mode: the truck can be driven through whatever the server's collision rule is.</summary>
    internal bool Ghost;

    /// <summary>Whether our truck can hit this one right now.</summary>
    internal bool Solid { get; private set; }

    /// <param name="truck">The visible remote truck, already carrying its trailer slots.</param>
    /// <param name="mover">The component that moves it.</param>
    /// <param name="offset">Where the visible body sits on the truck object.</param>
    internal RemoteTruckBody(GameObject truck, RemoteTransformComponent mover, Vector3 offset)
    {
        _truck = truck;
        _mover = mover;

        var cab = NewPart(truck.name + "_Body");
        cab.Center = LocalTruck.CabCenter + offset;
        cab.Half = LocalTruck.CabHalf;
        if (!CopyCabShape(cab.Object.transform, offset))
        {
            var box = cab.Object.AddComponent<BoxCollider>();
            box.center = cab.Center;
            box.size = cab.Half * 2f;
        }

        foreach (var slot in truck.GetComponentsInChildren<AIVehicleContainerSlot>(true))
        {
            var body = slot.m_rigidBody != null ? slot.m_rigidBody : slot.GetComponent<Rigidbody>();
            if (body == null) continue;
            // The visible trailer swings behind the truck on the game's joints but must not hit anything
            // itself: the container models come with colliders, which made it bump into our truck and get
            // caught on stations even with collisions switched off.
            body.detectCollisions = false;

            var part = NewPart($"{truck.name}_Trailer{_parts.Count}");
            part.Source = body;
            part.SourceRoot = slot.m_containerRoot != null ? slot.m_containerRoot : slot.transform;
            part.Half = LocalTruck.TrailerHalf;
            part.Shape = part.Object.AddComponent<BoxCollider>();
            part.Shape.size = part.Half * 2f;
        }

        foreach (var part in _parts) part.Colliders = part.Object.GetComponentsInChildren<Collider>(true);
    }

    private Part NewPart(string name)
    {
        var part = new Part { Object = new GameObject(name) };
        part.Object.SetActive(false);
        var body = part.Object.AddComponent<Rigidbody>();
        body.useGravity = false;
        body.drag = body.angularDrag = 0f;
        body.mass = Mass;
        body.interpolation = RigidbodyInterpolation.None;
        body.detectCollisions = false;
        part.Body = body;
        _parts.Add(part);
        return part;
    }

    /// <summary>Copies the simple collision shape the game made for its NPC trucks, which have the same size.</summary>
    private static bool CopyCabShape(Transform target, Vector3 offset)
    {
        var prefab = AIVehicleDef_Patch.Instance != null ? AIVehicleDef_Patch.Instance.GetPrefab(0) : null;
        var shapes = prefab != null ? prefab.transform.Find("NPCTruck/Colliders_Simple") : null;
        if (shapes == null) return false;

        var root = prefab.transform;
        var toRoot = Quaternion.Inverse(root.rotation);
        var copied = 0;
        foreach (var source in shapes.GetComponentsInChildren<Collider>(true))
        {
            var box = source.TryCast<BoxCollider>();
            var capsule = source.TryCast<CapsuleCollider>();
            if (box == null && capsule == null) continue;

            var piece = new GameObject(source.name).transform;
            piece.SetParent(target, false);
            piece.localPosition = root.InverseTransformPoint(source.transform.position) + offset;
            piece.localRotation = toRoot * source.transform.rotation;
            piece.localScale = source.transform.lossyScale;
            if (box != null)
            {
                var copy = piece.gameObject.AddComponent<BoxCollider>();
                copy.center = box.center;
                copy.size = box.size;
                copy.sharedMaterial = box.sharedMaterial;
            }
            else
            {
                var copy = piece.gameObject.AddComponent<CapsuleCollider>();
                copy.center = capsule.center;
                copy.radius = capsule.radius;
                copy.height = capsule.height;
                copy.direction = capsule.direction;
                copy.sharedMaterial = capsule.sharedMaterial;
            }
            copied++;
        }
        return copied > 0;
    }

    /// <summary>The truck's boxes where it is currently shown. Reused between calls.</summary>
    internal List<Box> GetVisibleBoxes()
    {
        _boxes.Clear();
        foreach (var part in _parts)
        {
            var t = part.Source != null ? part.Source.transform : _truck.transform;
            _boxes.Add(new Box(t.position, t.rotation, part.Center, part.Half));
        }
        return _boxes;
    }

    /// <summary>
    /// Moves the body along with the truck; call once per physics step.
    /// <paramref name="time"/> is the moment of this step in FrameClock seconds, and
    /// <paramref name="ours"/> the boxes of our own truck.
    /// </summary>
    internal void Step(double time, float deltaTime, List<Box> ours, bool allowed)
    {
        MeasureTrailers();

        if (!allowed || !_mover.TryGetPose(time, out var worldPos, out var rot, out var velocity))
        {
            Deactivate();
            return;
        }
        Activate();

        var jumped = Steer(_parts[0], worldPos, rot, velocity, deltaTime, CabJump);
        for (var i = 1; i < _parts.Count; i++)
        {
            var part = _parts[i];
            Follow(part, _truck.transform, rot, velocity.magnitude, deltaTime);
            jumped |= Steer(part, worldPos + part.Arm, rot * part.Twist, velocity + part.Swing, deltaTime, TrailerJump);
        }

        _boxes.Clear();
        foreach (var part in _parts)
            _boxes.Add(new Box(NetCoords.ToScene(part.WorldPos), part.Rotation, part.Center, part.Half));

        if (Ghost || ours.Count == 0 || jumped || !Box.AnyOverlap(_boxes, ours, SolidRange))
        {
            SetSolid(false);
            return;
        }

        if (!Solid)
        {
            if (!Box.AnyOverlap(_boxes, ours, ClearMargin)) SetSolid(true);
            return;
        }

        // The other player can end up inside us (lag, a paused game): let go instead of grinding along.
        _stuckFor = Box.AnyOverlap(_boxes, ours, StuckOverlap) ? _stuckFor + deltaTime : 0f;
        if (_stuckFor > StuckTime) SetSolid(false);
    }

    /// <summary>
    /// Works out where a trailer is behind its truck, which will have the rotation <paramref name="rot"/>.
    /// Measured on the visible truck, whose trailers swing on the game's joints.
    /// </summary>
    private static void Follow(Part part, Transform truck, Quaternion rot, float truckSpeed, float deltaTime)
    {
        var trailer = part.Source.transform;
        var toTruck = Quaternion.Inverse(truck.rotation);
        var offset = toTruck * (trailer.position - truck.position);
        var twist = toTruck * trailer.rotation;

        if (!part.Placed || (offset - part.Offset).magnitude > TrailerJump + truckSpeed * LongFrame)
        {
            part.Placed = false; // it was moved there, so the body starts over as well
            part.Offset = offset;
            part.Twist = twist;
            part.Arm = rot * offset;
            part.Swing = Vector3.zero;
            return;
        }

        var blend = Mathf.Min(deltaTime / FollowTime, 1f);
        part.Offset = Vector3.Lerp(part.Offset, offset, blend);
        part.Twist = Quaternion.Slerp(part.Twist, twist, blend);
        var arm = rot * part.Offset;
        part.Swing = Vector3.Lerp(part.Swing, (arm - part.Arm) / deltaTime, Mathf.Min(deltaTime / SwingTime, 1f));
        part.Arm = arm;
    }

    /// <summary>
    /// Sends a part to its next position. Returns true when it didn't get there by driving
    /// (a warp, a respawn, a gap in the connection), which must not count as speed.
    /// </summary>
    private static bool Steer(Part part, Vector3 worldPos, Quaternion rot, Vector3 velocity, float deltaTime, float tolerance)
    {
        var body = part.Body;
        var moved = worldPos - part.WorldPos;
        var turned = part.Placed ? RotationBetween(part.Rotation, rot) : Vector3.zero;
        var here = NetCoords.ToScene(part.WorldPos); // where it should be now, before this step
        var jumped = !part.Placed || (moved - velocity * deltaTime).sqrMagnitude > tolerance * tolerance ||
                     (body.position - here).sqrMagnitude > LostDistance * LostDistance; // also after an origin shift
        part.WorldPos = worldPos;
        part.Rotation = rot;

        if (jumped)
        {
            body.position = NetCoords.ToScene(worldPos);
            body.rotation = rot;
            body.velocity = part.SetVelocity = velocity;
            body.angularVelocity = Vector3.zero;
            part.Placed = true;
            part.Contact = 0f;
            return true;
        }

        if ((body.velocity - part.SetVelocity).sqrMagnitude > 0.1f * 0.1f) part.Contact = ContactTime;
        else part.Contact -= deltaTime;


        var pull = Vector3.ClampMagnitude((here - body.position) * Pull, MaxPull + velocity.magnitude * MaxPullPerSpeed);
        var speed = velocity + pull;
        var spin = Vector3.ClampMagnitude(turned / deltaTime + (RotationBetween(body.rotation, rot) - turned) * Pull, MaxSpin);
        if (part.Contact > 0f)
        {
            body.velocity += Vector3.ClampMagnitude(speed - body.velocity, ContactAcceleration * deltaTime);
            body.angularVelocity += Vector3.ClampMagnitude(spin - body.angularVelocity, ContactSpin * deltaTime);
        }
        else
        {
            body.velocity = speed;
            body.angularVelocity = spin;
        }
        part.SetVelocity = body.velocity;
        return false;
    }

    /// <summary>The turn from one rotation to another, as an axis with the angle (radians) as its length.</summary>
    private static Vector3 RotationBetween(Quaternion from, Quaternion to)
    {
        var d = to * Quaternion.Inverse(from);
        if (d.w < 0f) d = new Quaternion(-d.x, -d.y, -d.z, -d.w);
        var axis = new Vector3(d.x, d.y, d.z);
        var sin = axis.magnitude;
        return sin < 1e-5f ? Vector3.zero : axis * (2f * Mathf.Atan2(sin, d.w) / sin);
    }

    private void SetSolid(bool solid)
    {
        _stuckFor = 0f;
        if (Solid == solid) return;
        Solid = solid;
        foreach (var part in _parts) part.Body.detectCollisions = solid;
        if (solid)
        {
            SolidOnes.Add(this);
            foreach (var other in SolidOnes) IgnoreEachOther(this, other);
        }
        else SolidOnes.Remove(this);
    }

    /// <summary>
    /// A truck and its own trailers are close together and may touch in a turn, and a crash between two
    /// other players is theirs to work out: here it would only knock the bodies off their path.
    /// Unity forgets this when a body is switched off, so it is done each time one turns solid.
    /// </summary>
    private static void IgnoreEachOther(RemoteTruckBody one, RemoteTruckBody other)
    {
        foreach (var a in one._parts)
            foreach (var b in other._parts)
            {
                if (a == b) continue;
                foreach (var x in a.Colliders)
                    foreach (var y in b.Colliders)
                        Physics.IgnoreCollision(x, y, true);
            }
    }

    private void Activate()
    {
        if (_active) return;
        _active = true;
        foreach (var part in _parts)
        {
            part.Placed = false;
            part.Object.SetActive(true);
            // Positions are those of the truck's own origin, so let it turn around that point too.
            part.Body.centerOfMass = Vector3.zero;
        }
    }

    private void Deactivate()
    {
        SetSolid(false);
        if (!_active) return;
        _active = false;
        foreach (var part in _parts) part.Object.SetActive(false);
    }

    /// <summary>Containers load in the background; once one is there, the trailer gets its real size.</summary>
    private void MeasureTrailers()
    {
        if (FrameClock.Now < _nextMeasure) return;
        _nextMeasure = FrameClock.Now + 1.0;

        foreach (var part in _parts)
        {
            if (part.Source == null || part.Measured) continue;
            if (!TryMeasure(part.SourceRoot, part.Source.transform, out part.Center, out part.Half)) continue;
            part.Measured = true;
            part.Shape.center = part.Center;
            part.Shape.size = part.Half * 2f;
        }
    }

    /// <summary>The box around the colliders of the container model below a trailer slot.</summary>
    private static bool TryMeasure(Transform slot, Transform relativeTo, out Vector3 center, out Vector3 half)
    {
        center = Vector3.zero;
        half = LocalTruck.TrailerHalf;
        var min = Vector3.one * float.MaxValue;
        var max = -min;
        var found = false;
        for (var i = 0; i < slot.childCount; i++)
        {
            var child = slot.GetChild(i);
            if (!child.name.EndsWith("(Clone)")) continue;
            foreach (var collider in child.GetComponentsInChildren<Collider>(true))
            {
                if (collider.isTrigger || !TryGetLocalBounds(collider, out var c, out var e)) continue;
                found = true;
                for (var corner = 0; corner < 8; corner++)
                {
                    var local = c + new Vector3((corner & 1) == 0 ? -e.x : e.x, (corner & 2) == 0 ? -e.y : e.y, (corner & 4) == 0 ? -e.z : e.z);
                    var p = relativeTo.InverseTransformPoint(collider.transform.TransformPoint(local));
                    min = Vector3.Min(min, p);
                    max = Vector3.Max(max, p);
                }
            }
        }

        var size = max - min;
        if (!found || size.x < 1f || size.y < 0.5f || size.z < 1f || size.magnitude > 200f) return false;
        center = (min + max) * 0.5f;
        half = size * 0.5f;
        return true;
    }

    /// <summary>A collider's bounds in its own space; Collider.bounds is empty while the collider is off.</summary>
    internal static bool TryGetLocalBounds(Collider collider, out Vector3 center, out Vector3 extents)
    {
        center = extents = Vector3.zero;
        if (collider == null) return false;
        if (collider.TryCast<BoxCollider>() is { } box)
        {
            center = box.center;
            extents = box.size * 0.5f;
            return true;
        }
        if (collider.TryCast<MeshCollider>() is { } mesh)
        {
            if (mesh.sharedMesh == null) return false;
            var bounds = mesh.sharedMesh.bounds;
            center = bounds.center;
            extents = bounds.extents;
            return true;
        }
        if (collider.TryCast<SphereCollider>() is { } sphere)
        {
            center = sphere.center;
            extents = Vector3.one * sphere.radius;
            return true;
        }
        if (collider.TryCast<CapsuleCollider>() is { } capsule)
        {
            center = capsule.center;
            extents = Vector3.one * capsule.radius;
            var along = Math.Max(capsule.height * 0.5f, capsule.radius);
            if (capsule.direction == 0) extents.x = along;
            else if (capsule.direction == 1) extents.y = along;
            else extents.z = along;
            return true;
        }
        return false;
    }

    internal void Dispose()
    {
        foreach (var part in _parts)
            if (part.Object != null)
                Object.Destroy(part.Object);
        _parts.Clear();
        _boxes.Clear();
        SolidOnes.Remove(this);
        Solid = false;
    }
}
