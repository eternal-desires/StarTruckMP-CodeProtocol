using System;
using System.Collections.Generic;
using System.Linq;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;
using UnityEngine;
using Quaternion = UnityEngine.Quaternion;
using Vector3 = UnityEngine.Vector3;

namespace StarTruckMP.Client.Interaction;

/// <summary>
/// Loose items that everyone in the sector can see and take: what players drop in space, and what lies
/// around in a truck while it has visitors.
///
/// Each item belongs to exactly one player's game (and save). The others get a copy of it that is taken
/// away again when somebody picks the item up; whoever does that first, as the server sees it, gets it.
/// </summary>
internal sealed class SharedItems
{
    private const double ScanInterval = 0.25;
    private const double DriftResend = 5.0;               // seconds between corrections of a drifting item
    private const float MovedInTruck = 0.12f, MovedInSpace = 0.6f; // metres before a new position is worth sending
    private const float CopyOff = 1.5f, CopyLost = 60f;    // metres a copy may be away from where its owner has it

    private sealed class Entry
    {
        internal int Id, Owner;
        internal ItemDto Item;
        internal ItemPlaceDto Place;
        internal GrabbableObject Object;
        internal readonly List<GrabbableObject> Parts = new(); // the item and what is packed in it
        internal bool Loading, Taking, Unpacked;
        internal double PlacedAt;                              // when Place was right
    }

    private readonly Interactions _interactions;
    private readonly Dictionary<int, Entry> _entries = new();
    private readonly Dictionary<int, GrabbableObject> _offered = new();         // dropped, the server hasn't answered yet
    private readonly Dictionary<IntPtr, GrabbableObject> _handled = new();      // had in our hands since we came here
    private int _nextKey = 1;
    private double _nextScan;
    private IntPtr _lastHeld;

    internal SharedItems(Interactions interactions) => _interactions = interactions;

    internal int Count => _entries.Count;

    internal void Tick()
    {
        if (PlayerState.Truck == null || GrabbableTracker.instance == null) return;
        CheckHands();
        FixVehicles();
        foreach (var entry in _entries.Values)
        {
            if (entry.Object != null || entry.Loading || !IsWanted(entry)) continue;
            // Our own items exist already, except what a visitor just put down here.
            if (entry.Owner == Network.NetId && entry.Parts.Count > 0) continue;
            Create(entry);
        }

        if (FrameClock.Now < _nextScan) return;
        _nextScan = FrameClock.Now + ScanInterval;
        CheckEntries();
        Discover();
    }

    #region Our side

    /// <summary>An item in our hands isn't up for grabs any more.</summary>
    private void CheckHands()
    {
        var held = Items.Held;
        var pointer = held != null ? held.Pointer : IntPtr.Zero;
        if (pointer == _lastHeld) return;
        _lastHeld = pointer;
        if (held == null) return;
        _handled[pointer] = held;
        if (Find(held) is { } entry) Take(entry);
    }

    private Entry Find(GrabbableObject item)
    {
        foreach (var entry in _entries.Values)
            if (entry.Object is not null && entry.Object.Pointer == item.Pointer) return entry;
        return null;
    }

    private static void Take(Entry entry)
    {
        if (entry.Taking) return;
        entry.Taking = true;
        Send(new SharedItemCmd { Action = ItemAction.Take, ItemId = entry.Id });
    }

    private static void Send(SharedItemCmd cmd) => Network.SendServerMessage(cmd, PacketType.SharedItem);

    /// <summary>Offers items that became loose: dropped in space, or lying in a truck with visitors.</summary>
    private void Discover()
    {
        foreach (var dead in _handled.Where(h => h.Value == null).Select(h => h.Key).ToArray()) _handled.Remove(dead);

        var known = new HashSet<IntPtr>();
        foreach (var entry in _entries.Values)
            foreach (var part in entry.Parts)
                if (part is not null) known.Add(part.Pointer);
        foreach (var offered in _offered.Values)
            if (offered is not null) known.Add(offered.Pointer);

        var tracked = GrabbableTracker.instance.trackedObjects;
        for (var i = 0; i < tracked.Count; i++)
        {
            var item = tracked[i];
            if (item == null || !item.IsInitialised || item.Pointer == _lastHeld || known.Contains(item.Pointer) || Items.IsForeign(item)) continue;
            if (!TryGetPlace(item, out var place)) continue;
            if (Items.IsSalvage(item) && !_handled.ContainsKey(item.Pointer)) continue;
            if (!Items.CanShare(item)) continue;

            var key = _nextKey++;
            _offered[key] = item;
            Send(new SharedItemCmd { Action = ItemAction.Drop, Key = key, Place = place, Item = Items.Describe(item) });
        }
    }

    /// <summary>Where a loose item is, or false when nobody else could reach it.</summary>
    private bool TryGetPlace(GrabbableObject item, out ItemPlaceDto place)
    {
        place = null;
        var t = item.transform;
        if (item.physicsMode == GrabbableObject.PhysicsMode.EXTERNAL)
        {
            var body = item.rb;
            place = new ItemPlaceDto
            {
                Position = NetCoords.ToWorld(t.position).ToShared(),
                Rotation = t.rotation.ToShared(),
                Velocity = (body != null ? body.velocity : Vector3.zero).ToShared(),
                AngVel = (body != null ? body.angularVelocity : Vector3.zero).ToShared()
            };
            return true;
        }
        if (item.physicsMode != GrabbableObject.PhysicsMode.INTERNAL || item.tracker == null || !item.twinReady) return false;

        var boarding = _interactions.Boarding;
        int vehicle;
        Transform frame;
        if (boarding.IsAboard && item.tracker.worldVehicle == boarding.Frame) (vehicle, frame) = (boarding.HostId, boarding.Frame);
        else if (_interactions.HasVisitors) (vehicle, frame) = (Network.NetId, PlayerState.Truck.transform);
        else return false;

        place = new ItemPlaceDto
        {
            Vehicle = vehicle,
            Position = frame.InverseTransformPoint(t.position).ToShared(),
            Rotation = (Quaternion.Inverse(frame.rotation) * t.rotation).ToShared()
        };
        return true;
    }

    /// <summary>Keeps the server up to date about our own items, and notices boxes that were packed or unpacked.</summary>
    private void CheckEntries()
    {
        foreach (var entry in _entries.Values.ToArray())
        {
            if (entry.Taking || entry.Loading) continue;

            if (entry.Object != null && Items.GetSlots(entry.Object) != null)
            {
                // Its contents arrive one by one; from then on a difference is somebody's doing.
                var packed = Items.GetContents(entry.Object).Count;
                if (packed == entry.Item.Contents.Length) entry.Unpacked = true;
                else if (entry.Unpacked)
                {
                    Take(entry); // once it is ours it is offered again as it is now
                    continue;
                }
            }

            if (entry.Owner != Network.NetId)
            {
                KeepInPlace(entry);
                continue;
            }
            if (entry.Parts.Count == 0) continue;
            if (entry.Object == null || !TryGetPlace(entry.Object, out var place) || place.Vehicle != entry.Place.Vehicle)
            {
                Send(new SharedItemCmd { Action = ItemAction.Withdraw, ItemId = entry.Id });
                _entries.Remove(entry.Id);
                continue;
            }

            var age = (float)(FrameClock.Now - entry.PlacedAt);
            var velocity = entry.Place.Velocity.ToUnity();
            var expected = entry.Place.Position.ToUnity() + Drift(entry);
            var moved = (place.Position.ToUnity() - expected).magnitude;
            var drifting = place.Vehicle == -1 && velocity.sqrMagnitude > 0.01f && age > DriftResend;
            if (moved < (place.Vehicle == -1 ? MovedInSpace : MovedInTruck) && !drifting) continue;
            entry.Place = place;
            entry.PlacedAt = FrameClock.Now;
            Send(new SharedItemCmd { Action = ItemAction.Move, ItemId = entry.Id, Place = place });
        }
    }

    /// <summary>
    /// A copy in space can be bumped away here while nothing happened to the item in its owner's game.
    /// Lets it fly back, so that everyone keeps seeing it at the same place.
    /// </summary>
    private void KeepInPlace(Entry entry)
    {
        if (entry.Object == null || entry.Place.Vehicle != -1 || entry.Object.physicsMode != GrabbableObject.PhysicsMode.EXTERNAL) return;
        var body = entry.Object.rb;
        if (body == null || body.isKinematic || !TryGetScenePlace(entry, false, out var position, out var rotation)) return;
        var off = position - entry.Object.transform.position;
        if (off.sqrMagnitude < CopyOff * CopyOff) return;
        if (off.sqrMagnitude > CopyLost * CopyLost) entry.Object.Reposition(position, rotation);
        body.velocity = entry.Place.Velocity.ToUnity() + (off.sqrMagnitude > CopyLost * CopyLost ? Vector3.zero : off);
    }

    #endregion

    #region What the server says

    internal void Handle(SharedItemDto dto)
    {
        switch (dto.Event)
        {
            case ItemEvent.Added: Added(dto); break;
            case ItemEvent.Moved: Moved(dto); break;
            case ItemEvent.Taken: Gone(dto, true); break;
            case ItemEvent.Removed: Gone(dto, false); break;
        }
    }

    private void Added(SharedItemDto dto)
    {
        if (dto.Item == null || dto.Place == null || _entries.ContainsKey(dto.ItemId)) return;
        var entry = new Entry { Id = dto.ItemId, Owner = dto.Owner, Item = dto.Item, Place = dto.Place, PlacedAt = FrameClock.Now };

        if (dto.By == Network.NetId)
        {
            if (!_offered.Remove(dto.Key, out var item))
            {
                // Offered before a warp or a reload; the object is gone.
                if (dto.Owner == Network.NetId) Send(new SharedItemCmd { Action = ItemAction.Withdraw, ItemId = dto.ItemId });
                return;
            }
            entry.Object = item;
            if (item != null) entry.Parts.AddRange(Items.WithContents(item));
            _entries[entry.Id] = entry;

            // Put down in another truck, it is part of that player's game now and ours is the copy.
            if (dto.Owner != Network.NetId)
                foreach (var part in entry.Parts) Items.SetForeign(part, true);
            // Picked up again or packed away in the meantime.
            if (item == null || item.Pointer == _lastHeld || item.physicsMode == GrabbableObject.PhysicsMode.CONTAINED) Take(entry);
            return;
        }
        _entries[entry.Id] = entry;
    }

    private void Moved(SharedItemDto dto)
    {
        if (dto.Place == null || !_entries.TryGetValue(dto.ItemId, out var entry) || entry.Owner == Network.NetId) return;
        entry.Place = dto.Place;
        entry.PlacedAt = FrameClock.Now;
        if (entry.Object == null || entry.Taking) return;

        if (!TryGetScenePlace(entry, false, out var position, out var rotation)) return;
        entry.Object.Reposition(position, rotation);
        if (dto.Place.Vehicle != -1 || entry.Object.rb == null || entry.Object.rb.isKinematic) return;
        entry.Object.rb.velocity = dto.Place.Velocity.ToUnity();
        entry.Object.rb.angularVelocity = dto.Place.AngVel.ToUnity();
    }

    private void Gone(SharedItemDto dto, bool taken)
    {
        if (!_entries.Remove(dto.ItemId, out var entry)) return;
        if (taken && dto.By == Network.NetId)
        {
            foreach (var part in entry.Parts) Items.SetForeign(part, false); // ours from now on
            return;
        }
        if (!taken && entry.Owner == Network.NetId) return; // still ours, only not on offer any more

        if (taken && (entry.Taking || (entry.Object != null && Items.Held is { } held && held.Pointer == entry.Object.Pointer)))
            _interactions.Notify($"{_interactions.NameOf(dto.By)} was faster.");
        Discard(entry);
    }

    #endregion

    #region Copies of other players' items

    private bool IsWanted(Entry entry) =>
        entry.Place.Vehicle == -1 || entry.Place.Vehicle == Network.NetId ||
        (_interactions.Boarding.IsAboard && _interactions.Boarding.HostId == entry.Place.Vehicle);

    /// <summary>How far an item in space has floated since its place was known. Dust and debris slow it down a little.</summary>
    private static Vector3 Drift(Entry entry)
    {
        var age = (float)(FrameClock.Now - entry.PlacedAt);
        var drag = entry.Object != null && entry.Object.rb != null ? entry.Object.rb.drag : 0f;
        return entry.Place.Velocity.ToUnity() * (drag > 0.001f ? (1f - Mathf.Exp(-drag * age)) / drag : age);
    }

    /// <param name="spawning">The game puts new items into our own truck first, whichever truck they are for.</param>
    private bool TryGetScenePlace(Entry entry, bool spawning, out Vector3 position, out Quaternion rotation)
    {
        var place = entry.Place;
        position = place.Position.ToUnity();
        rotation = place.Rotation.ToUnity();
        if (place.Vehicle == -1)
        {
            position = NetCoords.ToScene(position + Drift(entry));
            return true;
        }
        var frame = spawning || place.Vehicle == Network.NetId ? PlayerState.Truck.transform : _interactions.Boarding.Frame;
        if (frame == null) return false;
        position = frame.TransformPoint(position);
        rotation = frame.rotation * rotation;
        return true;
    }

    private void Create(Entry entry)
    {
        if (!TryGetScenePlace(entry, true, out var position, out var rotation)) return;
        entry.Loading = true;
        var inSpace = entry.Place.Vehicle == -1;
        var known = Items.Spawn(entry.Item, position, rotation,
            inSpace ? entry.Place.Velocity.ToUnity() : Vector3.zero, inSpace ? entry.Place.AngVel.ToUnity() : Vector3.zero,
            inSpace ? GrabbableObject.PhysicsMode.EXTERNAL : GrabbableObject.PhysicsMode.INTERNAL,
            item =>
            {
                entry.Loading = false;
                if (!_entries.TryGetValue(entry.Id, out var current) || current != entry || !IsWanted(entry))
                {
                    Items.Remove(item); // taken while it was loading
                    return;
                }
                entry.Object ??= item; // the item itself comes first, then what is packed in it
                entry.Parts.Add(item);
                if (entry.Owner != Network.NetId) Items.SetForeign(item, true);
            });
        if (!known) entry.Loading = true; // don't try again
    }

    /// <summary>Items in another truck, and what we carry there, have to move along with that truck.</summary>
    private void FixVehicles()
    {
        var boarding = _interactions.Boarding;
        var ours = PlayerState.Truck.transform;
        var here = boarding.IsAboard ? boarding.Frame : ours;
        SetVehicle(Items.Held, here);

        foreach (var entry in _entries.Values.ToArray())
        {
            if (entry.Object == null || entry.Taking || entry.Owner == Network.NetId || entry.Place.Vehicle == -1) continue;
            if (IsWanted(entry))
            {
                // The game places a new item in our own truck, at the same spot; move it over once that is done.
                if (entry.Object.twinReady && SetVehicle(entry.Object, here) && TryGetScenePlace(entry, false, out var position, out var rotation))
                    entry.Object.Reposition(position, rotation);
            }
            else
            {
                Discard(entry); // we left that truck; it comes back when we do
                entry.Object = null;
                entry.Parts.Clear();
                entry.Unpacked = false;
            }
        }
    }

    private static bool SetVehicle(GrabbableObject item, Transform vehicle)
    {
        if (item == null || vehicle == null || item.tracker == null || item.tracker.worldVehicle == vehicle) return false;
        item.worldVehicle = vehicle;
        item.tracker.worldVehicle = vehicle;
        return true;
    }

    private static void Discard(Entry entry)
    {
        for (var i = entry.Parts.Count - 1; i >= 0; i--) Items.Remove(entry.Parts[i]);
    }

    #endregion

    /// <summary>We left a truck: what is still ours there (story items nobody else can have) comes home with us.</summary>
    internal void BringHome(Transform from)
    {
        if (GrabbableTracker.instance == null || PlayerState.Truck == null) return;
        var tracked = GrabbableTracker.instance.trackedObjects;
        for (var i = 0; i < tracked.Count; i++)
        {
            var item = tracked[i];
            if (item == null || Items.IsForeign(item) || item.tracker == null || item.tracker.worldVehicle != from) continue;
            SetVehicle(item, PlayerState.Truck.transform);
        }
    }

    /// <summary>The last visitor left: what lies in our truck is ours alone again.</summary>
    internal void WithdrawTruck()
    {
        foreach (var entry in _entries.Values.Where(e => e.Owner == Network.NetId && e.Place.Vehicle == Network.NetId).ToArray())
        {
            Send(new SharedItemCmd { Action = ItemAction.Withdraw, ItemId = entry.Id });
            _entries.Remove(entry.Id);
        }
    }

    /// <summary>New sector or no connection: the copies go, our own items stay.</summary>
    internal void Reset()
    {
        foreach (var entry in _entries.Values)
            if (entry.Owner != Network.NetId) Discard(entry);
        _entries.Clear();
        _offered.Clear();
        _handled.Clear();
        _lastHeld = IntPtr.Zero;
    }
}