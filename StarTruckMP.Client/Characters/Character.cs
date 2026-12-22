using System;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Interaction;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Shared.Cmd;
using UnityEngine;
using Object = UnityEngine.Object;

namespace StarTruckMP.Client.Characters;

/// <summary>
/// One other player as a person: walking around in a truck, sitting at the wheel or floating in space.
/// The game has no character animations either, so the limbs are moved by a few simple rules.
/// Main thread only; Tick() every frame.
/// </summary>
internal sealed class Character
{
    private const float FeetBelow = 0.84f, EyesAbove = 0.9f; // metres from the player's position
    private const float SuitScale = 0.97f;
    private const double PoseTimeout = 4.0;      // seconds; standing still is repeated every second
    private const float WalkCycle = 1.5f;        // metres for a left and a right step
    private const float VisibleRange = 400f;     // metres
    private const float Snappiness = 9f;         // how fast the limbs reach a new posture, per second

    private readonly int _netId;
    private GameObject _root;
    private Transform _figure;
    private RemoteTransformComponent _mover;
    private Transform[] _joints;                 // null for the stiff suit
    private Renderer _renderer;
    private readonly Vector3[] _angles = new Vector3[SuitModel.JointCount];
    private readonly Vector3[] _wanted = new Vector3[SuitModel.JointCount];

    private string _suitId = "";
    private string _shownSuitId;
    private CustomizationReference _suit, _pendingSuit;
    private readonly HeldItem _held = new();

    private PlayerPoseCmd _pose;
    private double _poseTime = -100;
    private float _stride, _time;

    internal Character(int netId)
    {
        _netId = netId;
        _time = netId * 1.7f; // so a group doesn't breathe in step
    }

    /// <summary>What the player is doing, or Hidden when that isn't known.</summary>
    internal PoseState State => _pose != null && FrameClock.Now - _poseTime < PoseTimeout ? _pose.State : PoseState.Hidden;

    /// <summary>Whose truck the player is in, or -1.</summary>
    internal int Vehicle => State == PoseState.Hidden ? -1 : _pose.Vehicle;

    internal bool IsShown => _root != null && _root.activeSelf;
    internal bool HasPlace => _root != null;

    /// <summary>Where the player's eyes are, in scene space.</summary>
    internal Vector3 Eyes => _root != null ? _root.transform.TransformPoint(0f, EyesAbove, 0f) : Vector3.zero;

    internal void SetSuit(string id) => _suitId = id ?? "";

    /// <summary>
    /// Takes over a new pose. <paramref name="vehicle"/> is the truck it is relative to, or null for world space.
    /// </summary>
    internal void Push(PlayerPoseCmd pose, Transform vehicle)
    {
        var moved = _pose == null || _pose.Vehicle != pose.Vehicle;
        _pose = pose;
        _poseTime = FrameClock.Now;
        if (pose.State == PoseState.Hidden || (pose.Vehicle != -1 && vehicle == null)) return;
        if (_root == null && !Create()) return;

        if (moved || _root.transform.parent != vehicle)
        {
            _root.transform.SetParent(vehicle, false);
            _mover.Restart(vehicle != null);
        }
        _mover.PushState(pose.Position.ToUnity(), pose.Rotation.ToUnity(), pose.Velocity.ToUnity(), pose.Time);
    }

    private bool Create()
    {
        var template = PlayerState.SpaceSuit;
        if (template == null) return false;

        _root = new GameObject($"RemoteCharacter-{_netId}");
        _mover = _root.AddComponent<RemoteTransformComponent>();
        _figure = new GameObject("Figure").transform;
        _figure.SetParent(_root.transform, false);
        _figure.localPosition = new Vector3(0f, -FeetBelow, 0f);
        _figure.localScale = Vector3.one * SuitScale;
        _shownSuitId = null;

        var source = template.GetComponentInChildren<MeshRenderer>(true);
        var mesh = SuitModel.GetMesh(template);
        if (mesh == null)
        {
            var filter = template.GetComponentInChildren<MeshFilter>(true);
            if (filter == null || source == null) return true;
            _figure.gameObject.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
            _renderer = _figure.gameObject.AddComponent<MeshRenderer>();
        }
        else
        {
            _joints = new Transform[SuitModel.JointCount];
            for (var j = 0; j < _joints.Length; j++)
            {
                var parent = SuitModel.Parents[j];
                var joint = new GameObject(((Joint)j).ToString()).transform;
                joint.SetParent(parent < 0 ? _figure : _joints[parent], false);
                joint.localPosition = parent < 0 ? SuitModel.Joints[j] : SuitModel.Joints[j] - SuitModel.Joints[parent];
                _joints[j] = joint;
            }
            var skinned = _figure.gameObject.AddComponent<SkinnedMeshRenderer>();
            skinned.sharedMesh = mesh;
            skinned.bones = new Il2CppReferenceArray<Transform>(_joints);
            skinned.rootBone = _joints[0];
            skinned.updateWhenOffscreen = false;
            // Generous, so a stretched arm doesn't make the whole figure vanish at the edge of the screen.
            skinned.localBounds = new Bounds(new Vector3(0f, 0.1f, 0f), new Vector3(2.4f, 2.8f, 2.4f));
            _renderer = skinned;
        }
        if (source != null)
        {
            _renderer.sharedMaterials = source.sharedMaterials;
            _renderer.gameObject.layer = 0;
        }
        return true;
    }

    internal void Tick()
    {
        if (_root == null) return; // destroyed with its truck or sector: the next pose makes a new one

        var camera = Camera.main;
        var show = State != PoseState.Hidden && camera != null &&
                   (camera.transform.position - _root.transform.position).sqrMagnitude < VisibleRange * VisibleRange;
        if (_root.activeSelf != show) _root.SetActive(show);
        if (!show) return;

        UpdateSuit();
        _held.Show(_pose.HeldItem, _joints != null ? _joints[(int)Joint.Chest] : _figure);
        if (_joints != null) Animate(Mathf.Min(Time.unscaledDeltaTime, 0.1f));
    }

    #region Suit

    /// <summary>Loads the materials of the suit the player picked; until then they wear ours.</summary>
    private void UpdateSuit()
    {
        if (_pendingSuit != null && _pendingSuit.IsLoaded)
        {
            var prefab = _pendingSuit.Customization != null ? _pendingSuit.Customization.Prefab : null;
            var source = prefab != null ? prefab.GetComponentInChildren<MeshRenderer>(true) : null;
            if (source != null && _renderer != null) _renderer.sharedMaterials = source.sharedMaterials;
            Release(ref _suit);
            _suit = _pendingSuit;
            _pendingSuit = null;
        }

        if (_shownSuitId == _suitId || _renderer == null) return;
        _shownSuitId = _suitId;
        Release(ref _pendingSuit);
        if (_suitId.Length == 0) return;
        try { _pendingSuit = CustomizationManager.instance?.GetCustomizationReference(_suitId); }
        catch (Exception ex) { App.Log.LogWarning($"[Suit] Could not load suit '{_suitId}': {ex.Message}"); }
    }

    private static void Release(ref CustomizationReference reference)
    {
        if (reference == null) return;
        try { reference.Release(); }
        catch
        {
            // the asset system may already be gone when the game shuts down
        }
        reference = null;
    }

    #endregion

    #region Animation

    /// <summary>
    /// Angles in degrees around the joint's own axes. Limbs hang straight down at zero, so a negative
    /// x swings an arm or leg forward and a positive x bends a knee.
    /// </summary>
    private void Animate(float dt)
    {
        _time += dt;
        Array.Clear(_wanted, 0, _wanted.Length);

        var velocity = Vector3.zero;
        if (_mover.TryGetPose(FrameClock.Now, out _, out var rot, out var speed))
            velocity = Quaternion.Inverse(rot) * speed;

        switch (State)
        {
            case PoseState.Seated: Sit(); break;
            case PoseState.SpaceWalk: Float(velocity); break;
            default: Walk(velocity, dt); break;
        }

        if (_held.IsHolding)
        {
            // Both hands in front of the chest.
            Set(Joint.RightArm, -38f, 0f, -14f);
            Set(Joint.LeftArm, -38f, 0f, 14f);
            Set(Joint.RightForearm, -62f, -18f, 0f);
            Set(Joint.LeftForearm, -62f, 18f, 0f);
        }

        // Look with the head as far as it goes, and with the chest beyond that.
        var yaw = Mathf.Clamp(_pose.LookYaw, -110f, 110f);
        var pitch = Mathf.Clamp(_pose.LookPitch, -70f, 70f);
        _wanted[(int)Joint.Head] += new Vector3(pitch * 0.65f, yaw * 0.65f, 0f);
        _wanted[(int)Joint.Chest] += new Vector3(pitch * 0.2f, yaw * 0.3f, 0f);

        var blend = 1f - Mathf.Exp(-Snappiness * dt);
        for (var j = 0; j < _joints.Length; j++)
        {
            _angles[j] = Vector3.Lerp(_angles[j], _wanted[j], blend);
            _joints[j].localRotation = Quaternion.Euler(_angles[j]);
        }
    }

    private void Set(Joint joint, float x, float y = 0f, float z = 0f) => _wanted[(int)joint] = new Vector3(x, y, z);

    private void Walk(Vector3 velocity, float dt)
    {
        var speed = new Vector2(velocity.x, velocity.z).magnitude;
        var amount = Mathf.Clamp01((speed - 0.15f) / 1.2f);
        // Backwards the steps run the other way round.
        _stride += (velocity.z < -0.3f * speed ? -speed : speed) / WalkCycle * dt;
        var phase = _stride * Mathf.PI * 2f;
        var swing = Mathf.Sin(phase);
        var lift = Mathf.Cos(phase);
        var breath = Mathf.Sin(_time * 1.6f);

        Leg(Joint.RightThigh, Joint.RightShin, Joint.RightFoot, -26f * amount * swing, 44f * amount * Mathf.Max(0f, lift));
        Leg(Joint.LeftThigh, Joint.LeftShin, Joint.LeftFoot, 26f * amount * swing, 44f * amount * Mathf.Max(0f, -lift));
        Set(Joint.RightArm, 20f * amount * swing + breath, 0f, 4f + breath * 0.7f);
        Set(Joint.LeftArm, -20f * amount * swing + breath, 0f, -4f - breath * 0.7f);
        Set(Joint.RightForearm, -12f - 14f * amount * Mathf.Max(0f, -swing));
        Set(Joint.LeftForearm, -12f - 14f * amount * Mathf.Max(0f, swing));
        Set(Joint.Chest, 3f * amount + breath * 0.6f, 5f * amount * swing);
    }

    private void Leg(Joint thigh, Joint shin, Joint foot, float swing, float bend)
    {
        Set(thigh, swing);
        Set(shin, bend);
        Set(foot, -(swing + bend) * 0.6f); // keeps the sole near the floor
    }

    private void Sit()
    {
        var breath = Mathf.Sin(_time * 1.4f);
        Set(Joint.RightThigh, -82f, 6f);
        Set(Joint.LeftThigh, -82f, -6f);
        Set(Joint.RightShin, 74f);
        Set(Joint.LeftShin, 74f);
        Set(Joint.RightArm, -34f + breath, 0f, 7f);
        Set(Joint.LeftArm, -34f + breath, 0f, -7f);
        Set(Joint.RightForearm, -50f);
        Set(Joint.LeftForearm, -50f);
        Set(Joint.Chest, breath * 0.6f);
    }

    private void Float(Vector3 velocity)
    {
        var drift = Mathf.Sin(_time * 0.7f);
        var sway = Mathf.Sin(_time * 0.9f + 1f);
        // Lean into the direction of flight a little, with the legs trailing behind.
        var push = Mathf.Clamp(velocity.z / 6f, -1f, 1f);
        Set(Joint.RightThigh, -14f + 5f * drift + 14f * push, 0f, 5f);
        Set(Joint.LeftThigh, -22f - 5f * drift + 14f * push, 0f, -5f);
        Set(Joint.RightShin, 30f + 6f * sway);
        Set(Joint.LeftShin, 38f - 6f * sway);
        Set(Joint.RightFoot, 18f);
        Set(Joint.LeftFoot, 18f);
        Set(Joint.RightArm, -16f + 5f * sway, 0f, 30f + 5f * drift);
        Set(Joint.LeftArm, -16f - 5f * sway, 0f, -30f + 5f * drift);
        Set(Joint.RightForearm, -34f + 4f * drift);
        Set(Joint.LeftForearm, -34f - 4f * drift);
        Set(Joint.Hips, 6f * push);
    }

    #endregion

    /// <summary>Takes the figure off a truck that is about to go away.</summary>
    internal void LeaveVehicle(Transform vehicle)
    {
        if (_root == null || vehicle == null || !_root.transform.IsChildOf(vehicle)) return;
        _held.Clear();
        Object.Destroy(_root);
        _root = null;
        _joints = null;
    }

    internal void Dispose()
    {
        _held.Clear();
        Release(ref _suit);
        Release(ref _pendingSuit);
        if (_root != null) Object.Destroy(_root);
        _root = null;
        _joints = null;
    }
}