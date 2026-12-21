using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using StarTruckMP.Client.Patches;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;
using UnityEngine;
using UnityEngine.SceneManagement;
using Quaternion = UnityEngine.Quaternion;
using Vector3 = UnityEngine.Vector3;

namespace StarTruckMP.Client.Components;

/// <summary>
/// Keeps the state of every remote player (sector, livery, trailer, last position) and the
/// GameObjects that represent the ones in our sector.
///
/// Network callbacks arrive on the polling thread; they are queued and applied on the Unity
/// main thread in Update. Visuals exist only while the remote player is in the same sector as us,
/// and are created/destroyed whenever either side changes sector.
/// </summary>
public class NetworkEventsComponent : MonoBehaviour
{
    private readonly ConcurrentQueue<Action> _mainThread = new();
    private readonly Dictionary<int, RemotePlayer> _players = new();
    private string _localSector = "";

    /// <summary>The live instance, for the multiplayer menu (main thread only).</summary>
    internal static NetworkEventsComponent Instance { get; private set; }
    internal IEnumerable<RemotePlayer> Players => _players.Values;
    internal string LocalSector => _localSector;

    internal sealed class RemotePlayer
    {
        public int NetId;
        public string Name = "";
        public string Sector = "";
        public string Livery;
        public ExteriorDto Exterior;
        public int TrailerCount;
        public string TrailerLivery;
        public string TrailerCargoTypeId;
        public ContainerDto[] Containers = [];

        public bool HasTruckState, HasSuitState;
        public Vector3 TruckPos, TruckVel, SuitPos, SuitVel;
        public Quaternion TruckRot = Quaternion.identity, SuitRot = Quaternion.identity;

        // Visuals: only while in our sector.
        public GameObject TruckObj;
        public GameObject PlayerObj;
        public RemoteTransformComponent TruckMover;
        public RemoteTransformComponent SuitMover;
        public ExteriorView ExteriorView;

        public bool HasVisuals => TruckObj != null || PlayerObj != null;
    }

    private void Awake()
    {
        DontDestroyOnLoad(gameObject);
        Instance = this;
        Network.OnPlayerInfo += (id, name) => Enqueue(() => HandlePlayerInfo(id, name));

        Network.OnConnected += id => Enqueue(() => HandleConnected(id));
        Network.OnDisconnected += () => Enqueue(HandleDisconnected);
        Network.OnPlayerDisconnected += id => Enqueue(() => HandlePlayerDisconnected(id));
        Network.OnPlayerSectorUpdate += dto => Enqueue(() => HandlePlayerSectorUpdate(dto));
        Network.OnPlayerPositionUpdate += dto => Enqueue(() => HandlePlayerPositionUpdate(dto));
        Network.OnTruckLiveryUpdate += dto => Enqueue(() => HandleTruckLiveryUpdate(dto));
        Network.OnTrailerUpdate += dto => Enqueue(() => HandleTrailerUpdate(dto));
        GameEventsComponent.ArrivedAtSector += sector => Enqueue(() => HandleLocalSectorChanged(sector));

        App.Log.LogInfo("NetworkEventsComponent Awake and subscribed to network events");
    }

    private void Enqueue(Action action) => _mainThread.Enqueue(action);

    private void Update()
    {
        // Bounded so a burst of packets can't stall a frame.
        for (var i = 0; i < 512 && _mainThread.TryDequeue(out var action); i++)
        {
            try { action(); }
            catch (Exception ex)
            {
                App.Log.LogError("Error applying network update:");
                App.Log.LogError(ex);
            }
        }

        foreach (var player in _players.Values)
        {
            if (player.ExteriorView == null) continue;
            try { player.ExteriorView.Tick(); }
            catch (Exception ex)
            {
                App.Log.LogError($"({player.NetId}) Error updating truck exterior, keeping it as it is:");
                App.Log.LogError(ex);
                player.ExteriorView = null;
            }
        }
    }

    private RemotePlayer GetOrAdd(int netId)
    {
        if (!_players.TryGetValue(netId, out var player))
        {
            player = new RemotePlayer { NetId = netId };
            _players[netId] = player;
        }
        return player;
    }

    #region Visuals

    private bool ShouldHaveVisuals(RemotePlayer player) =>
        !string.IsNullOrEmpty(_localSector) && player.Sector == _localSector && PlayerState.Truck != null;

    /// <summary>Creates or destroys the player's visuals so they match the current sectors.</summary>
    private void Refresh(RemotePlayer player)
    {
        // The suit lives in the sector scene and dies with it (Unity null); rebuild both together.
        if (player.TruckObj != null && player.PlayerObj == null)
            DestroyVisuals(player);

        var want = ShouldHaveVisuals(player);
        if (want && !player.HasVisuals) CreateVisuals(player);
        else if (!want && player.HasVisuals) DestroyVisuals(player);
    }

    private void CreateVisuals(RemotePlayer player)
    {
        var netId = player.NetId;
        CreateTruck(player);

        player.PlayerObj = new GameObject($"RemotePlayer-{netId}");
        var sectorRoot = GameObject.Find("[Sector]");
        if (sectorRoot != null)
            SceneManager.MoveGameObjectToScene(player.PlayerObj, sectorRoot.scene);

        if (PlayerState.SpaceSuit != null)
        {
            var suit = Instantiate(PlayerState.SpaceSuit, player.PlayerObj.transform);
            suit.transform.localPosition = Vector3.zero;
            suit.transform.localRotation = Quaternion.identity;
            suit.name = $"ClientSuit-{netId}";
            if (PlayerState.SpaceSuitMats != null)
            {
                var renderer = suit.GetComponent<MeshRenderer>();
                if (renderer != null) renderer.materials = PlayerState.SpaceSuitMats;
            }
            StripSuit(suit);
            suit.SetActive(true);
        }
        else
        {
            App.Log.LogWarning($"({netId}) No space suit template found, remote player will be invisible outside the truck");
        }

        player.PlayerObj.SetActive(false); // shown on first position
        player.SuitMover = player.PlayerObj.AddComponent<RemoteTransformComponent>();
        player.SuitMover.RevealOnFirstUpdate = player.PlayerObj;
        if (player.HasSuitState) player.SuitMover.PushState(player.SuitPos, player.SuitRot, Vector3.zero);

        ApplyLivery(player);
        if (player.TrailerCount > 0) SpawnContainers(player);

        App.Log.LogInfo($"({netId}) Created remote player in sector {player.Sector}");
    }

    private void CreateTruck(RemotePlayer player)
    {
        player.TruckObj = TruckFactory.CreatePlayerTruck(VisibleTrailerCount(player), Vector3.zero, Quaternion.identity);
        if (player.TruckObj == null)
        {
            App.Log.LogError($"({player.NetId}) Failed to create player truck object");
            return;
        }

        player.TruckObj.name = $"PlayerTruck_Remote-{player.NetId}";
        player.TruckMover = player.TruckObj.GetComponent<RemoteTransformComponent>();

        // Hide until we know where it is, so it doesn't flash at the origin.
        var visual = player.TruckObj.transform.Find("NPCTruck");
        if (visual != null)
        {
            visual.gameObject.SetActive(false);
            player.TruckMover.RevealOnFirstUpdate = visual.gameObject;
        }

        // The player truck body (paint, colours, parts); the NPC model stays if that fails.
        player.ExteriorView = TruckExterior.Attach(player.TruckObj);

        if (player.HasTruckState)
            player.TruckMover.PushState(player.TruckPos, player.TruckRot, player.TruckVel);
    }

    private static void StripSuit(GameObject suit)
    {
        Destroy(suit.GetComponent<SpaceSuitController>());
        Destroy(suit.GetComponent<CapsuleCollider>());
        Destroy(suit.GetComponent<OutlinableSetterUpper>());
        Destroy(suit.GetComponent<EPOOutline.Outlinable>());
        Destroy(suit.GetComponent<EPOOutline.TargetStateListener>());
        Destroy(suit.GetComponent<MaterialSwitcher>());
        Destroy(suit.GetComponent<InteractTarget>());
        Destroy(suit.GetComponent<DoorController>());
        foreach (var collider in suit.GetComponentsInChildren<Collider>(true)) Destroy(collider);
    }

    private static void DestroyTruck(RemotePlayer player)
    {
        player.ExteriorView?.Dispose();
        player.ExteriorView = null;
        if (player.TruckObj != null) Destroy(player.TruckObj);
        player.TruckObj = null;
    }

    private static void DestroyVisuals(RemotePlayer player)
    {
        DestroyTruck(player);
        if (player.PlayerObj != null) Destroy(player.PlayerObj);
        player.TruckObj = null;
        player.PlayerObj = null;
        player.TruckMover = null;
        player.SuitMover = null;
        App.Log.LogInfo($"({player.NetId}) Removed remote player visuals");
    }

    private static void ApplyLivery(RemotePlayer player)
    {
        if (player.ExteriorView != null)
        {
            player.ExteriorView.Set(player.Exterior ?? new ExteriorDto { LiveryId = player.Livery ?? "" });
            return;
        }
        if (player.TruckObj == null || string.IsNullOrEmpty(player.Livery)) return;
        var customiser = player.TruckObj.GetComponentInChildren<AIVehicleCustomiser>(true);
        if (customiser != null) customiser.AssignCabLivery(player.Livery, 0f);
    }

    /// <summary>
    /// Removes a container spawned earlier into this slot. The slot doesn't keep a reference to it
    /// (m_currentContainer stays null for these trucks), but it is the only "(Clone)" child of the
    /// container root; the placeholder and hitch objects are part of the prefab.
    /// </summary>
    private static void ClearSpawnedContainer(AIVehicleContainerSlot slot)
    {
        var root = slot.m_containerRoot != null ? slot.m_containerRoot : slot.transform;
        for (var i = root.childCount - 1; i >= 0; i--)
        {
            var child = root.GetChild(i).gameObject;
            if (child.name.EndsWith("(Clone)")) Destroy(child);
        }
    }

    /// <summary>NPC truck prefabs exist for a limited number of trailers; longer multi-trailers are cut short.</summary>
    private static int VisibleTrailerCount(RemotePlayer player)
    {
        var count = Math.Max(player.Containers.Length, player.TrailerCount);
        var max = AIVehicleDef_Patch.Instance != null ? AIVehicleDef_Patch.Instance.MaxTrailers : count;
        return Math.Clamp(count, 0, Math.Max(0, max));
    }

    /// <summary>Fills the truck's container slots front to back with the player's actual cargo.</summary>
    private static void SpawnContainers(RemotePlayer player)
    {
        if (player.TruckObj == null) return;
        var slots = player.TruckObj.GetComponentsInChildren<AIVehicleContainerSlot>(true);
        if (slots.Length == 0) return;

        var catalogue = CargoMetadataProvider.instance?.cargoCatalogue;
        if (catalogue == null)
        {
            App.Log.LogError($"({player.NetId}) Cargo catalogue not available, cannot spawn containers");
            return;
        }

        for (var i = 0; i < slots.Length; i++)
        {
            // Older data only described the first trailer; use it for every slot.
            var data = i < player.Containers.Length
                ? player.Containers[i]
                : new ContainerDto { CargoTypeId = player.TrailerCargoTypeId ?? "", LiveryId = player.TrailerLivery ?? "" };

            CargoType cargoType = null;
            if (!string.IsNullOrEmpty(data.CargoTypeId) && !catalogue.lookUp.TryGetValue(data.CargoTypeId, out cargoType))
                App.Log.LogWarning($"({player.NetId}) Unknown cargo type '{data.CargoTypeId}', using the first one");
            cargoType ??= catalogue.GetByIndex(0);
            if (cargoType?.container == null)
            {
                App.Log.LogError($"({player.NetId}) No container prefab for cargo type '{data.CargoTypeId}'");
                continue;
            }

            // Replace what the slot shows (livery or condition changed) instead of stacking a second container.
            ClearSpawnedContainer(slots[i]);
            slots[i].SpawnContainer(new AIVehicleCustomizationData.CargoContainerData
            {
                m_container = cargoType.container,
                m_cargoType = cargoType,
                m_containerLivery = string.IsNullOrEmpty(data.LiveryId)
                    ? null
                    : CustomizationManager.instance?.GetLiveryAssetRefFromId(data.LiveryId),
                m_damagePercent = data.Condition
            });
        }
    }

    #endregion

    #region Network handlers (main thread)

    private void HandlePlayerSectorUpdate(UpdateSectorDto dto)
    {
        if (dto.NetId == Network.NetId) return;
        var player = GetOrAdd(dto.NetId);
        if (player.Sector != dto.Sector)
        {
            // Their old visuals belong to the sector they left.
            if (player.HasVisuals) DestroyVisuals(player);
            player.Sector = dto.Sector ?? "";
            player.HasTruckState = player.HasSuitState = false;
        }
        Refresh(player);
    }

    private void HandlePlayerPositionUpdate(UpdatePositionDto dto)
    {
        if (!_players.TryGetValue(dto.NetId, out var player)) return;

        var pos = Vec(dto.Position);
        var rot = Quat(dto.Rotation);
        var vel = Vec(dto.Velocity);

        if (dto.IsTruck)
        {
            player.HasTruckState = true;
            player.TruckPos = pos; player.TruckRot = rot; player.TruckVel = vel;
            if (dto.InSeat)
            {
                player.HasSuitState = true;
                player.SuitPos = pos; player.SuitRot = rot; player.SuitVel = vel;
            }
        }
        else
        {
            player.HasSuitState = true;
            player.SuitPos = pos; player.SuitRot = rot; player.SuitVel = vel;
        }

        Refresh(player);
        if (!player.HasVisuals) return;

        if (dto.IsTruck && player.TruckMover != null)
            player.TruckMover.PushState(pos, rot, vel, dto.Time);
        if ((!dto.IsTruck || dto.InSeat) && player.SuitMover != null)
            player.SuitMover.PushState(pos, rot, vel, dto.Time);
    }

    private void HandleTruckLiveryUpdate(UpdateLiveryDto dto)
    {
        var player = GetOrAdd(dto.NetId);
        player.Livery = dto.Livery;
        if (dto.Exterior != null && (!string.IsNullOrEmpty(dto.Exterior.LiveryId) || dto.Exterior.Colors is { Length: > 0 }))
            player.Exterior = dto.Exterior;
        ApplyLivery(player);
    }

    private void HandlePlayerInfo(int netId, string name)
    {
        if (netId == Network.NetId) return;
        GetOrAdd(netId).Name = name ?? "";
    }

    private void HandleTrailerUpdate(UpdateTrailerDto dto)
    {
        var player = GetOrAdd(dto.NetId);
        var containers = dto.Containers ?? [];
        var oldVisible = VisibleTrailerCount(player);
        var changed = player.TrailerCount != dto.TrailerCount ||
                      player.TrailerLivery != dto.LiveryId ||
                      player.TrailerCargoTypeId != dto.CargoTypeId ||
                      !SameContainers(player.Containers, containers);
        player.TrailerCount = dto.TrailerCount;
        player.TrailerLivery = dto.LiveryId;
        player.TrailerCargoTypeId = dto.CargoTypeId;
        player.Containers = containers;

        App.Log.LogInfo($"({dto.NetId}) Trailer update: {containers.Length} trailer(s) {string.Join(", ", Array.ConvertAll(containers, c => $"{c.CargoTypeId}/{c.LiveryId}/{c.Condition:P0}"))}");
        if (!changed || player.TruckObj == null) return;

        if (VisibleTrailerCount(player) != oldVisible)
        {
            // The prefab depends on the number of trailers, so the truck is rebuilt at its last known position.
            DestroyTruck(player);
            CreateTruck(player);
            ApplyLivery(player);
        }
        SpawnContainers(player);
    }

    private static bool SameContainers(ContainerDto[] a, ContainerDto[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i].CargoTypeId != b[i].CargoTypeId || a[i].LiveryId != b[i].LiveryId || !Mathf.Approximately(a[i].Condition, b[i].Condition))
                return false;
        return true;
    }

    private void HandlePlayerDisconnected(int netId)
    {
        if (!_players.TryGetValue(netId, out var player)) return;
        DestroyVisuals(player);
        _players.Remove(netId);
        App.Log.LogInfo($"({netId}) Player left");
    }

    private void HandleLocalSectorChanged(string sector)
    {
        _localSector = sector ?? "";
        foreach (var player in _players.Values)
        {
            // Positions from before the warp are meaningless in the new sector.
            if (player.HasVisuals) DestroyVisuals(player);
            Refresh(player);
        }
        if (Network.IsConnected)
            Network.SendServerMessage(new UpdateSectorCmd { Sector = _localSector }, PacketType.UpdateSector);
    }

    private void HandleDisconnected()
    {
        foreach (var player in _players.Values) DestroyVisuals(player);
        _players.Clear();
    }

    private void HandleConnected(int netId)
    {
        _localSector = PlayerState.Sector;
        Network.SendServerMessage(new UpdateSectorCmd { Sector = PlayerState.Sector }, PacketType.UpdateSector);

        // The truck exterior is sent by GameEventsComponent as soon as the connection is up.
    }

    #endregion

    private static Vector3 Vec(Shared.Vector3 v) => new(v.X, v.Y, v.Z);
    private static Quaternion Quat(Shared.Quaternion q) => new(q.X, q.Y, q.Z, q.W);
}
