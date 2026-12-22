using System;
using System.Collections.Generic;
using NVector3 = System.Numerics.Vector3;
using UQuaternion = UnityEngine.Quaternion;
using UVector3 = UnityEngine.Vector3;

namespace StarTruckMP.Client.Synchronization;

/// <summary>
/// A rotated box in scene space, for the rough shape of trucks, trailers and loading zones.
/// Uses System.Numerics so the overlap maths doesn't cross into the game for every operation.
/// </summary>
internal readonly struct Box
{
    private readonly NVector3 _center, _half;
    private readonly NVector3 _x, _y, _z;

    /// <param name="position">Position of the object the box belongs to.</param>
    /// <param name="rotation">Rotation of that object.</param>
    /// <param name="localCenter">Centre of the box relative to the object.</param>
    /// <param name="half">Half the size of the box along each of its axes.</param>
    internal Box(UVector3 position, UQuaternion rotation, UVector3 localCenter, UVector3 half)
    {
        var q = new System.Numerics.Quaternion(rotation.x, rotation.y, rotation.z, rotation.w);
        _x = NVector3.Transform(NVector3.UnitX, q);
        _y = NVector3.Transform(NVector3.UnitY, q);
        _z = NVector3.Transform(NVector3.UnitZ, q);
        _center = Convert(position) + _x * localCenter.x + _y * localCenter.y + _z * localCenter.z;
        _half = Convert(half);
    }

    private static NVector3 Convert(UVector3 v) => new(v.x, v.y, v.z);

    /// <summary>
    /// Whether the boxes overlap, or come closer than <paramref name="margin"/> metres.
    /// With a negative margin: whether they overlap by more than that.
    /// </summary>
    internal bool Overlaps(in Box other, float margin)
    {
        var d = other._center - _center;
        return !(Separated(_x, d, other, margin) || Separated(_y, d, other, margin) || Separated(_z, d, other, margin) ||
                 Separated(other._x, d, other, margin) || Separated(other._y, d, other, margin) || Separated(other._z, d, other, margin) ||
                 SeparatedAcross(_x, d, other, margin) || SeparatedAcross(_y, d, other, margin) || SeparatedAcross(_z, d, other, margin));
    }

    private bool SeparatedAcross(NVector3 axis, NVector3 d, in Box other, float margin) =>
        Separated(NVector3.Cross(axis, other._x), d, other, margin) ||
        Separated(NVector3.Cross(axis, other._y), d, other, margin) ||
        Separated(NVector3.Cross(axis, other._z), d, other, margin);

    private bool Separated(NVector3 axis, NVector3 d, in Box other, float margin)
    {
        var length = axis.Length();
        if (length < 1e-3f) return false; // parallel edges, covered by the face axes
        axis /= length;
        return Math.Abs(NVector3.Dot(d, axis)) > Reach(axis) + other.Reach(axis) + margin;
    }

    private float Reach(NVector3 axis) =>
        _half.X * Math.Abs(NVector3.Dot(_x, axis)) +
        _half.Y * Math.Abs(NVector3.Dot(_y, axis)) +
        _half.Z * Math.Abs(NVector3.Dot(_z, axis));

    /// <summary>Whether any box of one vehicle overlaps (or comes within the margin of) any box of the other.</summary>
    internal static bool AnyOverlap(List<Box> a, List<Box> b, float margin)
    {
        foreach (var boxA in a)
            foreach (var boxB in b)
                if (boxA.Overlaps(boxB, margin))
                    return true;
        return false;
    }
}
