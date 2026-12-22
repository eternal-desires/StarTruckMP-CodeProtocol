using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace StarTruckMP.Client.Synchronization;

/// <summary>
/// The places in the current sector where trucks have to queue for the same spot: collection and
/// drop-off zones for cargo, and docking bays. Ghost mode works in and around these.
///
/// All of a sector's zones and bays count, not only the ones the game has switched on: that depends on
/// each player's own jobs and progress, and both players must agree on where they turn into ghosts.
/// </summary>
internal static class GhostZones
{
    private const double RefreshInterval = 20;  // seconds; quests can add zones while we are in a sector
    private const float CargoMargin = 30f;      // metres around a cargo zone, for trucks lining up for it
    private const float BayMargin = 0f;         // a bay's trigger is its whole approach, over 100 m long
    private const float StayMargin = 10f;       // extra for trucks that are ghosts already, so they don't flicker

    /// <summary>For a docking bay without a usable trigger (they all have one so far).</summary>
    private static readonly Vector3 DefaultBayHalf = new(70f, 45f, 95f);

    private sealed class Zone
    {
        internal Transform Transform;
        internal Vector3 Center, Half;
        internal float Margin;
    }

    private static readonly List<Zone> Zones = new();
    private static double _nextRefresh;

    /// <summary>Forgets the zones, for when we enter another sector.</summary>
    internal static void Reset()
    {
        Zones.Clear();
        _nextRefresh = 0;
    }

    /// <summary>Whether any of the boxes is in or near a zone.</summary>
    /// <param name="boxes">The shape of a truck and its trailers.</param>
    /// <param name="staying">True for a truck that is a ghost already.</param>
    internal static bool IsNear(List<Box> boxes, bool staying)
    {
        if (FrameClock.Now >= _nextRefresh)
        {
            _nextRefresh = FrameClock.Now + RefreshInterval;
            Refresh();
        }

        foreach (var zone in Zones)
        {
            var t = zone.Transform;
            if (t == null) continue; // unloaded with its sector
            var scale = t.lossyScale;
            var area = new Box(t.position, t.rotation, Vector3.Scale(zone.Center, scale),
                new Vector3(Math.Abs(zone.Half.x * scale.x), Math.Abs(zone.Half.y * scale.y), Math.Abs(zone.Half.z * scale.z)));
            var margin = zone.Margin + (staying ? StayMargin : 0f);
            foreach (var box in boxes)
                if (area.Overlaps(box, margin))
                    return true;
        }
        return false;
    }

    private static void Refresh()
    {
        Zones.Clear();
        foreach (var bay in Object.FindObjectsOfType<CargoBay>(true))
        {
            var collider = bay.coll != null ? bay.coll : bay.GetComponent<Collider>();
            if (RemoteTruckBody.TryGetLocalBounds(collider, out var center, out var half))
                Zones.Add(new Zone { Transform = collider.transform, Center = center, Half = half, Margin = CargoMargin });
        }

        foreach (var bay in Object.FindObjectsOfType<DockingBay>(true))
        {
            var collider = bay.m_openTriggerCollider;
            Zones.Add(RemoteTruckBody.TryGetLocalBounds(collider, out var center, out var half)
                ? new Zone { Transform = collider.transform, Center = center, Half = half, Margin = BayMargin }
                : new Zone { Transform = bay.transform, Center = Vector3.zero, Half = DefaultBayHalf, Margin = BayMargin });
        }
    }

#if DEBUG
    /// <summary>Read by the debug script hook.</summary>
    public static string DebugRefresh()
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Refresh();
        return $"{Zones.Count} zones found in {timer.Elapsed.TotalMilliseconds:F2} ms";
    }
#endif
}
