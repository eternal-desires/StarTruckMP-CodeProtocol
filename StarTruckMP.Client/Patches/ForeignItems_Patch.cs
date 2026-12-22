using HarmonyLib;
using StarTruckMP.Client.Interaction;

namespace StarTruckMP.Client.Patches;

/// <summary>
/// The game asks these two lists what to save. Copies of other players' items must not be in them, or
/// every visit and every drop would double somebody's cargo.
/// </summary>
[HarmonyPatch]
public class ForeignItems_Patch
{
    [HarmonyPatch(typeof(GrabbableTracker), nameof(GrabbableTracker.GetTruckContents))]
    [HarmonyPatch(typeof(GrabbableTracker), nameof(GrabbableTracker.GetSectorContents))]
    [HarmonyPostfix]
    static void Postfix(Il2CppSystem.Collections.Generic.List<GrabbableObject> __result)
    {
        if (__result == null) return;
        for (var i = __result.Count - 1; i >= 0; i--)
            if (Items.IsForeign(__result[i])) __result.RemoveAt(i);
    }
}