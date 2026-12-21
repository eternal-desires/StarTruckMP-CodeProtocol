using UnityEngine;

namespace StarTruckMP.Client.Synchronization;

/// <summary>
/// Converts between this client's scene coordinates and the shared "world" coordinates sent over the network.
/// Star Trucker uses a floating origin: the scene is shifted around the player, so the same spot has different
/// scene coordinates on each client. Positions must always travel in world space.
/// </summary>
public static class NetCoords
{
    public static Vector3 ToWorld(Vector3 scenePos) =>
        FloatingOriginManager.Instance != null ? FloatingOriginManager.ToWorldPosition(scenePos) : scenePos;

    public static Vector3 ToScene(Vector3 worldPos) =>
        FloatingOriginManager.Instance != null ? FloatingOriginManager.ToScenePosition(worldPos) : worldPos;
}
