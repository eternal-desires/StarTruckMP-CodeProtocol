using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace StarTruckMP.Client.Synchronization;

/// <summary>
/// Makes a remote truck see-through while it is a ghost, with its own paint still recognisable.
///
/// The game's build has no transparent version of its truck paint shader, so real transparency makes
/// the truck lose its colours. Adding its light on top of the background does work with the normal
/// shader, and looks like a hologram.
/// </summary>
internal sealed class GhostLook
{
    private const float Brightness = 0.35f;      // of the normal paint, since it is added to what is behind it
    private const double RescanInterval = 0.5;   // paint and parts can change while the truck is a ghost
    private const int GhostQueue = (int)RenderQueue.Transparent;

    private static readonly int Surface = Shader.PropertyToID("_Surface");
    private static readonly int SrcBlend = Shader.PropertyToID("_SrcBlend");
    private static readonly int DstBlend = Shader.PropertyToID("_DstBlend");
    private static readonly int ZWrite = Shader.PropertyToID("_ZWrite");
    private static readonly int BaseColor = Shader.PropertyToID("_BaseColor");

    private sealed class Swap
    {
        internal Material Original, Ghost;
        internal HideFlags OriginalFlags;
    }

    private readonly GameObject _truck;
    private readonly Dictionary<IntPtr, Swap> _byOriginal = new();
    private readonly Dictionary<IntPtr, Swap> _byGhost = new();
    private double _nextScan;

    internal bool On { get; private set; }

    internal GhostLook(GameObject truck) => _truck = truck;

    /// <summary>Call every frame (main thread).</summary>
    internal void Tick(bool ghost)
    {
        if (_truck == null) return;
        if (On && !ghost)
        {
            On = false;
            Replace(true);
            Release();
        }
        else if (ghost && (!On || FrameClock.Now >= _nextScan))
        {
            On = true;
            _nextScan = FrameClock.Now + RescanInterval;
            Replace(false);
        }
    }

    internal void Dispose() => Release();

    /// <summary>Swaps every solid material of the truck for its ghost version, or back.</summary>
    private void Replace(bool restore)
    {
        foreach (var renderer in _truck.GetComponentsInChildren<Renderer>(true))
        {
            var materials = renderer.sharedMaterials;
            var changed = false;
            for (var i = 0; i < materials.Length; i++)
            {
                var material = materials[i];
                if (material == null) continue;
                Swap swap;
                if (restore)
                {
                    if (!_byGhost.TryGetValue(material.Pointer, out swap)) continue;
                    materials[i] = swap.Original;
                }
                else
                {
                    if (_byGhost.ContainsKey(material.Pointer)) continue;
                    if (!_byOriginal.TryGetValue(material.Pointer, out swap))
                    {
                        swap = MakeGhost(material);
                        if (swap == null) continue;
                    }
                    materials[i] = swap.Ghost;
                }
                changed = true;
            }
            if (changed) renderer.sharedMaterials = materials;
        }
    }

    /// <summary>The ghost version of a material, or null when it is see-through or an effect already.</summary>
    private Swap MakeGhost(Material material)
    {
        if (!material.HasProperty(Surface) || !material.HasProperty(SrcBlend) || !material.HasProperty(BaseColor)) return null;
        if (material.GetFloat(Surface) != 0f) return null;

        var ghost = new Material(material) { name = material.name, hideFlags = HideFlags.DontUnloadUnusedAsset };
        ghost.SetFloat(SrcBlend, (float)BlendMode.One);
        ghost.SetFloat(DstBlend, (float)BlendMode.One);
        ghost.SetFloat(ZWrite, 0f);
        ghost.SetShaderPassEnabled("ShadowCaster", false);
        ghost.renderQueue = GhostQueue;
        var color = ghost.GetColor(BaseColor);
        ghost.SetColor(BaseColor, new Color(color.r * Brightness, color.g * Brightness, color.b * Brightness, color.a));

        // Nothing shows the original while the truck is a ghost; keep the game from unloading it.
        var swap = new Swap { Original = material, Ghost = ghost, OriginalFlags = material.hideFlags };
        material.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        _byOriginal[material.Pointer] = swap;
        _byGhost[ghost.Pointer] = swap;
        return swap;
    }

    private void Release()
    {
        foreach (var swap in _byOriginal.Values)
        {
            if (swap.Original != null) swap.Original.hideFlags = swap.OriginalFlags;
            if (swap.Ghost != null) Object.Destroy(swap.Ghost);
        }
        _byOriginal.Clear();
        _byGhost.Clear();
    }
}
