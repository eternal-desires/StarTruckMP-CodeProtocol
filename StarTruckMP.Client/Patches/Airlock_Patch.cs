using HarmonyLib;
using NodeCanvas.Tasks.Actions;
using StarTruckMP.Client.Interaction;

namespace StarTruckMP.Client.Patches;

/// <summary>
/// Lets the game's airlock sequences play at the truck we are visiting instead of our own, and makes the door
/// buttons and the lever work there. Also what the game does to the player, but means for our own truck.
/// </summary>
[HarmonyPatch]
public class Airlock_Patch
{
    [HarmonyPatch(typeof(MovePlayerToAirlockReturn), nameof(MovePlayerToAirlockReturn.OnExecute))]
    [HarmonyPatch(typeof(MovePlayerToAirlockReturn), nameof(MovePlayerToAirlockReturn.OnUpdate))]
    [HarmonyPatch(typeof(MovePlayerToAirlockLaunch), nameof(MovePlayerToAirlockLaunch.OnExecute))]
    [HarmonyPatch(typeof(MovePlayerToAirlockLaunch), nameof(MovePlayerToAirlockLaunch.OnUpdate))]
    [HarmonyPrefix]
    static void Before() => Boarding.BeforeAirlockStep();

    [HarmonyPatch(typeof(MovePlayerToAirlockReturn), nameof(MovePlayerToAirlockReturn.OnExecute))]
    [HarmonyPatch(typeof(MovePlayerToAirlockReturn), nameof(MovePlayerToAirlockReturn.OnUpdate))]
    [HarmonyPatch(typeof(MovePlayerToAirlockLaunch), nameof(MovePlayerToAirlockLaunch.OnExecute))]
    [HarmonyPatch(typeof(MovePlayerToAirlockLaunch), nameof(MovePlayerToAirlockLaunch.OnUpdate))]
    [HarmonyFinalizer]
    static void After() => Boarding.AfterAirlockStep();

    [HarmonyPatch(typeof(MovePlayerToAirlockLaunch), nameof(MovePlayerToAirlockLaunch.OnExecute))]
    [HarmonyPriority(Priority.First)] // before the one above
    [HarmonyPrefix]
    static void Launch() => Boarding.LaunchStarts();

    [HarmonyPatch(typeof(InteractRaycaster), nameof(InteractRaycaster.LateUpdate))]
    [HarmonyPrefix]
    static void BeforeLook(InteractRaycaster __instance) => Boarding.BeforeLook(__instance);

    [HarmonyPatch(typeof(InteractRaycaster), nameof(InteractRaycaster.LateUpdate))]
    [HarmonyFinalizer]
    static void AfterLook(InteractRaycaster __instance) => Boarding.AfterLook(__instance);

    [HarmonyPatch(typeof(InteractRaycaster), nameof(InteractRaycaster.InteractAllowed))]
    [HarmonyPostfix]
    static void Allowed(InteractTarget target, ref bool __result)
    {
        if (!__result) __result = Boarding.IsWayOut(target);
    }

    // The suit uses up its air for as long as it is worn, and only its place in our own truck fills it again.
    // Aboard another truck we breathe the air in there, or a visitor would suffocate after a few minutes.
    [HarmonyPatch(typeof(SuitStation), nameof(SuitStation.OnSimulationTick))]
    [HarmonyPrefix]
    static bool SuitInUse() => !Boarding.IsVisiting;

    // The player died, or had the truck towed away: that ends with them in their own truck.
    [HarmonyPatch(typeof(StarTruck), nameof(StarTruck.InitiateRecovery))]
    [HarmonyPrefix]
    static void Recovery() => Boarding.OwnTruckRecovers();
}