using System;
using StarTruckMP.Client.Components;
using StarTruckMP.Client.Synchronization;
using UnityEngine;

namespace StarTruckMP.Client.Interaction;

/// <summary>
/// When the player dies, the game normally tows the truck to a recovery bay and goes on from there. But until the
/// tutorial's job is done, it starts the whole game again from the starter save, wherever the player is by then:
/// a recovery would lose the trailer that this job is about. In a session, starting over would throw away what the
/// players did together. So there we wake up in our own truck, and the truck, the trailer and the job stay as they are.
/// The game decides all this deep inside another method, so what we replace is the event it raises for it.
/// </summary>
internal sealed class TutorialDeath
{
    private PlayerProperties _player; // whose event is replaced
    private GameEvent _restart, _wakeUp;
    private bool _died;

    internal void Tick()
    {
        if (_died)
        {
            _died = false;
            WakeUp();
        }

        var player = PlayerProperties.instance;
        if (_player != null && (_player != player || MultiplayerSession.State == SessionState.Offline))
        {
            _player.ftueRestartEvent = _restart;
            _player = null;
        }
        if (player == null || _player != null || MultiplayerSession.State == SessionState.Offline) return;

        if (_wakeUp == null)
        {
            _wakeUp = ScriptableObject.CreateInstance<GameEvent>();
            _wakeUp.name = "StarTruckMP_WakeUpInTutorial";
            _wakeUp.hideFlags = HideFlags.HideAndDontSave;
            // Not right away: the game is still in the middle of the death sequence when it raises the event.
            _wakeUp.onTriggered += new Action<Il2CppSystem.Object, Il2CppSystem.EventArgs>((_, _) => _died = true);
        }
        _restart = player.ftueRestartEvent;
        player.ftueRestartEvent = _wakeUp;
        _player = player;
    }

    /// <summary>What a recovery does for the player and the air in the cabin, without towing the truck away.</summary>
    private static void WakeUp()
    {
        var player = PlayerProperties.instance;
        if (player == null || PlayerState.Truck == null) return; // left for the main menu meanwhile
        try
        {
            App.Log.LogInfo("[Death] Died during the tutorial: waking up in our own truck instead of starting over");
            var interactions = NetworkEventsComponent.Instance?.Interactions;
            if (interactions != null && interactions.Boarding.IsAboard) interactions.EndVisit();
            else PlayerLocation.instance?.failsafePutPlayerInTruckEvent.Invoke(null);

            var suit = PlayerSpaceWalk.instance?.wearingSuitBinding;
            if (suit != null && suit.Get()) suit.Set(false); // back in its place
            var station = SuitStation.s_instance;
            if (station != null) station.airAmount = station.tweakers.suitAirLitres;

            foreach (var air in UnityEngine.Object.FindObjectsOfType<LifeSupport>()) air.OnRecoveryReset(null, null);
            foreach (var climate in UnityEngine.Object.FindObjectsOfType<TemperatureControlUnit>()) climate.OnRecoveryReset(null, null);
            player.ResetPlayerState();
            foreach (var blackout in UnityEngine.Object.FindObjectsOfType<PlayerStatusOverlayController>()) blackout.ResetOverlayState();

            interactions?.Notify("You passed out and woke up in your own truck.");
        }
        catch (Exception ex)
        {
            App.Log.LogError("[Death] Waking up failed:");
            App.Log.LogError(ex);
        }
    }
}
