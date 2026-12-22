using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Shared.Dto;
using UnityEngine;

namespace StarTruckMP.Client.Interaction;

/// <summary>Describes the game's items for the network and makes them again on the other side.</summary>
internal static class Items
{
    private const int MaxDepth = 3; // boxes in boxes in boxes

    /// <summary>
    /// Items that are only shown here and belong to another player's game. They must not end up in our save.
    /// The reference keeps the game's object alive, so its address can't be reused for another item.
    /// </summary>
    private static readonly Dictionary<IntPtr, GrabbableObject> Foreign = new();

    internal static bool IsForeign(GrabbableObject item) => item != null && Foreign.ContainsKey(item.Pointer);

    internal static void SetForeign(GrabbableObject item, bool foreign)
    {
        if (item is null) return;
        if (foreign) Foreign[item.Pointer] = item;
        else Foreign.Remove(item.Pointer);
    }

    /// <summary>Story items only make sense in the game of the player who has the job.</summary>
    internal static bool CanShare(GrabbableObject item)
    {
        if (item == null || item.description == null || item.description.IsQuestItem()) return false;
        var tag = item.instanceTag;
        if (!string.IsNullOrEmpty(tag) && !IsSalvage(item)) return false;
        foreach (var packed in GetContents(item))
            if (!CanShare(packed)) return false;
        return true;
    }

    /// <summary>Found floating in the sector. Everyone has their own until somebody picks one up.</summary>
    internal static bool IsSalvage(GrabbableObject item) =>
        item.instanceTag is { } tag && tag.StartsWith("salv:", StringComparison.Ordinal);

    internal static ContainerSlots GetSlots(GrabbableObject item) => item != null ? item.GetComponentInChildren<ContainerSlots>(true) : null;

    internal static List<GrabbableObject> GetContents(GrabbableObject item)
    {
        var result = new List<GrabbableObject>();
        var contents = GetSlots(item)?.contents;
        if (contents == null) return result;
        foreach (var packed in contents)
            if (packed?.item != null) result.Add(packed.item);
        return result;
    }

    /// <summary>The item and everything packed in it, the innermost last.</summary>
    internal static List<GrabbableObject> WithContents(GrabbableObject item)
    {
        var all = new List<GrabbableObject> { item };
        for (var i = 0; i < all.Count && all.Count < 200; i++) all.AddRange(GetContents(all[i]));
        return all;
    }

    internal static ItemDto Describe(GrabbableObject item, int depth = MaxDepth)
    {
        var dto = new ItemDto
        {
            Id = item.catalogueId ?? "",
            HitPoints = item.isDamageable ? item.damageableHitPoints : -1,
            PowerPoints = item.isChargeable ? item.chargeablePowerPoints : -1,
            FillAmount = item.isFillable ? item.fillableAmount : -1,
            UsesLeft = item.isConsumable ? item.consumableNumUsesLeft : -1,
            Temperature = item.isTempSensitive ? item.tempSensCurrentTemperature : float.NaN
        };

        var slots = depth > 1 ? GetSlots(item) : null;
        if (slots == null || slots.contents == null) return dto;
        var packed = new List<PackedItemDto>();
        foreach (var content in slots.contents)
        {
            if (content?.item == null) continue;
            var cells = new List<int>();
            foreach (var cell in content.slot.cellsOccupied) cells.Add(slots.GetCellIndexOfDescription(cell));
            packed.Add(new PackedItemDto { Cells = cells.ToArray(), Rotation = content.slot.rotation, Item = Describe(content.item, depth - 1) });
        }
        dto.Contents = packed.ToArray();
        return dto;
    }

    /// <summary>
    /// Makes an item with its contents. It may take a few frames until <paramref name="created"/> is called for
    /// it and for each thing packed in it. False when this game doesn't know the item (a newer game version).
    /// </summary>
    internal static bool Spawn(ItemDto item, Vector3 scenePos, Quaternion rotation, Vector3 velocity, Vector3 spin,
        GrabbableObject.PhysicsMode mode, Action<GrabbableObject> created)
    {
        if (item == null || string.IsNullOrEmpty(item.Id) || GrabbableTracker.instance == null) return false;
        if (GrabbableTracker.GetItemDescriptionById(item.Id) == null)
        {
            App.Log.LogWarning($"[Items] Unknown item '{item.Id}'");
            return false;
        }

        Action<GrabbableObject> done = made =>
        {
            try
            {
                if (made == null) return;
                Apply(item, made);
                created(made);
                foreach (var packed in item.Contents ?? [])
                    SpawnPacked(made, packed, mode, created);
            }
            catch (Exception ex)
            {
                App.Log.LogError($"[Items] Could not finish item '{item.Id}':");
                App.Log.LogError(ex);
            }
        };
        // Unlike everything else about items, this wants floating-origin world space.
        GrabbableTracker.Spawn(item.Id, NetCoords.ToWorld(scenePos), rotation, velocity, spin, mode, mode == GrabbableObject.PhysicsMode.INTERNAL, done);
        return true;
    }

    private static void SpawnPacked(GrabbableObject box, PackedItemDto packed, GrabbableObject.PhysicsMode mode, Action<GrabbableObject> created)
    {
        var slots = GetSlots(box);
        var cells = packed?.Cells;
        if (slots == null || cells is not { Length: > 0 } || packed.Item == null) return;
        var size = slots.columns * slots.rows;
        foreach (var cell in cells)
            if (cell < 0 || cell >= size) return;

        Spawn(packed.Item, box.transform.position, box.transform.rotation, Vector3.zero, Vector3.zero, mode, content =>
        {
            // Anything can have happened to the box since.
            var current = GetSlots(box);
            if (current != null && content.catalogueId == packed.Item.Id && content.transform.parent != current.transform)
                current.AddToSlot(new Il2CppStructArray<int>(cells), content, packed.Rotation);
            created(content);
        });
    }

    private static void Apply(ItemDto from, GrabbableObject item)
    {
        if (from.HitPoints >= 0 && item.isDamageable) item.damageableHitPoints = from.HitPoints;
        if (from.PowerPoints >= 0 && item.isChargeable) item.chargeablePowerPoints = from.PowerPoints;
        if (from.FillAmount >= 0 && item.isFillable) item.fillableAmount = from.FillAmount;
        if (from.UsesLeft >= 0 && item.isConsumable) item.consumableNumUsesLeft = from.UsesLeft;
        if (float.IsFinite(from.Temperature) && item.isTempSensitive) item.tempSensCurrentTemperature = from.Temperature;
    }

    internal static GrabbableObject Held => GrabController.instance != null ? GrabController.instance.grabbable : null;

    /// <summary>The game would keep offering to pick up an item that is gone, until the player looks at another one.</summary>
    private static void LookAway(GrabbableObject item)
    {
        var gaze = InteractRaycaster.instance;
        if (gaze == null || gaze.currentSelection == null || !gaze.currentSelection.transform.IsChildOf(item.transform)) return;
        foreach (var collider in item.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
        gaze.RaycastUpdate();
    }

    /// <summary>Removes an item from this game, out of the player's hands if necessary.</summary>
    internal static void Remove(GrabbableObject item)
    {
        if (item is null) return;
        SetForeign(item, false);
        if (item == null) return;
        var held = Held;
        if (held != null && held.Pointer == item.Pointer) GrabController.instance.RemoveHeldGrabbable();
        LookAway(item);
        GrabbableTracker.Despawn(item);
    }
}