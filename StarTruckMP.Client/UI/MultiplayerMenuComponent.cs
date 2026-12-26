using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Http;
using StarTruckMP.Client.Interaction;
using Il2CppInterop.Runtime.Attributes;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Client.Voice;
using StarTruckMP.Shared.Dto;
using UnityEngine;
using UnityEngine.InputSystem;

namespace StarTruckMP.Client.UI;

/// <summary>
/// The in-game multiplayer UI, drawn with Unity's immediate-mode GUI so it works on the title
/// screen and before any server is joined:
/// - the menu (default F1): join or host a server, see who is online and what they haul;
/// - name tags above other players and their trucks;
/// - a small status line in the corner;
/// - the text chat (MultiplayerMenuComponent.Chat.cs);
/// - the voice settings and who is talking (MultiplayerMenuComponent.Voice.cs).
/// </summary>
public partial class MultiplayerMenuComponent : MonoBehaviour
{
    private const float BaseHeight = 1080f;
    private const float WindowWidth = 620f;

    private bool _open;
    private int _tab; // 0 = server, 1 = players, 2 = voice
    private Vector2 _playersScroll;

    // Text fields keep their own copy so typing doesn't write the config on every key.
    private string _joinAddress, _joinPort, _hostPort, _hostMaxPlayers, _name;

    private CursorLockMode _prevLockMode;
    private bool _prevCursorVisible;
    private const float InputReturnsWithin = 0.4f;

    private readonly List<InputDevice> _blockedDevices = new();
    private bool _inputBlockFailed;
    private float _inputReturnsAt = -1f;
    private double _worldEnteredAt = -1;

    private readonly Dictionary<string, string> _cargoNames = new();

    private bool _stylesReady;
    private GUIStyle _window, _title, _label, _small, _muted, _error, _good, _header, _tag, _tagShadow, _hint, _hintKeys, _tabOn, _tabOff, _field, _button, _hud, _toggle, _deviceName;
    private Texture2D _windowTex, _tabOnTex, _tabOffTex, _fieldTex, _buttonTex, _buttonHoverTex;

    internal static MultiplayerMenuComponent Instance { get; private set; }
    internal bool IsOpen => _open;
    internal bool IsUsingKeyboard => _open || _chatOpen;

    private void Awake()
    {
        DontDestroyOnLoad(gameObject);
        Instance = this;
        LoadFields();
        Network.OnChat += dto => _chatIncoming.Enqueue(dto);
    }

    private void LoadFields()
    {
        _joinAddress = App.ServerAddress.Value;
        _joinPort = App.ServerPort.Value;
        _hostPort = App.HostPort.Value;
        _hostMaxPlayers = App.HostMaxPlayers.Value.ToString();
        _name = App.PlayerName.Value;
    }

    private void Update()
    {
        if (Input.GetKeyDown(App.MenuKey.Value))
        {
            SetChatOpen(false);
            SetOpen(!_open);
        }
        UpdateChat();
        UpdateInputBlock();

        if (GameEventsComponent.InWorld)
        {
            if (_worldEnteredAt < 0) _worldEnteredAt = FrameClock.Now;
        }
        else _worldEnteredAt = -1;
    }

    private void LateUpdate()
    {
        if (!_open) return;
        // The game re-locks the cursor every frame while driving.
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
    }

    internal void SetOpen(bool open)
    {
        if (open == _open) return;
        _open = open;
        if (open)
        {
            LoadFields();
            _prevLockMode = Cursor.lockState;
            _prevCursorVisible = Cursor.visible;
        }
        else
        {
            SaveName();
            if (_unsaved) App.Config.Save();
            _unsaved = false;
            if (VoiceChatComponent.Instance != null) VoiceChatComponent.Instance.IsTesting = false;
            Cursor.lockState = _prevLockMode;
            Cursor.visible = _prevCursorVisible;
            GUIUtility.keyboardControl = 0;
        }
        BlockGameInput(_open || _chatOpen);
    }

    /// <summary>
    /// While the menu is open the game must not see the keyboard and mouse, or typing a server
    /// address would drive the truck. The game reads them through the Input System; the menu reads
    /// them through IMGUI, which keeps working when the Input System devices are disabled.
    /// </summary>
    private void BlockGameInput(bool block)
    {
        if (!block)
        {
            if (_blockedDevices.Count > 0 && _inputReturnsAt < 0f) _inputReturnsAt = Time.unscaledTime + InputReturnsWithin;
            return;
        }
        _inputReturnsAt = -1f;
        if (_blockedDevices.Count > 0) return;
        try
        {
            foreach (var device in new InputDevice[] { Keyboard.current, Mouse.current })
            {
                if (device == null || !device.enabled) continue;
                InputSystem.DisableDevice(device);
                _blockedDevices.Add(device);
            }
        }
        catch (Exception ex)
        {
            if (!_inputBlockFailed) App.Log.LogWarning("[Menu] Could not block game input: " + ex.Message);
            _inputBlockFailed = true;
            ReturnGameInput();
        }
    }

    /// <summary>
    /// The game gets the keyboard and mouse back once the key or button that closed the menu is up. Otherwise the
    /// Enter that sent a chat message, or the click on "Close", would also press something in the game.
    /// </summary>
    private void UpdateInputBlock()
    {
        if (_inputReturnsAt < 0f) return;
        if (Input.anyKey && Time.unscaledTime < _inputReturnsAt) return;
        ReturnGameInput();
    }

    /// <summary>Exactly the devices that were switched off come back, also when another one is the current one by now.</summary>
    private void ReturnGameInput()
    {
        _inputReturnsAt = -1f;
        foreach (var device in _blockedDevices)
        {
            try
            {
                if (device.added) InputSystem.EnableDevice(device);
            }
            catch (Exception ex)
            {
                App.Log.LogWarning("[Menu] Could not give an input device back to the game: " + ex.Message);
            }
        }
        _blockedDevices.Clear();
    }
    private void OnDisable() => ReturnGameInput();

    private void SaveName()
    {
        var trimmed = (_name ?? "").Trim();
        if (trimmed.Length > 32) trimmed = trimmed[..32];
        if (App.PlayerName.Value == trimmed) return;
        App.PlayerName.Value = trimmed;
        App.Config.Save();
    }

    #region Drawing

    private float Scale => Mathf.Max(0.5f, Screen.height / BaseHeight * Mathf.Clamp(App.UiScale.Value, 0.5f, 3f));

    private void OnGUI()
    {
        if (Event.current.type == EventType.Repaint && VoiceChatComponent.Instance != null) VoiceChatComponent.Instance.Place();
        EnsureStyles();
        var scale = Scale;
        GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
        var virtualWidth = Screen.width / scale;
        var virtualHeight = Screen.height / scale;

        if (App.ShowNameTags.Value && GameEventsComponent.InWorld)
            DrawNameTags(scale);

        if (App.ShowStatusHud.Value)
            DrawHud(virtualWidth);

        DrawChat(virtualWidth, virtualHeight);
        DrawVoiceHud(virtualWidth, virtualHeight);

        if (GameEventsComponent.InWorld)
            DrawInteractions(virtualWidth, virtualHeight);

        if (_open)
            DrawMenu(virtualWidth, virtualHeight);
    }

    /// <summary>Bottom centre: a question from another player, and what the action key does here.</summary>
    private void DrawInteractions(float virtualWidth, float virtualHeight)
    {
        var interactions = NetworkEventsComponent.Instance?.Interactions;
        if (interactions == null || !Network.IsConnected) return;
        var y = virtualHeight - 150f;

        if (interactions.Hint is { } hint)
        {
            var size = _hint.CalcSize(new GUIContent(hint));
            var rect = new Rect((virtualWidth - size.x) / 2f - 14f, y, size.x + 28f, 34f);
            GUI.Box(rect, GUIContent.none, _chatBox);
            GUI.Label(rect, hint, _hint);
            y -= 88f;
        }
        if (interactions.Prompt is { } prompt)
        {
            var answers = $"[{App.AcceptKey.Value}]  yes        [{App.DeclineKey.Value}]  no";
            var width = Mathf.Max(_hint.CalcSize(new GUIContent(prompt)).x, 260f) + 56f;
            var rect = new Rect((virtualWidth - width) / 2f, y, width, 76f);
            GUI.Box(rect, GUIContent.none, _window);
            GUI.Label(new Rect(rect.x, rect.y + 6f, rect.width, 32f), prompt, _hint);
            GUI.Label(new Rect(rect.x, rect.y + 38f, rect.width, 32f), answers, _hintKeys);
        }
    }

    private void DrawHud(float virtualWidth)
    {
        string text;
        var state = MultiplayerSession.State;
        if (state == SessionState.Connected)
        {
            var others = NetworkEventsComponent.Instance?.Players.Count() ?? 0;
            text = $"Multiplayer: {others + 1} online  ·  {Network.Ping} ms  ·  {App.MenuKey.Value} menu  ·  {App.ChatKey.Value} chat";
            if (App.VoiceEnabled.Value && ServerRules.VoiceChat) text += $"  ·  {App.NearbyKey.Value} talk  ·  {App.RadioKey.Value} radio";
        }
        else if (state is SessionState.Offline)
        {
            // A reminder for a few seconds after loading a save, then nothing.
            if (_worldEnteredAt < 0 || FrameClock.Now - _worldEnteredAt > 20) return;
            text = $"Multiplayer: press {App.MenuKey.Value} to join or host";
        }
        else if (state == SessionState.Failed)
        {
            text = $"Multiplayer: not connected ({App.MenuKey.Value} for details)";
        }
        else
        {
            text = "Multiplayer: " + MultiplayerSession.Status;
        }

        var size = _hud.CalcSize(new GUIContent(text));
        var rect = new Rect(virtualWidth - size.x - 16f, 10f, size.x, size.y);
        GUI.Label(new Rect(rect.x + 1f, rect.y + 1f, rect.width, rect.height), text, _tagShadow);
        GUI.Label(rect, text, _hud);
    }

    private void DrawMenu(float virtualWidth, float virtualHeight)
    {
        var height = Mathf.Min(720f, virtualHeight - 80f);
        var area = new Rect(40f, Mathf.Max(40f, (virtualHeight - height) / 2f), WindowWidth, height);
        GUI.Box(area, GUIContent.none, _window);

        GUILayout.BeginArea(new Rect(area.x + 20f, area.y + 16f, area.width - 40f, area.height - 32f));

        GUILayout.BeginHorizontal();
        GUILayout.Label("StarTruckMP", _title);
        GUILayout.FlexibleSpace();
        if (GUILayout.Button("Close", _button, W(80f))) SetOpen(false);
        GUILayout.EndHorizontal();

        var state = MultiplayerSession.State;
        GUILayout.Label(MultiplayerSession.Status, state switch
        {
            SessionState.Connected => _good,
            SessionState.Failed => _error,
            _ => _muted
        });
        GUILayout.Space(8f);

        var playerCount = (NetworkEventsComponent.Instance?.Players.Count() ?? 0) + (Network.IsConnected ? 1 : 0);
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Server", _tab == 0 ? _tabOn : _tabOff, W(140f))) _tab = 0;
        if (GUILayout.Button($"Players ({playerCount})", _tab == 1 ? _tabOn : _tabOff, W(140f))) _tab = 1;
        if (GUILayout.Button("Voice", _tab == 2 ? _tabOn : _tabOff, W(140f))) _tab = 2;
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUILayout.Space(12f);

        if (_tab != 2 && VoiceChatComponent.Instance != null) VoiceChatComponent.Instance.IsTesting = false;
        if (_tab == 0) DrawServerTab(state);
        else if (_tab == 1) DrawPlayersTab();
        else DrawVoiceTab();

        GUILayout.FlexibleSpace();
        GUILayout.Label($"{App.MenuKey.Value} opens and closes this menu. The game doesn't see your keyboard and mouse while it is open.", _small);
        GUILayout.EndArea();
    }

    [HideFromIl2Cpp]
    private void DrawServerTab(SessionState state)
    {
        var busy = state is not (SessionState.Offline or SessionState.Failed);

        if (!busy)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Your name", _label, W(120f));
            _name = GUILayout.TextField(_name ?? "", 32, _field, W(260f));
            GUILayout.EndHorizontal();
            if (string.IsNullOrWhiteSpace(_name))
                GUILayout.Label(string.IsNullOrWhiteSpace(MultiplayerSession.PlatformName)
                    ? "Empty: your Steam name is used."
                    : $"Empty: your Steam name ({MultiplayerSession.PlatformName}) is used.", _small);
            GUILayout.Space(14f);

            GUILayout.Label("Join a server", _header);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Address", _label, W(120f));
            _joinAddress = GUILayout.TextField(_joinAddress ?? "", 128, _field, W(260f));
            GUILayout.Label("Port", _label, W(50f));
            _joinPort = GUILayout.TextField(_joinPort ?? "", 5, _field, W(80f));
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            GUILayout.Space(124f);
            if (GUILayout.Button("Join", _button, W(120f)))
            {
                SaveName();
                MultiplayerSession.Join(_joinAddress ?? "", _joinPort ?? "");
            }
            if (HttpFactory.LastCertificateError != null && GUILayout.Button("Forget certificate", _button, W(180f)))
            {
                HttpFactory.ForgetServer(_joinAddress?.Trim() ?? "", _joinPort?.Trim() ?? "");
                MultiplayerSession.Join(_joinAddress ?? "", _joinPort ?? "");
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Space(18f);

            GUILayout.Label("Host a server", _header);
            if (!HostedServer.IsInstalled)
            {
                GUILayout.Label("The server files are missing from plugins/StarTruckMP/server, so hosting is unavailable. Reinstall the mod.", _error);
                return;
            }
            GUILayout.BeginHorizontal();
            GUILayout.Label("Port", _label, W(120f));
            _hostPort = GUILayout.TextField(_hostPort ?? "", 5, _field, W(80f));
            GUILayout.Space(20f);
            GUILayout.Label("Max players", _label, W(110f));
            _hostMaxPlayers = GUILayout.TextField(_hostMaxPlayers ?? "", 2, _field, W(50f));
            GUILayout.EndHorizontal();
            GUILayout.Space(6f);
            DrawRuleToggles();
            GUILayout.Space(8f);
            GUILayout.BeginHorizontal();
            GUILayout.Space(124f);
            if (GUILayout.Button("Host", _button, W(120f)))
            {
                SaveName();
                MultiplayerSession.Host(_hostPort ?? "", int.TryParse(_hostMaxPlayers, out var max) ? max : 8);
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            GUILayout.Label("Runs a server on this PC and joins it. Windows may ask to allow it through the firewall.", _small);
            return;
        }

        GUILayout.BeginHorizontal();
        GUILayout.Label("Server", _label, W(120f));
        GUILayout.Label(MultiplayerSession.ServerLabel, _label);
        GUILayout.EndHorizontal();
        if (Network.IsConnected)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Ping", _label, W(120f));
            GUILayout.Label($"{Network.Ping} ms", _label);
            GUILayout.EndHorizontal();
        }
        GUILayout.BeginHorizontal();
        GUILayout.Label("Playing as", _label, W(120f));
        GUILayout.Label(MultiplayerSession.LocalName, _label);
        GUILayout.EndHorizontal();
        if (Network.IsConnected && !HostedServer.IsRunning)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Rules", _label, W(120f));
            GUILayout.Label($"Truck collisions {OnOff(ServerRules.Collisions)}, ghost mode {OnOff(ServerRules.GhostMode)}, " +
                            (ServerRules.VoiceChat ? ServerRules.RadioAcrossSectors ? "CB radio reaches every sector" : "CB radio reaches your sector" : "voice chat off"), _label);
            GUILayout.EndHorizontal();
        }
        GUILayout.Space(12f);

        if (HostedServer.IsRunning)
        {
            GUILayout.Label("You are hosting", _header);
            var lan = HostedServer.GetLanAddresses();
            GUILayout.Label(lan.Count > 0
                ? $"Players on your network join {string.Join(" or ", lan)}, port {HostedServer.Port}."
                : $"Players on your network join this PC's address, port {HostedServer.Port}.", _label);
            GUILayout.Label($"Players over the internet join your public IP address, port {HostedServer.Port}. " +
                            $"Forward TCP and UDP port {HostedServer.Port} to this PC on your router first.", _small);
            GUILayout.Space(10f);
            if (DrawRuleToggles()) HostedServer.UpdateRules();
            GUILayout.Label("Changes apply to everyone right away.", _small);
            GUILayout.Space(10f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Stop hosting", _button, W(160f))) MultiplayerSession.StopHosting();
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }
        else
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(state == SessionState.Connected ? "Leave server" : "Cancel", _button, W(160f)))
                MultiplayerSession.Leave();
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }
    }

    /// <summary>The rules of the server we host. Returns true when one was changed.</summary>
    private bool DrawRuleToggles()
    {
        var collisions = GUILayout.Toggle(App.HostCollisions.Value, $"  Truck collisions: {OnOff(App.HostCollisions.Value)} (players can hit each other)", _toggle);
        var ghosts = GUILayout.Toggle(App.HostGhostMode.Value, $"  Ghost mode: {OnOff(App.HostGhostMode.Value)} (at cargo zones and docking bays)", _toggle);
        var voice = GUILayout.Toggle(App.HostVoiceChat.Value, $"  Voice chat: {OnOff(App.HostVoiceChat.Value)}", _toggle);
        var radio = GUILayout.Toggle(App.HostRadioAcrossSectors.Value, $"  CB radio reaches every sector: {OnOff(App.HostRadioAcrossSectors.Value)}", _toggle);
        if (collisions == App.HostCollisions.Value && ghosts == App.HostGhostMode.Value &&
            voice == App.HostVoiceChat.Value && radio == App.HostRadioAcrossSectors.Value) return false;
        App.HostCollisions.Value = collisions;
        App.HostGhostMode.Value = ghosts;
        App.HostVoiceChat.Value = voice;
        App.HostRadioAcrossSectors.Value = radio;
        App.Config.Save();
        return true;
    }

    /// <summary>The checkboxes are small, so the switches also say what they are set to.</summary>
    private static string OnOff(bool value) => value ? "on" : "off";

    private void DrawPlayersTab()
    {
        var net = NetworkEventsComponent.Instance;
        if (!Network.IsConnected || net == null)
        {
            GUILayout.Label("Join or host a server to see who is playing.", _muted);
            DrawNameTagToggle();
            return;
        }

        GUILayout.BeginHorizontal();
        GUILayout.Label("Name", _header, W(180f));
        GUILayout.Label("Where", _header, W(150f));
        GUILayout.Label("Hauling", _header);
        GUILayout.EndHorizontal();

        _playersScroll = GUILayout.BeginScrollView(_playersScroll, H(270f));

        GUILayout.BeginHorizontal();
        GUILayout.Label(MultiplayerSession.LocalName + " (you)", _good, W(180f));
        GUILayout.Label(PrettySector(net.LocalSector), _label, W(150f));
        GUILayout.Label($"{Network.Ping} ms ping", _muted);
        GUILayout.EndHorizontal();

        var camera = Camera.main;
        foreach (var player in net.Players.OrderBy(p => p.Name))
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(DisplayName(player), _label, W(180f));
            GUILayout.Label(Where(player, net.LocalSector, camera), _label, W(150f));
            GUILayout.Label(Hauling(player), _label);
            var interactions = net.Interactions;
            if (interactions.IsVisitor(player.NetId) && GUILayout.Button("Send back", _button, W(110f)))
                interactions.SendBack(player.NetId);
            if (interactions.Towing.PartnerId == player.NetId && GUILayout.Button("End tow", _button, W(100f)))
                interactions.EndTow();
            GUILayout.EndHorizontal();
        }
        GUILayout.EndScrollView();
        DrawAnswer("Visitors in your truck", App.Visitors);
        DrawAnswer("Others towing your truck", App.TowRequests);
        DrawNameTagToggle();
    }

    private void DrawAnswer(string what, BepInEx.Configuration.ConfigEntry<Answer> setting)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(what, _label, W(240f));
        foreach (var answer in new[] { Answer.Ask, Answer.Always, Answer.Never })
        {
            var text = answer switch { Answer.Ask => "Ask me", Answer.Always => "Always", _ => "Never" };
            if (!GUILayout.Button(text, setting.Value == answer ? _tabOn : _tabOff, W(95f)) || setting.Value == answer) continue;
            setting.Value = answer;
            App.Config.Save();
        }
        GUILayout.FlexibleSpace();
        GUILayout.EndHorizontal();
        GUILayout.Space(4f);
    }

    private void DrawNameTagToggle()
    {
        GUILayout.Space(8f);
        var show = GUILayout.Toggle(App.ShowNameTags.Value, "  Show name tags above players", _toggle);
        if (show != App.ShowNameTags.Value)
        {
            App.ShowNameTags.Value = show;
            App.Config.Save();
        }
    }

    private void DrawNameTags(float scale)
    {
        var net = NetworkEventsComponent.Instance;
        var camera = Camera.main;
        if (net == null || camera == null) return;
        var camPos = camera.transform.position;
        var maxDistance = App.NameTagDistance.Value;

        foreach (var player in net.Players)
        {
            if (!player.HasVisuals) continue;

            // On foot away from the truck: tag the player. Otherwise tag the truck.
            Vector3 anchor;
            var character = player.Character;
            var aboard = net.Interactions.Boarding.HostId;
            var characterVisible = character is { IsShown: true } && (character.Vehicle != player.NetId || aboard == player.NetId);
            var suit = player.PlayerObj;
            var truck = player.TruckObj;
            var truckVisible = truck != null && player.HasTruckState;
            var suitVisible = !player.CanInteract && suit != null && suit.activeSelf && player.HasSuitState;
            if (characterVisible)
                anchor = character.Eyes + Vector3.up * 0.35f;
            else if (suitVisible && (!truckVisible || (suit.transform.position - truck.transform.position).sqrMagnitude > 12f * 12f))
                anchor = suit.transform.position + Vector3.up * 2.1f;
            else if (truckVisible)
                anchor = truck.transform.position + truck.transform.up * 7f;
            else continue;

            var distance = Vector3.Distance(camPos, anchor);
            if (distance > maxDistance) continue;

            var screen = camera.WorldToScreenPoint(anchor);
            if (screen.z <= 0f) continue;

            var x = screen.x / scale;
            var y = (Screen.height - screen.y) / scale;
            var text = distance < 12f ? DisplayName(player) : $"{DisplayName(player)}\n{FormatDistance(distance)}{(player.IsGhost ? " · ghost" : "")}";
            var content = new GUIContent(text);
            var size = _tag.CalcSize(content);
            var rect = new Rect(x - size.x / 2f, y - size.y, size.x, size.y);

            var alpha = Mathf.Clamp01(1.2f - distance / maxDistance);
            var old = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, alpha);
            GUI.Label(new Rect(rect.x + 1.5f, rect.y + 1.5f, rect.width, rect.height), text, _tagShadow);
            if (VoiceChatComponent.Instance != null && VoiceChatComponent.Instance.IsTalking(player.NetId))
                GUI.color = new Color(NearbyColor.r, NearbyColor.g, NearbyColor.b, alpha);
            GUI.Label(rect, text, _tag);
            GUI.color = old;
        }
    }

    #endregion

    #region Text helpers

    private static string DisplayName(NetworkEventsComponent.RemotePlayer player) =>
        string.IsNullOrWhiteSpace(player.Name) ? $"Trucker {player.NetId}" : player.Name;

    private static string FormatDistance(float metres) =>
        metres >= 1000f ? $"{metres / 1000f:0.0} km" : $"{metres:0} m";

    private static string Where(NetworkEventsComponent.RemotePlayer player, string localSector, Camera camera)
    {
        if (string.IsNullOrEmpty(player.Sector) || player.Sector == "none") return "Loading...";
        if (player.Sector != localSector) return PrettySector(player.Sector);
        var target = player.TruckObj != null ? player.TruckObj : player.PlayerObj;
        if (target == null || camera == null) return "Same sector";
        return "Here, " + FormatDistance(Vector3.Distance(camera.transform.position, target.transform.position));
    }

    /// <summary>Sector scene names look like "Sector_09_JunkFields"; this makes that "Junk Fields".</summary>
    private static string PrettySector(string sector)
    {
        if (string.IsNullOrEmpty(sector)) return "Main menu";
        var words = new List<string>();
        foreach (var part in sector.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Equals("Sector", StringComparison.OrdinalIgnoreCase) || part.All(char.IsDigit)) continue;
            // Split CamelCase: "JunkFields" -> "Junk Fields".
            var spaced = new System.Text.StringBuilder();
            for (var i = 0; i < part.Length; i++)
            {
                if (i > 0 && char.IsUpper(part[i]) && char.IsLower(part[i - 1])) spaced.Append(' ');
                spaced.Append(part[i]);
            }
            words.Add(spaced.ToString());
        }
        return words.Count == 0 ? sector : string.Join(" ", words);
    }

    private string Hauling(NetworkEventsComponent.RemotePlayer player)
    {
        var containers = player.Containers;
        if (containers.Length == 0)
            return player.TrailerCount > 0 ? $"{player.TrailerCount} trailer(s)" : "Nothing";

        var first = CargoName(containers[0].CargoTypeId);
        var worst = containers.Min(c => c.Condition);
        var damage = worst <= 0.95f ? $", trailer at {worst:P0}" : "";
        return containers.Length == 1 ? first + damage : $"{first} +{containers.Length - 1} more{damage}";
    }

    private string CargoName(string cargoTypeId)
    {
        if (string.IsNullOrEmpty(cargoTypeId)) return "Unknown cargo";
        if (_cargoNames.TryGetValue(cargoTypeId, out var cached)) return cached;

        var name = cargoTypeId;
        try
        {
            var catalogue = CargoMetadataProvider.instance?.cargoCatalogue;
            if (catalogue != null && catalogue.lookUp.TryGetValue(cargoTypeId, out var cargoType) && cargoType != null)
            {
                var display = cargoType.displayName;
                if (!string.IsNullOrWhiteSpace(display)) name = display;
            }
        }
        catch
        {
            // keep the id
        }
        _cargoNames[cargoTypeId] = name;
        return name;
    }

    private static Il2CppReferenceArray<GUILayoutOption> W(float width) => new(new[] { GUILayout.Width(width) });
    private static Il2CppReferenceArray<GUILayoutOption> H(float height) => new(new[] { GUILayout.Height(height) });

    #endregion

    #region Styles

    private void EnsureStyles()
    {
        // Textures can be unloaded with a scene; rebuild the styles if that happened.
        if (_stylesReady && _windowTex != null) return;

        _windowTex = MakeTex(new Color(0.07f, 0.08f, 0.10f, 0.94f));
        _tabOnTex = MakeTex(new Color(0.95f, 0.62f, 0.12f, 1f));
        _tabOffTex = MakeTex(new Color(0.18f, 0.19f, 0.22f, 1f));
        _fieldTex = MakeTex(new Color(0.14f, 0.15f, 0.18f, 1f));
        _buttonTex = MakeTex(new Color(0.24f, 0.26f, 0.30f, 1f));
        _buttonHoverTex = MakeTex(new Color(0.32f, 0.34f, 0.40f, 1f));

        var text = new Color(0.92f, 0.93f, 0.95f);
        var muted = new Color(0.62f, 0.65f, 0.70f);

        _window = new GUIStyle(GUI.skin.box);
        _window.normal.background = _windowTex;

        _label = new GUIStyle(GUI.skin.label) { fontSize = 18, wordWrap = true };
        _label.normal.textColor = text;

        _title = new GUIStyle(_label) { fontSize = 28, fontStyle = FontStyle.Bold, wordWrap = false };
        _title.normal.textColor = new Color(0.98f, 0.70f, 0.20f);

        _header = new GUIStyle(_label) { fontSize = 20, fontStyle = FontStyle.Bold };
        _header.normal.textColor = text;

        _small = new GUIStyle(_label) { fontSize = 15, clipping = TextClipping.Overflow };
        _small.normal.textColor = muted;

        _muted = new GUIStyle(_label);
        _muted.normal.textColor = muted;

        _error = new GUIStyle(_label);
        _error.normal.textColor = new Color(1f, 0.45f, 0.40f);

        _good = new GUIStyle(_label);
        _good.normal.textColor = new Color(0.45f, 0.90f, 0.55f);

        _field = new GUIStyle(GUI.skin.textField) { fontSize = 18, padding = new RectOffset(8, 8, 6, 6) };
        _field.normal.background = _fieldTex;
        _field.focused.background = _buttonTex;
        _field.hover.background = _fieldTex;
        _field.normal.textColor = text;
        _field.focused.textColor = Color.white;
        _field.hover.textColor = text;

        _button = new GUIStyle(GUI.skin.button) { fontSize = 18, padding = new RectOffset(12, 12, 7, 7) };
        _button.normal.background = _buttonTex;
        _button.hover.background = _buttonHoverTex;
        _button.active.background = _tabOnTex;
        _button.normal.textColor = text;
        _button.hover.textColor = Color.white;
        _button.active.textColor = Color.black;

        _tabOff = new GUIStyle(_button);
        _tabOff.normal.background = _tabOffTex;
        _tabOn = new GUIStyle(_button);
        _tabOn.normal.background = _tabOnTex;
        _tabOn.hover.background = _tabOnTex;
        _tabOn.normal.textColor = Color.black;
        _tabOn.hover.textColor = Color.black;

        _toggle = new GUIStyle(GUI.skin.toggle) { fontSize = 18 };
        _toggle.normal.textColor = muted;
        _toggle.onNormal.textColor = text;
        _toggle.hover.textColor = Color.white;
        _toggle.onHover.textColor = Color.white;

        _tag = new GUIStyle(GUI.skin.label) { fontSize = 17, fontStyle = FontStyle.Bold, alignment = TextAnchor.LowerCenter, wordWrap = false };
        _tag.normal.textColor = Color.white;
        _tagShadow = new GUIStyle(_tag);
        _tagShadow.normal.textColor = new Color(0f, 0f, 0f, 0.85f);

        _hint = new GUIStyle(_label) { fontSize = 19, alignment = TextAnchor.MiddleCenter, wordWrap = false };
        _hintKeys = new GUIStyle(_hint) { fontStyle = FontStyle.Bold };
        _hintKeys.normal.textColor = new Color(0.98f, 0.70f, 0.20f);

        _deviceName = new GUIStyle(_small) { alignment = TextAnchor.MiddleCenter, wordWrap = false, clipping = TextClipping.Clip };
        _deviceName.normal.textColor = _label.normal.textColor;
        _slider = null; // made again from the new textures

        _hud = new GUIStyle(_tag) { fontSize = 15, fontStyle = FontStyle.Normal, alignment = TextAnchor.UpperRight };
        _hud.normal.textColor = new Color(0.95f, 0.95f, 0.95f, 0.85f);

        _stylesReady = true;
    }

    private static Texture2D MakeTex(Color color)
    {
        var tex = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
        tex.SetPixel(0, 0, color);
        tex.Apply();
        return tex;
    }

    #endregion
}
