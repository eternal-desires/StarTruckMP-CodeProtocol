using StarTruckMP.Shared.Dto;

namespace StarTruckMP.Client.Synchronization;

/// <summary>
/// The rules of the server we are on. Written by the network thread, read every frame by the
/// main thread. Servers older than protocol 6 never send any, which leaves collisions off.
/// </summary>
public static class ServerRules
{
    private static volatile bool _collisions;
    private static volatile bool _ghostMode = true;
    private static volatile bool _voiceChat = true, _radioAcrossSectors = true;
    private static volatile float _voiceRange = 50f;

    /// <summary>Other players' trucks and trailers are solid.</summary>
    public static bool Collisions => _collisions;

    /// <summary>Other trucks turn into ghosts while they crowd a cargo zone or docking bay with us.</summary>
    public static bool GhostMode => _ghostMode;

    public static bool VoiceChat => _voiceChat;

    /// <summary>The radio reaches players in other sectors too.</summary>
    public static bool RadioAcrossSectors => _radioAcrossSectors;

    /// <summary>How far talking without the radio carries, in metres.</summary>
    public static float VoiceRange => _voiceRange;

    internal static void Apply(ServerRulesDto rules)
    {
        _collisions = rules.Collisions;
        _ghostMode = rules.GhostMode;
        _voiceChat = rules.VoiceChat;
        _radioAcrossSectors = rules.RadioAcrossSectors;
        _voiceRange = rules.VoiceRange;
        App.Log.LogInfo($"[Rules] Truck collisions {(rules.Collisions ? "on" : "off")}, ghost mode {(rules.GhostMode ? "on" : "off")}, " +
                        $"voice chat {(rules.VoiceChat ? "on" : "off")} (radio: {(rules.RadioAcrossSectors ? "every sector" : "own sector")}, nearby: {rules.VoiceRange:0} m)");
    }

    /// <summary>Back to the defaults, so nothing carries over to the next server.</summary>
    internal static void Reset()
    {
        _collisions = false;
        _ghostMode = true;
        _voiceChat = _radioAcrossSectors = true;
        _voiceRange = 50f;
    }
}
