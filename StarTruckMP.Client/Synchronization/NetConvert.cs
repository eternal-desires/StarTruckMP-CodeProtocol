using UnityEngine;

namespace StarTruckMP.Client.Synchronization;

/// <summary>Vectors and rotations between Unity and the network.</summary>
internal static class NetConvert
{
    internal static Vector3 ToUnity(this Shared.Vector3 v) => new(v.X, v.Y, v.Z);

    internal static Quaternion ToUnity(this Shared.Quaternion q)
    {
        var length = Mathf.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
        return length < 1e-6f ? Quaternion.identity : new Quaternion(q.X / length, q.Y / length, q.Z / length, q.W / length);
    }

    internal static Shared.Vector3 ToShared(this Vector3 v) => new() { X = v.x, Y = v.y, Z = v.z };

    internal static Shared.Quaternion ToShared(this Quaternion q) => new() { X = q.x, Y = q.y, Z = q.z, W = q.w };
}