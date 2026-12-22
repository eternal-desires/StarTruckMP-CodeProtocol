using LiteNetLib;
using Microsoft.Extensions.Logging;
using StarTruckMP.Server.Entities;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;

namespace StarTruckMP.Server.Server;

/// <summary>
/// What players do with each other (protocol 7+): how their characters move, visits and tows that both
/// sides agreed to, and loose items anyone can take. Only players in the same sector take part, and the
/// server ends everything when one of them leaves the sector. All of it runs on the polling thread.
/// </summary>
public partial class ServerManager
{
    private static readonly TimeSpan AskLifetime = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan AskInterval = TimeSpan.FromSeconds(1);

    private const int MaxItemsPerPlayer = 150;
    private const int MaxPackedItems = 64;     // in one box, boxes in it included
    private const int MaxPackDepth = 3;

    private sealed record Ask(RequestKind Kind, int From, int To, DateTime Expires);

    private sealed class SharedItem
    {
        public required int Id { get; init; }
        public required int Owner { get; init; }
        public required int By { get; init; }
        public required int Key { get; init; }
        public required string Sector { get; init; }
        public required ItemDto Item { get; init; }
        public required ItemPlaceDto Place { get; set; }
    }

    private readonly List<Ask> _asks = [];
    private readonly Dictionary<int, SharedItem> _items = new();
    private int _nextItemId = 1;

    #region Helpers

    private static bool CanInteract(Player player) =>
        player is { HandshakeCompleted: true, ProtocolVersion: >= NetProtocol.InteractionVersion } && player.Sector != "none";

    private Player? Partner(Player player, int otherId) =>
        otherId != player.Id && _playerContainer.TryGetPlayer(otherId, out var other) && other is not null &&
        CanInteract(player) && CanInteract(other) && other.Sector == player.Sector ? other : null;

    private void SendToSector(byte[] payload, string sector, int exceptPeerId, DeliveryMethod method)
    {
        foreach (var player in _playerContainer.SnapshotPlayers())
            if (player.Id != exceptPeerId && player.Sector == sector && CanInteract(player))
                QueueSendToPeer(payload, player.Id, ReliableChannel, method);
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsFinite(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W) &&
        q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W > 0.01f;

    #endregion

    #region Characters

    private void HandlePlayerPose(Player player, byte[] raw)
    {
        if (!CanInteract(player)) return;
        var pose = PacketSerializer.Deserialize<PlayerPoseCmd>(raw);
        if (!IsFinite(pose.Position) || !IsFinite(pose.Rotation) || !IsFinite(pose.Velocity) ||
            !float.IsFinite(pose.LookYaw) || !float.IsFinite(pose.LookPitch)) return;
        // Nobody walks around in a truck that they were not let into.
        if (pose.Vehicle != -1 && pose.Vehicle != player.Id && pose.Vehicle != player.Visiting) return;
        pose.HeldItem = Clip(pose.HeldItem, 64);
        player.Pose = pose;

        var dto = new PlayerPoseDto { NetId = player.Id, Pose = pose };
        SendToSector(dto.Serialize(PacketType.PlayerPose), player.Sector, player.Id, DeliveryMethod.Unreliable);
    }

    #endregion

    #region Visits and tows

    private void HandlePlayerRequest(Player player, byte[] raw)
    {
        var request = PacketSerializer.Deserialize<PlayerRequestCmd>(raw);
        if (request.Kind is not (RequestKind.Board or RequestKind.Tow)) return;
        var now = DateTime.UtcNow;
        _asks.RemoveAll(a => a.Expires < now);

        switch (request.Action)
        {
            case RequestAction.Ask:
                if (Partner(player, request.Target) is not { } asked || now - player.LastAsk < AskInterval ||
                    !IsFree(request.Kind, player, asked))
                {
                    SendRequest(player.Id, request.Kind, RequestAction.Decline, request.Target);
                    return;
                }
                player.LastAsk = now;
                _asks.RemoveAll(a => a.Kind == request.Kind && a.From == player.Id);
                _asks.Add(new Ask(request.Kind, player.Id, asked.Id, now + AskLifetime));
                SendRequest(asked.Id, request.Kind, RequestAction.Ask, player.Id);
                break;

            case RequestAction.Accept:
                var answered = _asks.RemoveAll(a => a.Kind == request.Kind && a.From == request.Target && a.To == player.Id) > 0;
                if (!answered || Partner(player, request.Target) is not { } asker || !IsFree(request.Kind, asker, player))
                {
                    SendRequest(player.Id, request.Kind, RequestAction.End, request.Target);
                    return;
                }
                if (request.Kind == RequestKind.Board) asker.Visiting = player.Id;
                else (asker.Towing, player.TowedBy) = (player.Id, asker.Id);
                _logger.LogInformation("'{Asker}' {What} '{Target}'", asker.Name, request.Kind == RequestKind.Board ? "comes aboard" : "tows", player.Name);
                SendRequest(asker.Id, request.Kind, RequestAction.Accept, player.Id);
                break;

            case RequestAction.Decline:
                if (_asks.RemoveAll(a => a.Kind == request.Kind && a.From == request.Target && a.To == player.Id) > 0)
                    SendRequest(request.Target, request.Kind, RequestAction.Decline, player.Id);
                break;

            case RequestAction.End:
                var withdrawn = _asks.RemoveAll(a => a.Kind == request.Kind && a.From == player.Id && a.To == request.Target) > 0;
                if (EndBetween(request.Kind, player, request.Target) || withdrawn)
                    SendRequest(request.Target, request.Kind, RequestAction.End, player.Id);
                break;
        }
    }

    /// <summary>A player can be in one truck at a time, and a truck pulls or is pulled by one other truck.</summary>
    private static bool IsFree(RequestKind kind, Player asker, Player asked) => kind == RequestKind.Board
        ? asker.Visiting == -1
        : asker.Towing == -1 && asker.TowedBy == -1 && asked.Towing == -1 && asked.TowedBy == -1;

    private void SendRequest(int to, RequestKind kind, RequestAction action, int from)
    {
        var dto = new PlayerRequestDto { Kind = kind, Action = action, From = from };
        QueueSendToPeer(dto.Serialize(PacketType.PlayerRequest), to, ReliableChannel, DeliveryMethod.ReliableOrdered);
    }

    private bool EndBetween(RequestKind kind, Player player, int otherId)
    {
        _playerContainer.TryGetPlayer(otherId, out var other);
        var ended = false;
        if (kind == RequestKind.Board)
        {
            if (player.Visiting == otherId) { player.Visiting = -1; ended = true; }
            if (other?.Visiting == player.Id) { other.Visiting = -1; ended = true; }
            return ended;
        }
        if (player.Towing == otherId) { player.Towing = -1; if (other is not null) other.TowedBy = -1; ended = true; }
        if (player.TowedBy == otherId) { player.TowedBy = -1; if (other is not null) other.Towing = -1; ended = true; }
        return ended;
    }

    private void HandleTowPosition(Player player, byte[] raw)
    {
        var tow = PacketSerializer.Deserialize<TowPositionCmd>(raw);
        if (player.Towing == -1 || tow.Target != player.Towing || !IsFinite(tow.Position) || !IsFinite(tow.Rotation)) return;
        var dto = new TowPositionDto { Tower = player.Id, Position = tow };
        SendToSector(dto.Serialize(PacketType.TowPosition), player.Sector, player.Id, DeliveryMethod.Unreliable);
    }

    /// <summary>The player leaves the sector or the server: ends what they were part of and takes their items away.</summary>
    private void EndInteractions(Player player)
    {
        foreach (var ask in _asks.Where(a => a.From == player.Id || a.To == player.Id).ToArray())
        {
            _asks.Remove(ask);
            SendRequest(ask.From == player.Id ? ask.To : ask.From, ask.Kind, RequestAction.End, player.Id);
        }

        foreach (var other in _playerContainer.SnapshotPlayers())
        {
            if (other.Id == player.Id) continue;
            foreach (var kind in new[] { RequestKind.Board, RequestKind.Tow })
            {
                if (!EndBetween(kind, player, other.Id)) continue;
                SendRequest(other.Id, kind, RequestAction.End, player.Id);
                SendRequest(player.Id, kind, RequestAction.End, other.Id);
            }
        }
        player.Visiting = player.Towing = player.TowedBy = -1;

        // The items stay in their owner's game, so nobody else may take them any more.
        foreach (var item in _items.Values.Where(i => i.Owner == player.Id).ToArray())
            RemoveItem(item, ItemEvent.Removed, player.Id);
    }

    #endregion

    #region Loose items

    private void HandleSharedItem(Player player, byte[] raw)
    {
        if (!CanInteract(player)) return;
        var cmd = PacketSerializer.Deserialize<SharedItemCmd>(raw);

        if (cmd.Action == ItemAction.Drop)
        {
            HandleItemDrop(player, cmd);
            return;
        }

        if (!_items.TryGetValue(cmd.ItemId, out var item) || item.Sector != player.Sector)
        {
            // Somebody was faster, or the owner left.
            if (cmd.Action == ItemAction.Take)
                QueueSendToPeer(new SharedItemDto { Event = ItemEvent.Removed, ItemId = cmd.ItemId, By = -1 }.Serialize(PacketType.SharedItem),
                    player.Id, ReliableChannel, DeliveryMethod.ReliableOrdered);
            return;
        }

        switch (cmd.Action)
        {
            case ItemAction.Take:
                if (item.Place.Vehicle != -1 && item.Place.Vehicle != player.Id && item.Place.Vehicle != player.Visiting) return;
                RemoveItem(item, ItemEvent.Taken, player.Id);
                break;
            case ItemAction.Move:
                if (item.Owner != player.Id || !IsPlaceFor(player, cmd.Place)) return;
                item.Place = cmd.Place!;
                SendToSector(new SharedItemDto { Event = ItemEvent.Moved, ItemId = item.Id, By = player.Id, Owner = item.Owner, Place = item.Place }
                    .Serialize(PacketType.SharedItem), item.Sector, player.Id, DeliveryMethod.ReliableOrdered);
                break;
            case ItemAction.Withdraw:
                if (item.Owner == player.Id) RemoveItem(item, ItemEvent.Removed, player.Id);
                break;
        }
    }

    private void HandleItemDrop(Player player, SharedItemCmd cmd)
    {
        var budget = MaxPackedItems;
        if (!IsPlaceFor(player, cmd.Place) || SanitizeItem(cmd.Item, MaxPackDepth, ref budget) is not { } clean) return;

        // What a visitor puts down in a truck belongs to that truck from then on.
        var owner = cmd.Place!.Vehicle == -1 ? player.Id : cmd.Place.Vehicle;
        if (_items.Values.Count(i => i.Owner == owner) >= MaxItemsPerPlayer)
        {
            _logger.LogWarning("'{Name}' shares too many items, ignoring {Item}", player.Name, clean.Id);
            return;
        }

        var item = new SharedItem { Id = _nextItemId++, Owner = owner, By = player.Id, Key = cmd.Key, Sector = player.Sector, Item = clean, Place = cmd.Place };
        _items.Add(item.Id, item);
        // To the sender too: it learns the item's number from it.
        SendToSector(ToAdded(item).Serialize(PacketType.SharedItem), item.Sector, -1, DeliveryMethod.ReliableOrdered);
        _logger.LogDebug("'{Name}' shares {Item} as {Id}", player.Name, clean.Id, item.Id);
    }

    private static bool IsPlaceFor(Player player, ItemPlaceDto? place) =>
        place is not null && (place.Vehicle == -1 || place.Vehicle == player.Id || place.Vehicle == player.Visiting) &&
        IsFinite(place.Position) && IsFinite(place.Rotation) && IsFinite(place.Velocity) && IsFinite(place.AngVel);

    private static SharedItemDto ToAdded(SharedItem item) => new()
    {
        Event = ItemEvent.Added, ItemId = item.Id, By = item.By, Owner = item.Owner, Key = item.Key, Place = item.Place, Item = item.Item
    };

    private void RemoveItem(SharedItem item, ItemEvent why, int by)
    {
        _items.Remove(item.Id);
        SendToSector(new SharedItemDto { Event = why, ItemId = item.Id, By = by, Owner = item.Owner }.Serialize(PacketType.SharedItem),
            item.Sector, -1, DeliveryMethod.ReliableOrdered);
    }

    private void SendSectorItems(Player player)
    {
        if (!CanInteract(player)) return;
        foreach (var item in _items.Values.Where(i => i.Sector == player.Sector))
            QueueSendToPeer(ToAdded(item).Serialize(PacketType.SharedItem), player.Id, ReliableChannel, DeliveryMethod.ReliableOrdered);
    }

    private static ItemDto? SanitizeItem(ItemDto? item, int depth, ref int budget)
    {
        if (item is null || depth <= 0 || budget-- <= 0) return null;
        var id = Clip(item.Id, 64);
        if (id.Length == 0) return null;

        var contents = new List<PackedItemDto>();
        foreach (var packed in item.Contents ?? [])
        {
            if (packed is null || SanitizeItem(packed.Item, depth - 1, ref budget) is not { } inner) continue;
            contents.Add(new PackedItemDto
            {
                Cells = (packed.Cells ?? []).Take(64).ToArray(),
                Rotation = float.IsFinite(packed.Rotation) ? packed.Rotation : 0f,
                Item = inner
            });
        }
        return new ItemDto
        {
            Id = id,
            HitPoints = Math.Max(-1, item.HitPoints),
            PowerPoints = Math.Max(-1, item.PowerPoints),
            FillAmount = Math.Max(-1, item.FillAmount),
            UsesLeft = Math.Max(-1, item.UsesLeft),
            Temperature = item.Temperature,
            Contents = contents.ToArray()
        };
    }

    #endregion
}