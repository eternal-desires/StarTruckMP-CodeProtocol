using System;
using UnityEngine;

namespace StarTruckMP.Client.Interaction;

/// <summary>
/// The cabin of our own truck once more, to look at only: no switches, doors or colliders. Other players'
/// trucks have nothing inside, so the one we visit gets this for as long as we are aboard.
/// </summary>
internal static class InteriorCopy
{
    internal static GameObject Create(Transform ownTruck, Transform parent)
    {
        var interior = ownTruck.Find("Interior");
        if (interior == null) return null;

        var root = new GameObject("StarTruckMP_Interior");
        root.transform.SetParent(parent, false);
        try
        {
            foreach (var source in interior.GetComponentsInChildren<MeshRenderer>(false))
            {
                var mesh = source.enabled ? source.GetComponent<MeshFilter>()?.sharedMesh : null;
                if (mesh == null) continue;
                var copy = Place(source.transform, ownTruck, root.transform);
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
        return root;
    }

    private static GameObject Place(Transform source, Transform from, Transform to)
    {
        var copy = new GameObject(source.name) { layer = source.gameObject.layer };
        copy.transform.SetParent(to, false);
        copy.transform.localPosition = from.InverseTransformPoint(source.position);
        copy.transform.localRotation = Quaternion.Inverse(from.rotation) * source.rotation;
        copy.transform.localScale = source.lossyScale;
        return copy;
    }
}