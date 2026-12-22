using HarmonyLib;
using NodeCanvas.Tasks.Actions;
using StarTruckMP.Client.Interaction;

namespace StarTruckMP.Client.Patches;

/// <summary>Lets the game's airlock sequences play at the truck we are visiting instead of our own.</summary>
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
}