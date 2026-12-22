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

    /// <summary>Other players' trucks and trailers are solid.</summary>
    public static bool Collisions => _collisions;

    /// <summary>Other trucks turn into ghosts while they crowd a cargo zone or docking bay with us.</summary>
    public static bool GhostMode => _ghostMode;

    internal static void Apply(ServerRulesDto rules)
    {
        _collisions = rules.Collisions;
        _ghostMode = rules.GhostMode;
        App.Log.LogInfo($"[Rules] Truck collisions {(rules.Collisions ? "on" : "off")}, ghost mode {(rules.GhostMode ? "on" : "off")}");
    }

    /// <summary>Back to the defaults, so nothing carries over to the next server.</summary>
    internal static void Reset()
    {
        _collisions = false;
        _ghostMode = true;
    }
}
