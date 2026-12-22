using StarTruckMP.Shared.Dto;
using UnityEngine;

namespace StarTruckMP.Client.Interaction;

/// <summary>Shows what another player carries, in the hands of their character. It can't be touched.</summary>
internal sealed class HeldItem
{
    private static readonly Vector3 InHands = new(0f, 0.02f, 0.52f); // from the chest

    private string _id = "";
    private int _request;
    private GrabbableObject _item;

    internal bool IsHolding => _id.Length > 0;

    internal void Show(string id, Transform chest)
    {
        id ??= "";
        if (id == _id) return;
        Clear();
        _id = id;
        if (id.Length == 0 || chest == null) return;

        var request = _request;
        Items.Spawn(new ItemDto { Id = id }, chest.position, chest.rotation, Vector3.zero, Vector3.zero,
            GrabbableObject.PhysicsMode.EXTERNAL, item =>
            {
                if (request != _request || chest == null)
                {
                    Items.Remove(item);
                    return;
                }
                Items.SetForeign(item, true);
                item.physicsMode = GrabbableObject.PhysicsMode.CONTAINED;
                foreach (var collider in item.GetComponentsInChildren<Collider>(true)) collider.enabled = false;
                item.transform.SetParent(chest, false);
                item.transform.localPosition = InHands;
                item.transform.localRotation = Quaternion.identity;
                _item = item;
            });
    }

    internal void Clear()
    {
        _request++;
        _id = "";
        Items.Remove(_item);
        _item = null;
    }
}