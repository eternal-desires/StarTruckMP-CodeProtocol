using System.Text.Json;
using BepInEx.Configuration;
using BepInEx.Logging;
using StarTruckMP.Client.Interaction;
using StarTruckMP.Client.Voice;
using UnityEngine;

namespace StarTruckMP.Client;

public static class App
{
    public static ConfigEntry<string> ServerAddress;
    public static ConfigEntry<string> ServerPort;
    public static ConfigEntry<string> MicrophoneDeviceName;
    public static ConfigEntry<float> MicrophoneVolume;
    public static ConfigEntry<bool> NoiseSuppression;
    public static ConfigEntry<bool> VoiceEnabled;
    public static ConfigEntry<KeyCode> RadioKey;
    public static ConfigEntry<KeyCode> NearbyKey;
    public static ConfigEntry<NearbyMode> NearbyMode;
    public static ConfigEntry<float> OpenMicLevel;
    public static ConfigEntry<float> RadioVolume;
    public static ConfigEntry<float> NearbyVolume;
    public static ConfigEntry<bool> IgnoreSslValidation;
    public static ConfigEntry<bool> AutoConnect;
    public static ConfigEntry<string> PlayerName;
    public static ConfigEntry<KeyCode> MenuKey;
    public static ConfigEntry<KeyCode> ChatKey;
    public static ConfigEntry<bool> ShowNameTags;
    public static ConfigEntry<float> NameTagDistance;
    public static ConfigEntry<bool> ShowStatusHud;
    public static ConfigEntry<float> UiScale;
    public static ConfigEntry<string> HostPort;
    public static ConfigEntry<int> HostMaxPlayers;
    public static ConfigEntry<bool> HostCollisions;
    public static ConfigEntry<bool> HostGhostMode;
    public static ConfigEntry<bool> HostVoiceChat;
    public static ConfigEntry<bool> HostRadioAcrossSectors;
    public static ConfigEntry<KeyCode> ActionKey;
    public static ConfigEntry<KeyCode> AcceptKey;
    public static ConfigEntry<KeyCode> DeclineKey;
    public static ConfigEntry<Answer> Visitors;
    public static ConfigEntry<Answer> TowRequests;
    public static ConfigFile Config;

    public static void Configure(ConfigFile config)
    {
        ServerAddress = config.Bind("Connection", "ServerAddress", "127.0.0.1", "StarTruckMP server address");
        ServerPort = config.Bind("Connection", "ServerPort", "7777", "StarTruckMP server port");
        MicrophoneDeviceName = config.Bind("Audio", "MicrophoneDeviceName", string.Empty, "Exact microphone device name to use. Leave empty for the Windows default. The microphone is only opened while you talk or test it.");
        MicrophoneVolume = config.Bind("Audio", "MicrophoneVolume", 1f, "How loud your microphone is for others (1 = as it is).");
        NoiseSuppression = config.Bind("Audio", "NoiseSuppression", true, "Remove fans, keyboards and other noise from your microphone.");
        VoiceEnabled = config.Bind("Voice", "Enabled", true, "Voice chat with other players. When off, you don't hear them and they don't hear you.");
        RadioKey = config.Bind("Voice", "RadioKey", KeyCode.H, "Hold to talk on the CB radio, from anywhere. The handset in your truck works too.");
        NearbyKey = config.Bind("Voice", "NearbyKey", KeyCode.V, "Hold to talk to players nearby.");
        NearbyMode = config.Bind("Voice", "NearbyMode", Voice.NearbyMode.PushToTalk, "OpenMic: players nearby hear you whenever you say something, without holding a key.");
        OpenMicLevel = config.Bind("Voice", "OpenMicLevel", 0.35f, "How loud you have to be before an open microphone sends (0 to 1, the menu shows your level).");
        RadioVolume = config.Bind("Voice", "RadioVolume", 1f, "Volume of voices on the CB radio.");
        NearbyVolume = config.Bind("Voice", "NearbyVolume", 1f, "Volume of voices nearby.");
        IgnoreSslValidation = config.Bind("Connection", "IgnoreSslValidation", false, "Accept any server certificate. When off, a server's self-signed certificate is remembered the first time you join it and must not change afterwards (see StarTruckMP.knownservers).");
        AutoConnect = config.Bind("Connection", "AutoConnect", false, "Join ServerAddress automatically when a save is loaded, without opening the multiplayer menu.");
        PlayerName = config.Bind("Player", "Name", string.Empty, "Name shown to other players. Leave empty to use your Steam name.");
        MenuKey = config.Bind("Interface", "MenuKey", KeyCode.F1, "Key that opens the multiplayer menu (join, host, player list).");
        ChatKey = config.Bind("Interface", "ChatKey", KeyCode.T, "Key that opens the chat box (Enter sends, Esc cancels).");
        ShowNameTags = config.Bind("Interface", "ShowNameTags", true, "Show names above other players and their trucks.");
        NameTagDistance = config.Bind("Interface", "NameTagDistance", 3000f, "Hide name tags of players farther away than this, in metres.");
        ShowStatusHud = config.Bind("Interface", "ShowStatusHud", true, "Show a small connection status line in the corner of the screen.");
        UiScale = config.Bind("Interface", "UiScale", 1f, "Size of the multiplayer menu and name tags (1 = sized for the screen height).");
        HostPort = config.Bind("Hosting", "Port", "7777", "Port used when you host a server from the menu (TCP and UDP).");
        HostMaxPlayers = config.Bind("Hosting", "MaxPlayers", 8, "Player limit when you host a server from the menu.");
        HostCollisions = config.Bind("Hosting", "Collisions", false, "Other players' trucks and trailers are solid on servers you host from the menu.");
        HostGhostMode = config.Bind("Hosting", "GhostMode", true, "On servers you host from the menu, trucks that crowd a cargo zone or docking bay turn see-through and can't be hit.");
        HostVoiceChat = config.Bind("Hosting", "VoiceChat", true, "Players can talk to each other on servers you host from the menu.");
        HostRadioAcrossSectors = config.Bind("Hosting", "RadioAcrossSectors", true, "On servers you host from the menu, the CB radio reaches every sector, not only the one you are in.");
        ActionKey = config.Bind("Interaction", "ActionKey", KeyCode.J, "Key for everything you do with other players: ask to come aboard, leave their truck, take a truck in tow, let go of it. The screen says what it does at the moment.");
        AcceptKey = config.Bind("Interaction", "AcceptKey", KeyCode.Y, "Key that says yes when another player asks something.");
        DeclineKey = config.Bind("Interaction", "DeclineKey", KeyCode.N, "Key that says no when another player asks something.");
        Visitors = config.Bind("Interaction", "Visitors", Answer.Ask, "What happens when a player wants to come aboard your truck.");
        TowRequests = config.Bind("Interaction", "TowRequests", Answer.Ask, "What happens when a player wants to take your truck in tow.");
        Config = config;
    }

    public static ManualLogSource Log;
    
    public static JsonSerializerOptions JsonReaderOptions = new() { PropertyNameCaseInsensitive = true };
    public static JsonSerializerOptions JsonWriterOptions = new() { WriteIndented = false };
}