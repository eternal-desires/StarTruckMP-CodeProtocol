using System.Collections.Generic;
using UnityEngine;

namespace StarTruckMP.Client.Interaction;

/// <summary>
/// The way between the airlock and the cabin of a truck we visit. That truck only shows a copy of our cabin
/// (see InteriorCopy). The buttons and the lever that work, and the walls and doors we bump into, are those of
/// our own truck. So when we look at one of them in the other truck, the game is made to look at ours (see
/// Boarding), and whatever moves in ours moves in the copy too.
/// </summary>
internal sealed class CabinDoors
{
    // What these doors report to is the only thing that tells them from the many hatches in the cabin.
    private const string InnerAirlockDoor = "AirlockInnerDoorOpenness", Stairs = "StairsOpenness";

    private readonly List<InteractTarget> _targets = new();
    private readonly List<(DoorAnimator Door, bool WasOpen)> _doors = new();

    /// <summary>Everything in these parts of the cabin can move.</summary>
    internal List<Transform> Movers { get; } = new();

    internal CabinDoors(Transform ownTruck)
    {
        var interior = ownTruck.Find("Interior");
        if (interior == null) return;

        foreach (var button in interior.GetComponentsInChildren<DoorController>(true))
        {
            var door = button.animator;
            var reportsTo = door != null && door.doorOpenPercentBinding != null ? door.doorOpenPercentBinding.name : null;
            if (reportsTo is not (InnerAirlockDoor or Stairs)) continue;
            Add(button);
            Movers.Add(door.transform);
            if (!_doors.Exists(d => d.Door == door)) _doors.Add((door, door.open));
        }
        foreach (var lever in interior.GetComponentsInChildren<AirlockLever>(true))
        {
            Add(lever);
            if (lever.leverAnimator != null) Movers.Add(lever.leverAnimator.transform);
        }
        if (_doors.Count < 2 || _targets.Count < 4)
            App.Log.LogWarning($"[Boarding] Found only {_doors.Count} doors and {_targets.Count} controls in the cabin");
    }

    private void Add(Component control)
    {
        Movers.Add(control.transform);
        var target = control.GetComponentInParent<InteractTarget>();
        if (target != null) _targets.Add(target);
    }

    internal bool Contains(InteractTarget target) => target != null && _targets.Exists(t => t == target);

    /// <summary>The visit is over: leaves the doors of our own truck as they were.</summary>
    internal void Restore()
    {
        foreach (var (door, wasOpen) in _doors)
        {
            if (door == null || door.open == wasOpen) continue;
            if (wasOpen) door.Open();
            else door.CloseImmediate();
        }
    }
}
