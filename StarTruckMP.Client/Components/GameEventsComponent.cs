using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using StarTruckMP.Client.Interaction;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Client.UI;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using StarTruckMP.Shared.Dto;
using UnityEngine;
using Quaternion = UnityEngine.Quaternion;
using Vector3 = UnityEngine.Vector3;

namespace StarTruckMP.Client.Components;

public class GameEventsComponent : MonoBehaviour
{
    public static event Action<string> ArrivedAtSector;

    /// <summary>
    /// True while a save is loaded (the player's truck exists). Read by the network thread: the
    /// connection is only kept up while in the world. Stays true for a few seconds after the truck
    /// disappears so a sector load doesn't drop the connection.
    /// </summary>
    public static bool InWorld => _inWorld;
    private static volatile bool _inWorld;
    private double _truckLostAt = -1;
    
    private void Awake()
    {
        App.Log.LogInfo("GameEventsComponent Awake");
        DontDestroyOnLoad(gameObject);
        OverlayManager.MessageReceived += (type, data) =>
        {
            switch (type)
            {
                case "inspectObjectExtra":
                    App.Log.LogInfo($"[Object Inspector] request extra data for object {data}");
                    GetMoreData(data);
                    break;
            }
        };

        // Network events arrive on the network thread; game objects may only be touched on the main thread.
        Network.OnConnected += netId => _connectedPending = true;
    }

    private bool _loaded;
    
    private GameObject _player;
    private GameObject _playerCam;
    private Rigidbody _playerRigid;
    private PlayerLocation _playerLocation;

    private GameObject _truck;
    private Rigidbody _truckRigid;
    private StarTruck _starTruck;
    
    private void OnArrivedAtSector(Il2CppSystem.Object sender, Il2CppSystem.EventArgs args)
    {
        var sectorRoot = GameObject.Find("[Sector]");
        if (sectorRoot == null)
        {
            App.Log.LogWarning("Arrived at a sector but no [Sector] root object was found.");
            return;
        }
        PlayerState.Sector = sectorRoot.scene.name;
        ArrivedAtSector?.Invoke(PlayerState.Sector);
        
        // This event also fires on every warp. Only (re)initialise when the truck is new,
        // e.g. on the first load or after going back to the main menu and loading again.
        if (_loaded && _truck != null) return;
        _loaded = true;
        _lastTruck = default;
        _lastPlayer = default;
        
        _player = GameObject.FindGameObjectWithTag("Player");
        PlayerState.Player = _player;
        _playerCam = GameObject.FindGameObjectWithTag("MainCamera");
        _playerRigid = _player?.GetComponent<Rigidbody>();
        _playerLocation = _player?.GetComponent<PlayerLocation>();
        
        _truck = GameObject.Find("StarTruck(Clone)");
        if (_truck == null)
        {
            App.Log.LogError("Could not find the player's truck (StarTruck(Clone)), position sync disabled until the next sector load.");
            _loaded = false;
            return;
        }
        PlayerState.Truck = _truck;
        _truckRigid = _truck?.GetComponent<Rigidbody>();
        var truckInterior = _truck?.transform.Find("Interior");
        var root = truckInterior?.Find("SpaceSuit_Root");
        var suit = root?.Find("SpaceSuit");
        if (suit && suit.childCount > 0) 
            PlayerState.SpaceSuit = suit.GetChild(0).gameObject;

        if (_truck != null)
        {
            _starTruck = _truck.GetComponentInChildren<StarTruck>();
            _customization = _truck.GetComponentInChildren<CustomizationState>(true);
            _lastCargoSignature = null;
            _lastExteriorSignature = null;
        }

    }

    private void Connected()
    {
        // Force a full position and cargo update for the new session.
        _lastTruck = default;
        _lastPlayer = default;
        _lastCargoSignature = null;
        _lastExteriorSignature = null;
    }

    #region Exterior

    private const float ExteriorCheckInterval = 1f;
    private double _nextExteriorCheck;
    private string _lastExteriorSignature;
    private CustomizationState _customization;

    /// <summary>
    /// Polls what the garage has fitted to our truck (paint, finish, colours, parts, licence plate)
    /// and sends it when it changed, so other players see our truck as we do.
    /// </summary>
    private void CheckExterior()
    {
        if (_truck == null || !Network.IsConnected) return;
        var now = FrameClock.Now;
        if (now < _nextExteriorCheck) return;
        _nextExteriorCheck = now + ExteriorCheckInterval;

        if (_customization == null) _customization = _truck.GetComponentInChildren<CustomizationState>(true);
        var state = _customization != null ? _customization.CurrentCustomizationState : null;
        if (state == null) return;

        var colors = new List<int>();
        if (state.equippedColors != null)
            foreach (var color in state.equippedColors) colors.Add(color);

        var exterior = new ExteriorDto
        {
            LiveryId = state.equippedLivery ?? "",
            Material = state.equippedMaterial ?? "",
            Colors = colors.ToArray(),
            HoodOrnament = state.equippedOrnament ?? "",
            HoodGrill = state.equippedGrill ?? "",
            HoodSensors = state.equippedSensors ?? "",
            Exhausts = state.equippedExhaust ?? "",
            LicensePlate = state.equippedLicensePlate ?? "",
            LicensePlateLabel = state.licensePlateLabel ?? "",
            WindscreenDecal = state.equippedWindowDecal ?? "",
            SpaceSuit = state.equippedSpaceSuit ?? ""
        };

        var signature = string.Join("|", exterior.LiveryId, exterior.Material, string.Join(",", exterior.Colors),
            exterior.HoodOrnament, exterior.HoodGrill, exterior.HoodSensors, exterior.Exhausts,
            exterior.LicensePlate, exterior.LicensePlateLabel, exterior.WindscreenDecal, exterior.SpaceSuit);
        if (signature == _lastExteriorSignature) return;
        _lastExteriorSignature = signature;

        App.Log.LogInfo($"Exterior: {signature}");
        Network.SendServerMessage(new UpdateLiveryCmd { Livery = exterior.LiveryId, Exterior = exterior }, PacketType.UpdateLivery);
    }

    #endregion

    #region Cargo

    private const float CargoCheckInterval = 0.5f;
    private double _nextCargoCheck;
    private string _lastCargoSignature;
    private readonly Dictionary<IntPtr, string> _cargoIdCache = new();

    /// <summary>
    /// Polls the hitched trailers and sends them when anything changed: hitching, unhitching,
    /// delivering, adding a trailer to a multi-trailer, a new livery, or the trailer's condition (in 5% steps).
    /// Polling also catches changes the hitch button event doesn't report.
    /// </summary>
    private void CheckCargo()
    {
        if (_starTruck == null || !Network.IsConnected) return;
        var now = FrameClock.Now;
        if (now < _nextCargoCheck) return;
        _nextCargoCheck = now + CargoCheckInterval;

        var containers = new List<ContainerDto>();
        var count = _starTruck.HitchedTrailersCount;
        for (var i = 0; i < count; i++)
        {
            var cargo = _starTruck.GetHitchedContainer(i);
            if (cargo == null) continue;
            containers.Add(new ContainerDto
            {
                CargoTypeId = GetCargoTypeId(cargo.cargoRecord?.cargoType) ?? string.Empty,
                LiveryId = (cargo.damageApplier?.CurrentLiveryId ?? cargo.damageApplier?.AppliedLiveryId) ?? string.Empty,
                Condition = Mathf.Round(Mathf.Clamp01(cargo.DamagePercent) * 20f) / 20f
            });
        }

        var signature = string.Join("|", containers.Select(c => $"{c.CargoTypeId};{c.LiveryId};{c.Condition:0.00}"));
        if (signature == _lastCargoSignature) return;
        _lastCargoSignature = signature;

        var first = containers.FirstOrDefault();
        App.Log.LogInfo(containers.Count == 0
            ? "Cargo: nothing hitched"
            : $"Cargo: {containers.Count} trailer(s): {string.Join(", ", containers.Select(c => $"{c.CargoTypeId} ({c.Condition:P0} condition)"))}");

        Network.SendServerMessage(new UpdateTrailerCmd
        {
            TrailerCount = containers.Count,
            LiveryId = first?.LiveryId,
            CargoTypeId = first?.CargoTypeId,
            Containers = containers.ToArray()
        }, PacketType.UpdateTrailer);
    }

    private string GetCargoTypeId(CargoType cargoType)
    {
        if (cargoType == null) return null;
        if (_cargoIdCache.TryGetValue(cargoType.Pointer, out var cached)) return cached;

        var catalogue = CargoMetadataProvider.instance?.cargoCatalogue;
        if (catalogue == null) return null;

        string id = null;
        // Match the exact catalogue entry first; several cargo types share a display name.
        foreach (var kvp in catalogue.lookUp)
        {
            if (kvp.value != null && kvp.value.Pointer == cargoType.Pointer)
            {
                id = kvp.key;
                break;
            }
        }
        if (id == null)
        {
            foreach (var kvp in catalogue.lookUp)
            {
                if (kvp.value != null && kvp.value._displayNameId == cargoType._displayNameId)
                {
                    id = kvp.key;
                    break;
                }
            }
        }
        if (id == null) App.Log.LogWarning($"Cargo type {cargoType.name} is not in the cargo catalogue.");
        _cargoIdCache[cargoType.Pointer] = id;
        return id;
    }

    #endregion

    private bool _subscribedToSectorArrival = false;
    
    private volatile bool _connectedPending;
    private readonly TutorialDeath _tutorialDeath = new();

    private void Update()
    {
        if (_connectedPending && _loaded)
        {
            _connectedPending = false;
            Connected();
        }

        UpdateInWorld();
        _tutorialDeath.Tick();
        SendPositions();
        CheckCargo();
        CheckExterior();

        if (SectorPersistence.instance && !_subscribedToSectorArrival)
        {
            SectorPersistence.instance.onArrivedAtSector.onTriggered +=
                new System.Action<Il2CppSystem.Object, Il2CppSystem.EventArgs>(OnArrivedAtSector);
            _subscribedToSectorArrival = true;
        }
        
        // TODO: maybe this component not exists?
        if (PlayerState.SpaceSuitMats == null &&  PlayerState.SpaceSuit != null)
            PlayerState.SpaceSuitMats = PlayerState.SpaceSuit.GetComponent<MeshRenderer>()?.materials.ToArray();
        
        // Real overlay hotkeys: F2 toggles UI mode and Esc closes it.
        if (Input.GetKeyDown(KeyCode.F2))
        {
            OverlayManager.ToggleInteractiveMode();
            App.Log.LogInfo($"[Overlay] F2 => toggle interactive mode => {(OverlayManager.IsInteractiveMode ? "ON" : "OFF")}");
        }

        if (OverlayManager.IsInteractiveMode && Input.GetKeyDown(KeyCode.Escape))
        {
            App.Log.LogInfo("[Overlay] Esc => interactive mode OFF (click-through ON)");
            OverlayManager.SetInteractiveMode(false);
        }

        if (Input.GetKeyDown(KeyCode.F3))
        {
            // Raycast
            if (Camera.main)
            {
                var ray = Camera.main.ScreenPointToRay(Input.mousePosition);
                if (Physics.Raycast(ray, out var hit))
                {
                    App.Log.LogInfo("[Object Inspector] object hit!");
                    // we hit something
                    var objectData = new ObjectData();
                    
                    var go = hit.transform.gameObject;
                    objectData.Name = go.name;
                    objectData.Type = $"{go.GetType().FullName}";
                    objectData.Go = go;
                    AddChildComponents(objectData, go);
                    
                    OverlayManager.PostMessage("inspectObject", objectData);

                    _inspectedObject = objectData;

                    void AddChildComponents(ObjectData data, GameObject obj, int depth = 0)
                    {
                        if (depth > 3) return;

                        // components of this obj
                        foreach (var component in obj.GetComponents<Component>())
                        {
                            var compData = new ObjectData()
                            {
                                Name = component.name,
                                Type = component.GetIl2CppType().FullName,
                                Go = component.gameObject
                            };
                            data.Children.Add(compData);
                        }

                        // childs of this obj
                        for (int i = 0; i < obj.transform.childCount; i++)
                        {
                            var child = obj.transform.GetChild(i).gameObject;
                            var childData = new ObjectData()
                            {
                                Name = child.name,
                                Type = child.GetIl2CppType().FullName,
                                Go = child
                            };
                            AddChildComponents(childData, child, depth + 1);
                            data.Children.Add(childData);
                        }
                    }
                }
            }
        }

        if (Input.GetKeyDown(KeyCode.F8))
        {
            App.Log.LogInfo("[Overlay] running diagnostics page");
            OverlayManager.RunDiagnostics();
        }
    }

    private void UpdateInWorld()
    {
        if (_loaded && _truck != null)
        {
            _truckLostAt = -1;
            _inWorld = true;
            return;
        }
        if (!_inWorld) return;
        if (_truckLostAt < 0) _truckLostAt = FrameClock.Now;
        else if (FrameClock.Now - _truckLostAt > 10) _inWorld = false;
    }

    private class ObjectData
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = "n/a";
        public string Type { get; set; } = "unk";
        public List<ObjectData> Children { get; set; } = [];
        
        [NotMapped]
        [JsonIgnore]
        internal GameObject Go { get; set; } 
    }

    private class ObjectExtraData
    {
        public string K { get; set; }
        public string V { get; set; }
    }

    private ObjectData _inspectedObject;

    private void GetMoreData(string id)
    {
        App.Log.LogInfo($"[Object Inspector] GetMoreData for object with id {id}");
        if (_inspectedObject == null) return;

        // search in all tree an object with that id
        var selected = FindInside(_inspectedObject, id);
        if (selected == null)
        {
            App.Log.LogInfo($"[Object Inspector] object with id {id} not found in the inspected tree");
            return;
        }
        if (selected.Go == null)
        {
            App.Log.LogInfo($"[Object Inspector] object with id {id} has no GameObject reference");
            return;
        }

        var data = new List<ObjectExtraData>();
        
        switch (selected.Type)
        {
            case "Transform":
            {
                data.Add(new ObjectExtraData { K = "position", V = selected.Go.transform.localPosition.ToString() });
                data.Add(new ObjectExtraData { K = "rotation", V = selected.Go.transform.localEulerAngles.ToString() });
                data.Add(new ObjectExtraData { K = "scale", V = selected.Go.transform.localScale.ToString() });
                break;
            }
            case "Rigidbody":
            {
                var rigidbody = selected.Go.GetComponent<Rigidbody>();
                if (rigidbody == null) break;
                data.Add(new ObjectExtraData { K = "mass", V = rigidbody.mass.ToString(CultureInfo.InvariantCulture) });
                data.Add(new ObjectExtraData { K = "drag", V = rigidbody.drag.ToString(CultureInfo.InvariantCulture) });
                data.Add(new ObjectExtraData { K = "angularDrag", V = rigidbody.angularDrag.ToString(CultureInfo.InvariantCulture) });
                data.Add(new ObjectExtraData { K = "useGravity", V = rigidbody.useGravity.ToString() });
                data.Add(new ObjectExtraData { K = "isKinematic", V = rigidbody.isKinematic.ToString() });
                break;
            }
            case "Collider":
            {
                var collider = selected.Go.GetComponent<Collider>();
                if (collider == null) break;
                data.Add(new ObjectExtraData { K = "enabled", V = collider.enabled.ToString() });
                data.Add(new ObjectExtraData { K = "isTrigger", V = collider.isTrigger.ToString() });
                data.Add(new ObjectExtraData { K = "material", V = collider.material?.name ?? "null" });
                break;
            }
            case "MeshRenderer":
            {
                var mr = selected.Go.GetComponent<MeshRenderer>();
                if (mr == null) break;
                data.Add(new ObjectExtraData { K = "enabled", V = mr.enabled.ToString() });
                data.Add(new ObjectExtraData { K = "castShadows", V = mr.shadowCastingMode.ToString()});
                data.Add(new ObjectExtraData { K = "material", V = mr.material?.name ?? "null"});
                break;
            }
        }
        
        OverlayManager.PostMessage("inspectObjectExtra", data);
        App.Log.LogInfo($"[Object Inspector] sent extra data for object with id {id}");
        App.Log.LogInfo(data);
        
        return;

        ObjectData FindInside(ObjectData oData, string innerId)
        {
            if (oData.Id == innerId) return oData;
            
            foreach (var objectData in oData.Children)
            {
                if (objectData.Id == innerId)
                    return objectData;
                if (FindInside(objectData, innerId) is {} found)
                    return found;
            }

            return null;
        }
    }
    
    #region Position updates

    private const float SendInterval = 1f / 20f;     // 20 Hz
    private const float HeartbeatInterval = 1f;      // resend even when idle, unreliable packets can be lost
    private const float MinMove = 0.02f;             // metres
    private const float MinTurn = 0.5f;              // degrees

    private struct SentState
    {
        public bool Valid;
        public Vector3 WorldPos;
        public Quaternion Rot;
        public double Time;
    }

    private SentState _lastTruck, _lastPlayer;
    private double _nextSend;

    /// <summary>
    /// Samples the local truck and player on the main thread (Unity objects are not thread-safe)
    /// and sends them in floating-origin world space when they changed.
    /// </summary>
    private void SendPositions()
    {
        if (!_loaded || !Network.IsConnected) return;
        var now = FrameClock.Now;
        if (now < _nextSend) return;
        _nextSend = now + SendInterval;

        if (_truck != null) SendTransform(_truck.transform, _truckRigid, ref _lastTruck, true, now);
        // Newer versions get the whole character instead (PoseSender).
        if (_player != null && NetworkEventsComponent.Instance is { HasOldPlayers: true }) SendTransform(_player.transform, _playerRigid, ref _lastPlayer, false, now);
    }

    private static void SendTransform(Transform t, Rigidbody rb, ref SentState last, bool isTruck, double now)
    {
        t.GetPositionAndRotation(out var scenePos, out var rotation);
        var worldPos = NetCoords.ToWorld(scenePos);

        if (last.Valid &&
            (worldPos - last.WorldPos).sqrMagnitude < MinMove * MinMove &&
            Quaternion.Angle(rotation, last.Rot) < MinTurn &&
            now - last.Time < HeartbeatInterval)
            return;

        // Velocity is measured in real time between sends rather than read from the rigidbody:
        // rb.velocity is in game time, so it stays non-zero while the game is paused and is too high
        // when the game runs slow, which would make other players overshoot and snap back.
        Vector3 velocity;
        var dt = (float)(now - last.Time);
        if (last.Valid && dt > 0.001f && dt < 0.5f)
            velocity = (worldPos - last.WorldPos) / dt;
        else
            velocity = rb != null && !rb.isKinematic && Time.timeScale > 0f ? rb.velocity : Vector3.zero;
        var angVel = rb != null && Time.timeScale > 0f ? rb.angularVelocity : Vector3.zero;

        Network.SendServerMessage(new UpdatePositionCmd
        {
            Position = ToShared(worldPos),
            Rotation = ToShared(rotation),
            Velocity = ToShared(velocity),
            AngVel = ToShared(angVel),
            IsTruck = isTruck,
            InSeat = false,
            Time = now
        }, PacketType.UpdatePosition);

        last = new SentState { Valid = true, WorldPos = worldPos, Rot = rotation, Time = now };
    }

    #endregion

    private static StarTruckMP.Shared.Vector3 ToShared(Vector3 unityVector)
    {
        return new StarTruckMP.Shared.Vector3
        {
            X = unityVector.x,
            Y = unityVector.y,
            Z = unityVector.z
        };
    }

    private static StarTruckMP.Shared.Quaternion ToShared(Quaternion unityQuaternion)
    {
        return new Shared.Quaternion()
        {
            X = unityQuaternion.x,
            Y = unityQuaternion.y,
            Z = unityQuaternion.z,
            W = unityQuaternion.w
        };
    }

}