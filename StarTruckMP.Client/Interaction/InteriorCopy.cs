using System;
using System.Collections.Generic;
using UnityEngine;

namespace StarTruckMP.Client.Interaction;

/// <summary>
/// The cabin of our own truck once more, to look at only: no switches or colliders. Other players' trucks
/// have nothing inside, so the one we visit gets this for as long as we are aboard. The parts that can move
/// follow the real ones (see CabinDoors).
/// </summary>
internal sealed class InteriorCopy
{
    private readonly Transform _ownTruck;
    private readonly GameObject _root;
    private readonly List<(Transform Source, Transform Copy)> _moving = new();

    internal InteriorCopy(Transform ownTruck, Transform parent, List<Transform> movers)
    {
        _ownTruck = ownTruck;
        _root = new GameObject("StarTruckMP_Interior");
        var root = _root;
        root.transform.SetParent(parent, false);
        var interior = ownTruck.Find("Interior");
        if (interior == null) return;
        try
        {
            foreach (var source in interior.GetComponentsInChildren<MeshRenderer>(false))
            {
                var mesh = source.enabled ? source.GetComponent<MeshFilter>()?.sharedMesh : null;
                if (mesh == null) continue;
                var copy = Place(source.transform, ownTruck, root.transform);
                if (movers.Exists(m => source.transform.IsChildOf(m))) _moving.Add((source.transform, copy.transform));
                copy.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = copy.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = source.sharedMaterials;
                renderer.shadowCastingMode = source.shadowCastingMode;
                renderer.receiveShadows = source.receiveShadows;
                renderer.lightProbeUsage = source.lightProbeUsage;
                renderer.reflectionProbeUsage = source.reflectionProbeUsage;
                renderer.renderingLayerMask = source.renderingLayerMask;
                renderer.sortingOrder = source.sortingOrder;
            }
            foreach (var source in interior.GetComponentsInChildren<Light>(false))
            {
                if (!source.enabled || source.type == LightType.Directional) continue;
                var light = Place(source.transform, ownTruck, root.transform).AddComponent<Light>();
                light.type = source.type;
                light.color = source.color;
                light.intensity = source.intensity;
                light.range = source.range;
                light.spotAngle = source.spotAngle;
                light.innerSpotAngle = source.innerSpotAngle;
                light.cullingMask = source.cullingMask;
                light.renderMode = source.renderMode;
                light.shadows = LightShadows.None;
            }
        }
        catch (Exception ex)
        {
            App.Log.LogError("[Boarding] The cabin is incomplete:");
            App.Log.LogError(ex);
        }
    }

    /// <summary>Puts the doors, buttons and the lever where they are in our own truck.</summary>
    internal void Mirror()
    {
        foreach (var (source, copy) in _moving)
        {
            if (source == null || copy == null) continue;
            Follow(source, _ownTruck, copy);
        }
    }

    internal void Destroy()
    {
        if (_root != null) UnityEngine.Object.Destroy(_root);
        _moving.Clear();
    }

    private static GameObject Place(Transform source, Transform from, Transform to)
    {
        var copy = new GameObject(source.name) { layer = source.gameObject.layer };
        copy.transform.SetParent(to, false);
        copy.transform.localScale = source.lossyScale;
        Follow(source, from, copy.transform);
        return copy;
    }

    private static void Follow(Transform source, Transform from, Transform copy)
    {
        copy.localPosition = from.InverseTransformPoint(source.position);
        copy.localRotation = Quaternion.Inverse(from.rotation) * source.rotation;
    }
}