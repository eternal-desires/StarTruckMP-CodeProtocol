using System;
using System.Linq;
using Il2CppInterop.Runtime.Attributes;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Synchronization;
using StarTruckMP.Client.Voice;
using StarTruckMP.Shared;
using StarTruckMP.Shared.Cmd;
using UnityEngine;

namespace StarTruckMP.Client.UI;

/// <summary>
/// Voice chat: the menu tab with the microphone and volumes, and the list of who is talking in the corner.
/// </summary>
public partial class MultiplayerMenuComponent
{
    private static readonly Color RadioColor = new(0.98f, 0.70f, 0.20f);
    private static readonly Color NearbyColor = new(0.45f, 0.90f, 0.55f);
    private static readonly Color ProblemColor = new(1f, 0.45f, 0.40f);

    private Vector2 _voiceScroll;
    private GUIStyle _slider, _sliderThumb;

    /// <summary>On the right, below the game's list of controls.</summary>
    private void DrawVoiceHud(float virtualWidth, float virtualHeight)
    {
        var voice = VoiceChatComponent.Instance;
        if (voice == null || !Network.IsConnected) return;

        var y = virtualHeight * 0.42f;
        if (voice.Notice is { } notice) DrawVoiceLine(virtualWidth, ref y, notice, ProblemColor, 1f);
        else if (voice.Channel is { } own)
            DrawVoiceLine(virtualWidth, ref y, own == VoiceChannel.Radio ? "You, on the radio" : "You, talking nearby", ColorOf(own), 0.35f + voice.Level);

        foreach (var speaker in voice.Speakers)
            DrawVoiceLine(virtualWidth, ref y, speaker.Channel == VoiceChannel.Radio ? $"{NameOf(speaker)}, on the radio" : NameOf(speaker), ColorOf(speaker.Channel), 1f);
    }

    private static Color ColorOf(VoiceChannel channel) => channel == VoiceChannel.Radio ? RadioColor : NearbyColor;

    private static string NameOf(VoiceChatComponent.Speaker speaker) =>
        string.IsNullOrWhiteSpace(speaker.Name) ? $"Trucker {speaker.NetId}" : speaker.Name;

    [HideFromIl2Cpp]
    private void DrawVoiceLine(float virtualWidth, ref float y, string text, Color color, float light)
    {
        var size = _hud.CalcSize(new GUIContent(text));
        var box = new Rect(virtualWidth - size.x - 46f, y, size.x + 34f, 26f);
        GUI.Box(box, GUIContent.none, _chatBox);
        var old = GUI.color;
        GUI.color = new Color(color.r, color.g, color.b, Mathf.Clamp01(light));
        GUI.DrawTexture(new Rect(box.x + 9f, box.y + 8f, 10f, 10f), Texture2D.whiteTexture);
        GUI.color = old;
        GUI.Label(new Rect(box.x + 25f, box.y + (26f - size.y) / 2f, size.x, size.y), text, _hud);
        y += 30f;
    }

    private void DrawVoiceTab()
    {
        var voice = VoiceChatComponent.Instance;
        if (voice == null) return;

        var enabled = GUILayout.Toggle(App.VoiceEnabled.Value, $"  Voice chat: {OnOff(App.VoiceEnabled.Value)}", _toggle);
        if (enabled != App.VoiceEnabled.Value) Save(App.VoiceEnabled, enabled);
        if (Network.IsConnected && !ServerRules.VoiceChat) GUILayout.Label("This server has voice chat turned off.", _error);
        if (!enabled)
        {
            voice.IsTesting = false;
            GUILayout.Label("You don't hear other players and they don't hear you.", _muted);
            return;
        }
        GUILayout.Space(6f);

        DrawMicrophone(voice);
        GUILayout.Space(8f);

        GUILayout.BeginHorizontal();
        GUILayout.Label("Nearby", _label, W(120f));
        if (GUILayout.Button($"Hold {App.NearbyKey.Value}", App.NearbyMode.Value == NearbyMode.PushToTalk ? _tabOn : _tabOff, W(120f)))
            Save(App.NearbyMode, NearbyMode.PushToTalk);
        if (GUILayout.Button("Open mic", App.NearbyMode.Value == NearbyMode.OpenMic ? _tabOn : _tabOff, W(120f)))
            Save(App.NearbyMode, NearbyMode.OpenMic);
        GUILayout.EndHorizontal();
        if (App.NearbyMode.Value == NearbyMode.OpenMic)
        {
            DrawSlider("Sends from", App.OpenMicLevel, 0.05f, 0.9f, v => $"{v * 100f:0} %");
            GUILayout.Label("The bar above turns green when you are loud enough.", _small);
        }
        GUILayout.BeginHorizontal();
        GUILayout.Label("Radio", _label, W(120f));
        GUILayout.Label($"Hold {App.RadioKey.Value}, or take the CB handset and hold its talk button", _label);
        GUILayout.EndHorizontal();
        GUILayout.Space(8f);

        DrawSlider("Radio volume", App.RadioVolume, 0f, 2f, Percent);
        DrawSlider("Nearby volume", App.NearbyVolume, 0f, 2f, Percent);
        DrawPlayerVoices(voice);
    }

    [HideFromIl2Cpp]
    private void DrawMicrophone(VoiceChatComponent voice)
    {
        var devices = MicrophoneCapture.Devices;
        var current = Array.FindIndex(devices, d => string.Equals(d, App.MicrophoneDeviceName.Value, StringComparison.OrdinalIgnoreCase));
        GUILayout.BeginHorizontal();
        GUILayout.Label("Microphone", _label, W(120f));
        var step = 0;
        if (GUILayout.Button("<", _button, W(34f))) step = -1;
        GUILayout.Label(devices.Length == 0 ? "None found" : current < 0 ? "Windows default" : devices[current], _deviceName, W(310f));
        if (GUILayout.Button(">", _button, W(34f))) step = 1;
        GUILayout.EndHorizontal();
        if (step != 0 && devices.Length > 0)
        {
            // -1 is the Windows default, in front of the first device.
            var next = (current + 1 + step + devices.Length + 1) % (devices.Length + 1) - 1;
            Save(App.MicrophoneDeviceName, next < 0 ? "" : devices[next]);
            voice.CloseMicrophone();
        }

        DrawSlider("Your volume", App.MicrophoneVolume, 0f, 4f, Percent);

        voice.ShowLevel();
        GUILayout.BeginHorizontal();
        GUILayout.Label("Level", _label, W(120f));
        var bar = GUILayoutUtility.GetRect(260f, 18f, W(260f));
        bar.y += 6f;
        bar.height = 14f;
        GUI.Box(bar, GUIContent.none, _field);
        var level = voice.Level;
        var openMic = App.NearbyMode.Value == NearbyMode.OpenMic;
        var old = GUI.color;
        GUI.color = !openMic || level >= App.OpenMicLevel.Value ? NearbyColor : new Color(0.6f, 0.62f, 0.66f);
        GUI.DrawTexture(new Rect(bar.x, bar.y, bar.width * level, bar.height), Texture2D.whiteTexture);
        if (openMic)
        {
            GUI.color = RadioColor;
            GUI.DrawTexture(new Rect(bar.x + bar.width * App.OpenMicLevel.Value - 1f, bar.y - 3f, 2f, bar.height + 6f), Texture2D.whiteTexture);
        }
        GUI.color = old;
        GUILayout.Space(12f);
        if (GUILayout.Button(voice.IsTesting ? "Stop test" : "Hear yourself", voice.IsTesting ? _tabOn : _button, W(140f)))
            voice.IsTesting = !voice.IsTesting;
        GUILayout.EndHorizontal();
        if (voice.MicrophoneProblem is { } problem) GUILayout.Label(problem, _error);

        var noise = GUILayout.Toggle(App.NoiseSuppression.Value, "  Remove background noise", _toggle);
        if (noise != App.NoiseSuppression.Value) Save(App.NoiseSuppression, noise);
    }

    [HideFromIl2Cpp]
    private void DrawPlayerVoices(VoiceChatComponent voice)
    {
        var players = NetworkEventsComponent.Instance?.Players.OrderBy(p => p.Name).ToArray();
        if (!Network.IsConnected || players is not { Length: > 0 }) return;
        GUILayout.Space(8f);
        GUILayout.Label("Players", _header);
        _voiceScroll = GUILayout.BeginScrollView(_voiceScroll, H(Mathf.Min(120f, players.Length * 36f + 6f)));
        foreach (var player in players)
        {
            var settings = voice.SettingsOf(player);
            GUILayout.BeginHorizontal();
            GUILayout.Label(DisplayName(player), voice.IsTalking(player.NetId) ? _good : _label, W(170f));
            if (GUILayout.Button(settings.Muted ? "Muted" : "Mute", settings.Muted ? _tabOn : _tabOff, W(80f))) settings.Muted = !settings.Muted;
            GUILayout.Space(8f);
            settings.Volume = Slide(settings.Volume, 0f, 2f, 170f);
            GUILayout.Label(Percent(settings.Volume), _label, W(70f));
            GUILayout.EndHorizontal();
        }
        GUILayout.EndScrollView();
    }

    private static string Percent(float value) => $"{value * 100f:0} %";

    [HideFromIl2Cpp]
    private void DrawSlider(string what, BepInEx.Configuration.ConfigEntry<float> setting, float min, float max, Func<float, string> text)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(what, _label, W(120f));
        var value = Slide(setting.Value, min, max, 260f);
        if (Math.Abs(value - setting.Value) > 0.001f)
        {
            setting.Value = value;
            _unsaved = true; // written when the menu closes, not on every step of the mouse
        }
        GUILayout.Space(12f);
        GUILayout.Label(text(setting.Value), _label, W(80f));
        GUILayout.EndHorizontal();
    }

    private bool _unsaved;

    /// <summary>In steps of 5 %, so it is easy to get back to 100.</summary>
    private float Slide(float value, float min, float max, float width)
    {
        if (_slider == null)
        {
            _slider = new GUIStyle(GUI.skin.horizontalSlider) { fixedHeight = 10f, margin = new RectOffset(4, 4, 11, 4) };
            _slider.normal.background = _fieldTex;
            _sliderThumb = new GUIStyle(GUI.skin.horizontalSliderThumb) { fixedHeight = 18f, fixedWidth = 12f, margin = new RectOffset(0, 0, -4, 0) };
            _sliderThumb.normal.background = _sliderThumb.hover.background = _sliderThumb.active.background = _tabOnTex;
        }
        var moved = GUILayout.HorizontalSlider(value, min, max, _slider, _sliderThumb, W(width));
        return Math.Abs(moved - value) < 0.0001f ? value : Mathf.Clamp(Mathf.Round(moved * 20f) / 20f, min, max);
    }

    private static void Save<T>(BepInEx.Configuration.ConfigEntry<T> setting, T value)
    {
        setting.Value = value;
        App.Config.Save();
    }
}