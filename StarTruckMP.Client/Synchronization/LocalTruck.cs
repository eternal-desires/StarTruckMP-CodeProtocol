using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace StarTruckMP.Client.Synchronization;

/// <summary>The rough shape of our own truck and the trailers hitched to it, in scene space.</summary>
internal static class LocalTruck
{
    // Measured from the player truck's colliders (it extends 14.2 m to the front and back).
    internal static readonly Vector3 CabCenter = new(0f, 2.3f, 0f);
    internal static readonly Vector3 CabHalf = new(9.3f, 8.4f, 14.2f);

    /// <summary>A standard trailer, for containers that don't say how big they are.</summary>
    internal static readonly Vector3 TrailerHalf = new(4.7f, 4.7f, 20.2f);

    private static readonly List<Box> Shape = new();

    /// <summary>Our truck's boxes right now, or an empty list when we have no truck. Reused between calls.</summary>
    internal static List<Box> GetBoxes()
    {
        Shape.Clear();
        var truck = StarTruck.instance;
        if (truck == null) return Shape;

        var root = truck.transform;
        Shape.Add(new Box(root.position, root.rotation, CabCenter, CabHalf));

        var trailers = truck.HitchedTrailersCount;
        for (var i = 0; i < trailers; i++)
        {
            var container = truck.GetHitchedContainer(i);
            if (container == null) continue;
            var center = Vector3.zero;
            var half = TrailerHalf;
            Measure(container._cornerPoints, ref center, ref half);
            var t = container.transform;
            Shape.Add(new Box(t.position, t.rotation, center, half));
        }
        return Shape;
    }

    private static void Measure(Il2CppStructArray<Vector3> corners, ref Vector3 center, ref Vector3 half)
    {
        if (corners == null || corners.Length < 2) return;
        var min = corners[0];
        var max = min;
        for (var i = 1; i < corners.Length; i++)
        {
            min = Vector3.Min(min, corners[i]);
            max = Vector3.Max(max, corners[i]);
        }
        var size = max - min;
        if (size.x < 1f || size.z < 1f) return; // not a real set of corners
        center = (min + max) * 0.5f;
        half = new Vector3(size.x * 0.5f, Mathf.Max(size.y * 0.5f, 1f), size.z * 0.5f);
    }
}
