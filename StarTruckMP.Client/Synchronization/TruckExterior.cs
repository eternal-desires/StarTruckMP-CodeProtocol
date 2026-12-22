using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using StarTruckMP.Shared.Dto;
using UnityEngine;
using Object = UnityEngine.Object;

namespace StarTruckMP.Client.Synchronization;

/// <summary>
/// Gives remote trucks the player truck's body instead of the NPC model, so paint, colours and
/// exterior parts can match what the other player picked in the garage.
///
/// The body is a stripped copy of our own truck's "Exterior" (meshes, the livery applier and the
/// licence plate only: no cameras, monitors, colliders, interactions or effects). It goes under the
/// NPC truck's visual root, which keeps the container slots, so trailers still work.
/// </summary>
internal static class TruckExterior
{
    /// <summary>
    /// Where the player body sits on the NPC truck root: the NPC prefab's first trailer slot is at
    /// z -36.00, a player truck's first trailer at z -36.83 (y 5.00 vs 4.85).
    /// </summary>
    internal static readonly Vector3 Offset = new(0f, 0.15f, 0.83f);

    private static readonly HashSet<string> KeepComponents =
    [
        "Transform", "RectTransform", "MeshFilter", "MeshRenderer", "SkinnedMeshRenderer", "LODGroup",
        "LiveryAndDamageApplierTruckExterior", "LiveryMaterialSwap", "LicensePlateApplier", "TextMeshPro"
    ];

    /// <summary>Objects that are only cameras, screens or effects; removed with their children.</summary>
    private static readonly HashSet<string> DropObjectsWith =
    [
        "Camera", "Canvas", "ParticleSystem", "CinemachineVirtualCamera", "CinemachineBrain", "VideoPlayer"
    ];

    private static readonly string[] DropChildren =
    [
        "MonitorCameras", "PlayerSpawnMarker", "ThrusterCameraShakeController", "StarTruck_Exterior_EngineSound",
        "StarTruck_ParkingTickets", "StarTruck_Interior_Windows"
    ];

    internal const int SlotCount = 6;

    /// <summary>Where each exterior part is attached, in the order of <see cref="PartId"/>.</summary>
    private static readonly string[] SlotPaths =
    [
        "Hood_Root/StarTruck_Hood/StarTruck_Hood_Ornament_Root",
        "Hood_Root/StarTruck_Hood/StarTruck_Hood_Grill_Root",
        "Hood_Root/StarTruck_Hood/StarTruck_Hood_Sensors_Root",
        "Exhaust_Stack_Root",
        "LicensePlate_Root",
        "WindscreenDecal_Root"
    ];

    internal static string PartId(ExteriorDto e, int slot) => slot switch
    {
        0 => e.HoodOrnament,
        1 => e.HoodGrill,
        2 => e.HoodSensors,
        3 => e.Exhausts,
        4 => e.LicensePlate,
        5 => e.WindscreenDecal,
        _ => ""
    } ?? "";

    private static GameObject _template;

    /// <summary>An inactive, stripped copy of our truck's exterior, made once per game session.</summary>
    private static GameObject GetTemplate()
    {
        if (_template != null) return _template;
        var exterior = PlayerState.Truck != null ? PlayerState.Truck.transform.Find("Exterior") : null;
        if (exterior == null) return null;

        var holder = new GameObject("StarTruckMP_ExteriorTemplate");
        holder.SetActive(false); // nothing in the copy may wake up before it is stripped
        Object.DontDestroyOnLoad(holder);

        var copy = Object.Instantiate(exterior.gameObject, holder.transform);
        copy.name = "Exterior";
        copy.transform.localPosition = Vector3.zero;
        copy.transform.localRotation = Quaternion.identity;

        foreach (var name in DropChildren)
        {
            var child = copy.transform.Find(name);
            if (child != null) Object.DestroyImmediate(child.gameObject);
        }

        foreach (var component in copy.GetComponentsInChildren<Component>(true))
        {
            if (component == null || component.gameObject == copy) continue;
            if (DropObjectsWith.Contains(component.GetIl2CppType().Name)) Object.DestroyImmediate(component.gameObject);
        }

        // Several passes: a component can't go while another one on the object requires it.
        var removed = 0;
        for (var pass = 0; pass < 5; pass++)
        {
            var any = false;
            foreach (var component in copy.GetComponentsInChildren<Component>(true))
            {
                if (component == null || KeepComponents.Contains(component.GetIl2CppType().Name)) continue;
                Object.DestroyImmediate(component);
                removed++;
                any = true;
            }
            if (!any) break;
        }

        // Our own parts; every remote truck gets its own.
        foreach (var path in SlotPaths)
        {
            var root = copy.transform.Find(path);
            if (root == null) continue;
            for (var i = root.childCount - 1; i >= 0; i--)
            {
                var child = root.GetChild(i);
                if (child.name.EndsWith("(Clone)")) Object.DestroyImmediate(child.gameObject);
            }
        }

        App.Log.LogInfo($"[Exterior] Built the remote truck body ({removed} components removed)");
        _template = holder;
        return holder;
    }

    /// <summary>Puts a player truck body on a remote truck in place of the NPC model.</summary>
    internal static ExteriorView Attach(GameObject truckObj)
    {
        try
        {
            var template = GetTemplate();
            var visual = truckObj.transform.Find("NPCTruck");
            if (template == null || visual == null) return null;

            for (var i = 0; i < visual.childCount; i++)
                visual.GetChild(i).gameObject.SetActive(false);

            var body = Object.Instantiate(template.transform.GetChild(0).gameObject, visual);
            body.name = "PlayerTruckExterior";
            body.transform.position = truckObj.transform.TransformPoint(Offset);
            body.transform.rotation = truckObj.transform.rotation;
            body.SetActive(true);
            return new ExteriorView(body, SlotPaths);
        }
        catch (Exception ex)
        {
            App.Log.LogError("[Exterior] Could not build a player truck body, the NPC model is used instead:");
            App.Log.LogError(ex);
            return null;
        }
    }
}

/// <summary>
/// One remote truck's body: applies paint and exterior parts, which the game loads asynchronously.
/// Tick() must be called every frame on the main thread; Dispose() when the truck goes away.
/// </summary>
internal sealed class ExteriorView
{
    private readonly GameObject _body;
    private readonly LiveryAndDamageApplierBase _livery;
    private readonly Transform[] _slots;
    private readonly string[] _activeId;
    private readonly CustomizationReference[] _activeRef;
    private readonly string[] _pendingId;
    private readonly CustomizationReference[] _pendingRef;
    private readonly HashSet<string> _warned = new();

    private ExteriorDto _wanted;
    private bool _dirty;
    private double _nextPaintCheck;

    /// <summary>The body, in the same axes as a player's own truck.</summary>
    internal Transform Body => _body != null ? _body.transform : null;

    internal ExteriorView(GameObject body, string[] slotPaths)
    {
        _body = body;
        _livery = body.GetComponent<LiveryAndDamageApplierBase>();
        _slots = new Transform[slotPaths.Length];
        for (var i = 0; i < slotPaths.Length; i++) _slots[i] = body.transform.Find(slotPaths[i]);
        _activeId = new string[slotPaths.Length];
        _activeRef = new CustomizationReference[slotPaths.Length];
        _pendingId = new string[slotPaths.Length];
        _pendingRef = new CustomizationReference[slotPaths.Length];
    }

    internal void Set(ExteriorDto exterior)
    {
        if (exterior == null) return;
        _wanted = exterior;
        _dirty = true;
    }

    internal void Tick()
    {
        // The livery applier initialises in Awake, which waits until the truck is first shown.
        if (_body == null || !_body.activeInHierarchy || _wanted == null) return;

        if (_dirty)
        {
            _dirty = false;
            ApplyPaint();
            for (var i = 0; i < _slots.Length; i++) RequestPart(i, TruckExterior.PartId(_wanted, i));
        }

        var spawned = false;
        for (var i = 0; i < _slots.Length; i++) spawned |= FinishPart(i);
        if (spawned && _livery != null) _livery.OnCustomizationChanged();

        // The game's customisation events can repaint every truck body with our own colours
        // (for example after a visit to the garage); put the other player's paint back.
        if (FrameClock.Now >= _nextPaintCheck)
        {
            _nextPaintCheck = FrameClock.Now + 2.0;
            if (!PaintMatches()) ApplyPaint();
        }
    }

    internal void Dispose()
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            Release(ref _activeRef[i]);
            Release(ref _pendingRef[i]);
        }
    }

    private void ApplyPaint()
    {
        if (_livery == null) return;
        try
        {
            if (!string.IsNullOrEmpty(_wanted.Material)) _livery.SetBaseMaterialOverride(_wanted.Material);
            if (_wanted.Colors is { Length: > 0 }) _livery.SetColorOverrides(new Il2CppStructArray<int>(_wanted.Colors));
            if (!string.IsNullOrEmpty(_wanted.LiveryId)) _livery.LoadAndApplyLiveryById(_wanted.LiveryId);
        }
        catch (Exception ex)
        {
            WarnOnce("paint", $"[Exterior] Could not apply paint '{_wanted.LiveryId}': {ex.Message}");
        }
    }

    private bool PaintMatches()
    {
        if (_livery == null) return true;
        if (!string.IsNullOrEmpty(_wanted.Material) && _livery.m_baseMaterialOverride != _wanted.Material) return false;
        if (_wanted.Colors is not { Length: > 0 }) return true;
        var current = _livery.m_liveryColorOverrides;
        if (current == null || current.Length != _wanted.Colors.Length) return false;
        for (var i = 0; i < current.Length; i++)
            if (current[i] != _wanted.Colors[i]) return false;
        return true;
    }

    private void RequestPart(int slot, string id)
    {
        if (_slots[slot] == null) return;
        if (_pendingId[slot] == id && _pendingRef[slot] != null) return;
        if (_activeId[slot] == id && _pendingRef[slot] == null) return;

        Release(ref _pendingRef[slot]);
        _pendingId[slot] = id;

        if (string.IsNullOrEmpty(id))
        {
            ShowDefault(slot);
            return;
        }

        CustomizationReference reference = null;
        try { reference = CustomizationManager.instance?.GetCustomizationReference(id); }
        catch (Exception ex) { WarnOnce(id, $"[Exterior] Could not load part '{id}': {ex.Message}"); }

        if (reference == null)
        {
            WarnOnce(id, $"[Exterior] Unknown truck part '{id}', showing the standard one");
            ShowDefault(slot);
            return;
        }
        _pendingRef[slot] = reference;
    }

    /// <summary>Spawns a part once it has loaded. Returns true when something was spawned.</summary>
    private bool FinishPart(int slot)
    {
        var reference = _pendingRef[slot];
        if (reference == null || !reference.IsLoaded) return false;

        var id = _pendingId[slot];
        _pendingRef[slot] = null;
        var prefab = reference.Customization != null ? reference.Customization.Prefab : null;
        if (prefab == null)
        {
            reference.Release();
            WarnOnce(id, $"[Exterior] Truck part '{id}' has no model, showing the standard one");
            ShowDefault(slot);
            return false;
        }

        ClearSpawned(slot);
        SetDefaultVisible(slot, false);
        var part = Object.Instantiate(prefab, _slots[slot]);
        part.transform.localPosition = Vector3.zero;
        part.transform.localRotation = Quaternion.identity;
        if (_livery != null) _livery.RegisterCustomizationObject(part.transform);

        var plate = part.GetComponentInChildren<LicensePlateApplier>(true);
        if (plate != null) plate.ApplyLabel(_wanted.LicensePlateLabel ?? "");

        Release(ref _activeRef[slot]);
        _activeRef[slot] = reference;
        _activeId[slot] = id;
        return true;
    }

    private void ShowDefault(int slot)
    {
        ClearSpawned(slot);
        SetDefaultVisible(slot, true);
        Release(ref _activeRef[slot]);
        Release(ref _pendingRef[slot]);
        _activeId[slot] = _pendingId[slot] = "";
    }

    private void ClearSpawned(int slot)
    {
        var root = _slots[slot];
        for (var i = root.childCount - 1; i >= 0; i--)
        {
            var child = root.GetChild(i);
            if (!child.name.EndsWith("(Clone)")) continue;
            if (_livery != null) _livery.UnregisterCustomizationObject(child);
            Object.Destroy(child.gameObject);
        }
    }

    /// <summary>The standard part is built into the truck model and hidden while another is fitted.</summary>
    private void SetDefaultVisible(int slot, bool visible)
    {
        var root = _slots[slot];
        for (var i = 0; i < root.childCount; i++)
        {
            var child = root.GetChild(i);
            if (!child.name.EndsWith("(Clone)")) child.gameObject.SetActive(visible);
        }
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

    private void WarnOnce(string key, string message)
    {
        if (_warned.Add(key)) App.Log.LogWarning(message);
    }
}
