using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;

namespace StarTruckMP.Client.Characters;

/// <summary>The joints of a character. Left and right are the character's own.</summary>
internal enum Joint
{
    Hips, Chest, Head,
    LeftArm, LeftForearm, RightArm, RightForearm,
    LeftThigh, LeftShin, LeftFoot, RightThigh, RightShin, RightFoot
}

/// <summary>
/// A posable version of the game's space suit, which is the only human figure in the game: it has no
/// character models, and the suit itself is one stiff mesh hanging in the truck.
///
/// The game keeps the mesh in graphics memory only, so it is read back from there once. Every loose piece
/// of it (helmet, buckles, backpack) is then tied to one joint, and the fabric bends between two.
/// All suits of the garage share this mesh and differ in their materials.
/// </summary>
internal static class SuitModel
{
    internal const int JointCount = 13;

    /// <summary>Where the joints are in the mesh's own space: feet at zero, facing +z.</summary>
    internal static readonly Vector3[] Joints =
    [
        new(0f, 0.95f, -0.05f), new(0f, 1.15f, -0.04f), new(0f, 1.68f, -0.04f),
        new(-0.27f, 1.53f, -0.06f), new(-0.36f, 1.18f, -0.03f), new(0.27f, 1.53f, -0.06f), new(0.36f, 1.18f, -0.03f),
        new(-0.16f, 0.90f, -0.03f), new(-0.19f, 0.58f, -0.05f), new(-0.19f, 0.20f, -0.08f),
        new(0.16f, 0.90f, -0.03f), new(0.19f, 0.58f, -0.05f), new(0.19f, 0.20f, -0.08f)
    ];

    internal static readonly int[] Parents = [-1, 0, 1, 1, 3, 1, 5, 0, 7, 8, 0, 10, 11];

    private const int FabricSubmesh = 3;
    private const float StiffPieceSize = 0.5f; // metres; larger pieces that aren't fabric bend as well

    private static Mesh _mesh;
    private static bool _failed;

    /// <summary>The posable mesh, or null when this PC's graphics API can't hand it over.</summary>
    internal static Mesh GetMesh(GameObject suit)
    {
        if (_mesh != null || _failed || suit == null) return _mesh;
        var filter = suit.GetComponentInChildren<MeshFilter>(true);
        var source = filter != null ? filter.sharedMesh : null;
        if (source == null) return null; // the suit is still loading

        try
        {
            var started = Time.realtimeSinceStartup;
            _mesh = Build(source);
            App.Log.LogInfo($"[Suit] Built the character model ({_mesh.vertexCount} vertices, {(Time.realtimeSinceStartup - started) * 1000f:0} ms)");
        }
        catch (Exception ex)
        {
            _failed = true;
            App.Log.LogWarning("[Suit] Characters can't be animated on this PC, showing stiff suits: " + ex.Message);
        }
        return _mesh;
    }

    private static Mesh Build(Mesh source)
    {
        if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            throw new NotSupportedException($"the game runs on {SystemInfo.graphicsDeviceType}");
        if (source.vertexBufferCount != 1 || source.indexFormat != IndexFormat.UInt16)
            throw new NotSupportedException("the suit model has changed");

        var count = source.vertexCount;
        var vertexData = ReadBuffer(source.GetNativeVertexBufferPtr(0));
        var indexData = ReadBuffer(source.GetNativeIndexBufferPtr());
        var stride = vertexData.Length / count;

        var positions = new Vector3[count];
        var normals = new Vector3[count];
        var tangents = new Vector4[count];
        var colors = new Color[count];
        var uvs = new Vector4[3][];
        Read(source, vertexData, stride, VertexAttribute.Position, (i, v) => positions[i] = v);
        Read(source, vertexData, stride, VertexAttribute.Normal, (i, v) => normals[i] = v);
        Read(source, vertexData, stride, VertexAttribute.Tangent, (i, v) => tangents[i] = v);
        Read(source, vertexData, stride, VertexAttribute.Color, (i, v) => colors[i] = new Color(v.x, v.y, v.z, v.w));
        for (var channel = 0; channel < uvs.Length; channel++)
        {
            if (!source.HasVertexAttribute(VertexAttribute.TexCoord0 + channel)) continue;
            var uv = uvs[channel] = new Vector4[count];
            Read(source, vertexData, stride, VertexAttribute.TexCoord0 + channel, (i, v) => uv[i] = v);
        }

        var triangles = new int[source.subMeshCount][];
        for (var s = 0; s < triangles.Length; s++)
        {
            var start = (int)source.GetIndexStart(s);
            var baseVertex = (int)source.GetBaseVertex(s);
            var indices = triangles[s] = new int[(int)source.GetIndexCount(s)];
            for (var i = 0; i < indices.Length; i++)
                indices[i] = BitConverter.ToUInt16(indexData, (start + i) * 2) + baseVertex;
        }

        var bounds = source.bounds;
        if (bounds.size.y is < 1.7f or > 2.4f) throw new NotSupportedException("the suit model has changed");

        var mesh = new Mesh { name = "StarTruckMP_Suit", hideFlags = HideFlags.HideAndDontSave };
        mesh.vertices = new Il2CppStructArray<Vector3>(positions);
        mesh.normals = new Il2CppStructArray<Vector3>(normals);
        mesh.tangents = new Il2CppStructArray<Vector4>(tangents);
        mesh.colors = new Il2CppStructArray<Color>(colors);
        for (var channel = 0; channel < uvs.Length; channel++)
            if (uvs[channel] != null) mesh.SetUVs(channel, new Il2CppStructArray<Vector4>(uvs[channel]));
        mesh.subMeshCount = triangles.Length;
        for (var s = 0; s < triangles.Length; s++)
            mesh.SetTriangles(new Il2CppStructArray<int>(triangles[s]), s);
        mesh.boneWeights = new Il2CppStructArray<BoneWeight>(Weigh(positions, triangles));

        var bindPoses = new Matrix4x4[JointCount];
        for (var j = 0; j < JointCount; j++) bindPoses[j] = Matrix4x4.Translate(-Joints[j]);
        mesh.bindposes = new Il2CppStructArray<Matrix4x4>(bindPoses);
        mesh.bounds = bounds;
        return mesh;
    }

    #region Tying the mesh to the joints

    private static BoneWeight[] Weigh(Vector3[] positions, int[][] triangles)
    {
        // Seams split the mesh into more vertices than points: join them by position first, then
        // everything that shares a triangle is one piece.
        var point = new int[positions.Length];
        var byPosition = new Dictionary<(int, int, int), int>(positions.Length);
        for (var i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            var key = ((int)MathF.Round(p.x * 5000f), (int)MathF.Round(p.y * 5000f), (int)MathF.Round(p.z * 5000f));
            if (!byPosition.TryGetValue(key, out point[i])) byPosition[key] = point[i] = i;
        }

        var piece = new int[positions.Length];
        for (var i = 0; i < piece.Length; i++) piece[i] = i;
        int Find(int i)
        {
            while (piece[i] != i) i = piece[i] = piece[piece[i]];
            return i;
        }

        var neighbours = new List<int>[positions.Length];
        void Connect(int a, int b)
        {
            (neighbours[a] ??= new List<int>(8)).Add(b);
            (neighbours[b] ??= new List<int>(8)).Add(a);
        }

        var isFabric = new bool[positions.Length];
        for (var s = 0; s < triangles.Length; s++)
        {
            var t = triangles[s];
            for (var i = 0; i < t.Length; i += 3)
            {
                int a = point[t[i]], b = point[t[i + 1]], c = point[t[i + 2]];
                piece[Find(b)] = Find(a);
                piece[Find(c)] = Find(a);
                Connect(a, b);
                Connect(b, c);
                Connect(c, a);
                if (s == FabricSubmesh) isFabric[a] = isFabric[b] = isFabric[c] = true;
            }
        }

        var boxes = new Dictionary<int, (Vector3 Min, Vector3 Max, bool Fabric)>();
        for (var i = 0; i < positions.Length; i++)
        {
            if (point[i] != i) continue;
            var root = Find(i);
            boxes[root] = boxes.TryGetValue(root, out var box)
                ? (Vector3.Min(box.Min, positions[i]), Vector3.Max(box.Max, positions[i]), box.Fabric || isFabric[i])
                : (positions[i], positions[i], isFabric[i]);
        }

        var bends = new bool[positions.Length];
        for (var i = 0; i < positions.Length; i++)
        {
            var box = boxes[Find(point[i])];
            bends[i] = box.Fabric || (box.Max - box.Min).magnitude >= StiffPieceSize;
        }

        var sleeves = FindSleeves(positions, point, neighbours, bends, out var armpit);
        var withSleeves = new HashSet<int>(); // the gloves are pieces of their own that the search doesn't reach
        foreach (var i in sleeves) withSleeves.Add(Find(i));

        var weights = new BoneWeight[positions.Length];
        for (var i = 0; i < positions.Length; i++)
        {
            if (point[i] != i) continue;
            var root = Find(i);
            var box = boxes[root];
            weights[i] = !bends[i] ? Single(Strongest((box.Min + box.Max) * 0.5f))
                : Blend(positions[i], positions[i].y < armpit && withSleeves.Contains(root) ? sleeves.Contains(i) : null);
        }
        SmoothArmpits(positions, point, neighbours, bends, weights, armpit);
        for (var i = 0; i < positions.Length; i++) weights[i] = weights[point[i]];
        return weights;
    }

    /// <summary>
    /// The arms hang against the body, so distance alone can't tell the inside of a sleeve from the side of
    /// the chest. The surface can: from the wrist up, it only reaches the chest above the armpit.
    /// </summary>
    private static HashSet<int> FindSleeves(Vector3[] positions, int[] point, List<int>[] neighbours, bool[] bends, out float armpit)
    {
        for (armpit = 1.5f; armpit > 1.2f; armpit -= 0.01f)
        {
            var reached = new HashSet<int>();
            var open = new Stack<int>();
            for (var i = 0; i < positions.Length; i++)
                if (point[i] == i && bends[i] && Mathf.Abs(positions[i].x) > 0.38f && positions[i].y is > 1.05f and < 1.2f && reached.Add(i))
                    open.Push(i);

            var intoChest = false;
            while (open.Count > 0 && !intoChest)
            {
                var current = open.Pop();
                if (neighbours[current] == null) continue;
                foreach (var next in neighbours[current])
                {
                    if (positions[next].y >= armpit || !reached.Add(next)) continue;
                    intoChest |= Mathf.Abs(positions[next].x) < 0.17f;
                    open.Push(next);
                }
            }
            if (!intoChest) return reached;
        }
        throw new NotSupportedException("the suit model has changed");
    }

    /// <summary>Spreads the change from chest to arm over the fabric around the armpit, so it doesn't tear sharply.</summary>
    private static void SmoothArmpits(Vector3[] positions, int[] point, List<int>[] neighbours, bool[] bends, BoneWeight[] weights, float armpit)
    {
        var area = new List<int>();
        for (var i = 0; i < positions.Length; i++)
            if (point[i] == i && bends[i] && neighbours[i] != null && positions[i].y > armpit - 0.13f && positions[i].y < armpit + 0.17f &&
                Mathf.Abs(positions[i].x) is > 0.08f and < 0.42f && positions[i].z > -0.22f) area.Add(i);

        // Only the shares of the arms change; the rest stays with what the point had.
        var arm = new Dictionary<int, float>(area.Count);
        foreach (var i in area) arm[i] = ArmShare(weights[i]);
        for (var pass = 0; pass < 14; pass++)
        {
            var next = new Dictionary<int, float>(area.Count);
            foreach (var i in area)
            {
                var sum = 0f;
                foreach (var n in neighbours[i]) sum += arm.TryGetValue(n, out var share) ? share : ArmShare(weights[n]);
                next[i] = Mathf.Lerp(arm[i], sum / neighbours[i].Count, 0.6f);
            }
            arm = next;
        }
        foreach (var i in area)
            weights[i] = Two(Joint.Chest, positions[i].x > 0f ? Joint.RightArm : Joint.LeftArm, arm[i]);
    }

    private static float ArmShare(BoneWeight weight)
    {
        static bool IsArm(int joint) => (Joint)joint is Joint.LeftArm or Joint.LeftForearm or Joint.RightArm or Joint.RightForearm;
        return (IsArm(weight.boneIndex0) ? weight.weight0 : 0f) + (IsArm(weight.boneIndex1) ? weight.weight1 : 0f);
    }
    /// <summary>How far from the middle the arms start at a height; they hang beside the body.</summary>
    private static float ArmStart(float y) => y switch
    {
        > 1.63f => 10f,
        > 1.5f => Mathf.Lerp(0.245f, 0.2f, (y - 1.5f) / 0.13f),
        > 1.2f => Mathf.Lerp(0.27f, 0.245f, (y - 1.2f) / 0.3f),
        > 1.1f => Mathf.Lerp(0.33f, 0.27f, (y - 1.1f) / 0.1f),
        > 1.05f => Mathf.Lerp(0.355f, 0.33f, (y - 1.05f) / 0.05f),
        > 0.72f => 0.355f,
        _ => 10f
    };

    private static float Ramp(float from, float to, float value) => Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((value - from) / (to - from)));

    /// <param name="sleeve">Whether the point belongs to an arm, or null to go by its position.</param>
    private static BoneWeight Blend(Vector3 p, bool? sleeve = null)
    {
        var right = p.x > 0f;
        var side = Mathf.Abs(p.x);

        // Low down the arm and the body are separate surfaces; at the shoulder they are one.
        var armStart = ArmStart(p.y);
        var arm = sleeve is { } known ? known ? 1f : 0f
            : p.y > 1.2f ? Ramp(armStart - 0.035f, armStart + 0.035f, side) : side > armStart ? 1f : 0f;
        if (arm > 0.999f)
        {
            var forearm = Ramp(1.24f, 1.12f, p.y);
            return Two(right ? Joint.RightArm : Joint.LeftArm, right ? Joint.RightForearm : Joint.LeftForearm, forearm);
        }
        if (arm > 0.001f) return Two(Joint.Chest, right ? Joint.RightArm : Joint.LeftArm, arm);

        if (p.z < -0.22f && p.y > 1.0f && p.y < 1.82f) return Single(Joint.Chest); // the backpack
        if (p.y > 1.4f) return Two(Joint.Chest, Joint.Head, Ramp(1.60f, 1.68f, p.y));
        if (p.y > 0.98f) return Two(Joint.Hips, Joint.Chest, Ramp(1.02f, 1.18f, p.y));

        var thigh = right ? Joint.RightThigh : Joint.LeftThigh;
        var shin = right ? Joint.RightShin : Joint.LeftShin;
        if (p.y > 0.76f)
        {
            // Between the legs both pull on the fabric; keep the middle with the hips.
            var leg = Ramp(0.98f, 0.82f, p.y) * Ramp(0f, 0.07f, side);
            return Two(Joint.Hips, thigh, leg);
        }
        if (p.y > 0.36f) return Two(thigh, shin, Ramp(0.66f, 0.50f, p.y));
        return Two(shin, right ? Joint.RightFoot : Joint.LeftFoot, Ramp(0.25f, 0.15f, p.y));
    }

    private static Joint Strongest(Vector3 p)
    {
        var w = Blend(p);
        return (Joint)(w.weight0 >= w.weight1 ? w.boneIndex0 : w.boneIndex1);
    }

    private static BoneWeight Single(Joint joint) => new() { boneIndex0 = (int)joint, weight0 = 1f };

    private static BoneWeight Two(Joint a, Joint b, float amountOfB) =>
        new() { boneIndex0 = (int)a, weight0 = 1f - amountOfB, boneIndex1 = (int)b, weight1 = amountOfB };

    #endregion

    #region Reading the mesh back from graphics memory

    private static void Read(Mesh mesh, byte[] data, int stride, VertexAttribute attribute, Action<int, Vector4> store)
    {
        if (!mesh.HasVertexAttribute(attribute)) return;
        var offset = mesh.GetVertexAttributeOffset(attribute);
        var size = mesh.GetVertexAttributeDimension(attribute);
        var format = mesh.GetVertexAttributeFormat(attribute);
        if (format is not (VertexAttributeFormat.Float32 or VertexAttributeFormat.Float16 or VertexAttributeFormat.UNorm8))
            throw new NotSupportedException($"{attribute} is stored as {format}");

        for (var i = 0; i < mesh.vertexCount; i++)
        {
            var at = i * stride + offset;
            var value = Vector4.zero;
            for (var c = 0; c < size; c++)
                value[c] = format switch
                {
                    VertexAttributeFormat.Float32 => BitConverter.ToSingle(data, at + c * 4),
                    VertexAttributeFormat.Float16 => (float)BitConverter.ToHalf(data, at + c * 2),
                    _ => data[at + c] / 255f
                };
            store(i, value);
        }
    }

    /// <summary>
    /// Copies a Direct3D 11 buffer to normal memory. Unity can only do this for meshes marked readable,
    /// and the suit isn't. The numbers are positions in the interfaces' function tables (d3d11.h).
    /// </summary>
    private static unsafe byte[] ReadBuffer(IntPtr buffer)
    {
        if (buffer == IntPtr.Zero) throw new InvalidOperationException("no graphics buffer");
        const uint usageStaging = 3, cpuAccessRead = 0x20000, mapRead = 1;

        IntPtr device = default, context = default, staging = default;
        try
        {
            var bufferTable = *(void***)buffer;
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, void>)bufferTable[3])(buffer, &device);

            var description = stackalloc uint[6]; // size, usage, bind flags, CPU access, misc flags, stride
            ((delegate* unmanaged[Stdcall]<IntPtr, uint*, void>)bufferTable[10])(buffer, description);
            var size = checked((int)description[0]);
            description[1] = usageStaging;
            description[2] = 0;
            description[3] = cpuAccessRead;
            description[4] = 0;
            description[5] = 0;

            var deviceTable = *(void***)device;
            var result = ((delegate* unmanaged[Stdcall]<IntPtr, uint*, IntPtr, IntPtr*, int>)deviceTable[3])(device, description, IntPtr.Zero, &staging);
            if (result < 0) throw new InvalidOperationException($"no staging buffer (0x{result:X8})");

            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, void>)deviceTable[40])(device, &context);
            var contextTable = *(void***)context;
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)contextTable[47])(context, staging, buffer);

            var mapped = stackalloc long[2]; // data pointer, then the row and depth pitch
            result = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, long*, int>)contextTable[14])(context, staging, 0, mapRead, 0, mapped);
            if (result < 0) throw new InvalidOperationException($"can't read the graphics buffer (0x{result:X8})");
            var data = new byte[size];
            Marshal.Copy((IntPtr)mapped[0], data, 0, size);
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)contextTable[15])(context, staging, 0);
            return data;
        }
        finally
        {
            if (staging != IntPtr.Zero) Marshal.Release(staging);
            if (context != IntPtr.Zero) Marshal.Release(context);
            if (device != IntPtr.Zero) Marshal.Release(device);
        }
    }

    #endregion
}