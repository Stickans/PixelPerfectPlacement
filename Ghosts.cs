using System;
using System.Collections.Generic;
using Il2CppAssets.Scripts.Unity.Display;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using static PixelPerfectPlacement.PixelPerfectPlacementMod;
using Object = UnityEngine.Object;
using UIInputManager = Il2CppAssets.Scripts.Unity.UI_New.InGame.InputManager;

namespace PixelPerfectPlacement;

/// <summary>
/// See-through copies of the tower being placed, shown at the other nearby snap spots.
/// Built once per tower type from the game's own placement ghost: skinned meshes are baked into static meshes
/// and drawn with a transparent unlit material.
/// </summary>
internal static class Ghosts
{
    private static readonly string[] ShaderNames =
    {
        "Sprites/Default",
        "UI/Default",
        "Universal Render Pipeline/Unlit",
        "Unlit/Transparent"
    };

    private static readonly string[] TextureProperties =
        { "_MainTex", "_BaseMap", "_BaseColorMap", "_Albedo", "_MainTexture", "_Diffuse", "_Texture" };

    private static GameObject template;
    private static string templateKey;
    private static float waitStart = -1;
    private static float nextTry;
    private static bool loggedWait;
    private static long templateSignature;
    private static float nextCheck;
    private static readonly List<GameObject> pool = new();
    private static readonly List<Material> materials = new();
    private static readonly List<Mesh> meshes = new();
    private static float appliedOpacity = -1;
    private static Shader shader;
    private static bool shaderSearched;

    public static void Clear()
    {
        DestroyTemplate();
        templateKey = null;
        waitStart = -1;
        nextTry = 0;
        loggedWait = false;
    }

    /// <summary>Throw away the copied model (and its copies), keeping track of which tower it was for.</summary>
    private static void DestroyTemplate()
    {
        foreach (var go in pool)
        {
            if (go != null) Object.Destroy(go);
        }
        pool.Clear();

        if (template != null) Object.Destroy(template);
        template = null;
        templateSignature = 0;
        nextCheck = 0;

        foreach (var m in materials)
        {
            if (m != null) Object.Destroy(m);
        }
        materials.Clear();

        foreach (var m in meshes)
        {
            if (m != null) Object.Destroy(m);
        }
        meshes.Clear();

        appliedOpacity = -1;
    }

    public static void Hide()
    {
        foreach (var go in pool)
        {
            if (go != null && go.activeSelf) go.SetActive(false);
        }
    }

    public static void Show(UIInputManager im, List<Candidate> cands, int selected)
    {
        int max = GhostCount;
        if (!ShowGhosts || max <= 0 || cands.Count <= 1)
        {
            Hide();
            return;
        }

        var graphics = im.placementGraphics;
        if (graphics == null || graphics.Count == 0)
        {
            Hide();
            return;
        }

        var node = graphics[0];
        if (node == null || !EnsureTemplate(im, graphics))
        {
            Hide();
            return;
        }

        ApplyOpacity();

        // Display space is (x, height, -y). Keep the main ghost's height and any small display offset.
        var ghostPos = node.transform.position;
        var t = cands[selected].P;
        var offX = ghostPos.x - (float) t.X;
        var offZ = ghostPos.z + (float) t.Y;
        if (Math.Abs(offX) > 3 || Math.Abs(offZ) > 3)
        {
            offX = 0;
            offZ = 0;
        }

        var shown = 0;
        for (var i = 0; i < cands.Count && shown < max; i++)
        {
            if (i == selected) continue;
            var p = cands[i].P;
            var go = GetPooled(shown);
            if (go == null) break;
            go.transform.position = new Vector3((float) p.X + offX, ghostPos.y, -(float) p.Y + offZ);
            if (!go.activeSelf) go.SetActive(true);
            shown++;
        }

        for (var i = shown; i < pool.Count; i++)
        {
            if (pool[i] != null && pool[i].activeSelf) pool[i].SetActive(false);
        }
    }

    private static GameObject GetPooled(int i)
    {
        while (pool.Count <= i) pool.Add(null);
        if (pool[i] == null)
        {
            if (template == null) return null;
            var go = Object.Instantiate(template);
            go.name = "PixelPerfectPlacement_Ghost";
            pool[i] = go;
        }
        return pool[i];
    }

    /// <summary>Range circles and other big helper graphics aren't part of the tower's look.</summary>
    private static bool Usable(Renderer r, float maxSize)
    {
        if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) return false;
        var size = r.bounds.size;
        return Math.Max(size.x, size.z) <= maxSize;
    }

    /// <summary>
    /// Which pieces the placement ghost is made of right now. The game loads them one by one and adds each to the
    /// list when it's ready, so on a tower's first use (like the first hero of a match) a small effect can arrive
    /// before the model itself.
    /// </summary>
    private static long Signature(Il2CppSystem.Collections.Generic.List<UnityDisplayNode> graphics, float maxSize)
    {
        long sig = graphics.Count;
        for (var i = 0; i < graphics.Count; i++)
        {
            var node = graphics[i];
            if (node == null) continue;
            var shown = 0;
            var renderers = node.GetComponentsInChildren<Renderer>(false);
            if (renderers != null)
            {
                foreach (var r in renderers)
                {
                    if (Usable(r, maxSize)) shown = 1;
                }
            }
            sig = sig * 1000003 + node.GetInstanceID() * 2 + shown;
        }
        return sig;
    }

    private static bool EnsureTemplate(UIInputManager im, Il2CppSystem.Collections.Generic.List<UnityDisplayNode> graphics)
    {
        var key = im.placementModel?.name;
        if (templateKey != key)
        {
            Clear();
            templateKey = key;
        }

        var maxSize = Math.Max(30f, Snapper.FootprintRadius(im.placementModel) * 6f);
        var now = Time.realtimeSinceStartup;
        if (template != null)
        {
            // Rebuild when a piece of the ghost finished loading after the copy was made
            if (now < nextCheck) return true;
            nextCheck = now + 0.25f;
            if (Signature(graphics, maxSize) == templateSignature) return true;
            DestroyTemplate();
            nextTry = 0;
        }

        // The ghost's model loads asynchronously, and the first hero of a match can take a few seconds. Never give
        // up: try every frame for a second, then a few times a second.
        if (now < nextTry) return false;
        if (waitStart < 0) waitStart = now;
        nextTry = now - waitStart < 1f ? 0f : now + 0.25f;
        if (!loggedWait && now - waitStart > 5f)
        {
            loggedWait = true;
            if (DebugLogging) Log.Msg($"Still waiting for {key}'s model to copy for the ghost preview");
        }

        // Every piece of the ghost (the model, plus any effects the game shows with it), placed relative to the first
        var renderers = new List<Renderer>();
        for (var i = 0; i < graphics.Count; i++)
        {
            var node = graphics[i];
            if (node == null) continue;
            var found = node.GetComponentsInChildren<Renderer>(false);
            if (found == null) continue;
            foreach (var r in found)
            {
                if (Usable(r, maxSize)) renderers.Add(r);
            }
        }
        if (renderers.Count == 0) return false;

        var rootPos = graphics[0].transform.position;
        var signature = Signature(graphics, maxSize);

        var root = new GameObject("PixelPerfectPlacement_GhostTemplate");
        root.SetActive(false);

        var made = 0;
        foreach (var r in renderers)
        {
            GameObject child = null;

            var sr = r.TryCast<SpriteRenderer>();
            if (sr != null)
            {
                if (sr.sprite == null) continue;
                var mat = MakeMaterial(sr.sharedMaterial);
                if (mat == null) continue;
                child = new GameObject("part");
                var csr = child.AddComponent<SpriteRenderer>();
                csr.sprite = sr.sprite;
                csr.flipX = sr.flipX;
                csr.flipY = sr.flipY;
                csr.sharedMaterial = mat;
                csr.sortingLayerID = sr.sortingLayerID;
                csr.sortingOrder = sr.sortingOrder;
                child.transform.localScale = r.transform.lossyScale;
            }
            else
            {
                Mesh mesh = null;
                var baked = false;
                var smr = r.TryCast<SkinnedMeshRenderer>();
                if (smr != null)
                {
                    mesh = new Mesh();
                    smr.BakeMesh(mesh, true);
                    meshes.Add(mesh);
                    baked = true;
                }
                else if (r.TryCast<MeshRenderer>() != null)
                {
                    var mf = r.GetComponent<MeshFilter>();
                    if (mf != null) mesh = mf.sharedMesh;
                }
                if (mesh == null) continue;

                var src = r.sharedMaterials;
                var count = src?.Length ?? 0;
                if (count == 0) continue;
                var mats = new Il2CppReferenceArray<Material>(count);
                var allOk = true;
                for (var i = 0; i < count; i++)
                {
                    mats[i] = MakeMaterial(src[i]);
                    if (mats[i] == null) allOk = false;
                }
                if (!allOk) continue;

                child = new GameObject("part");
                child.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr = child.AddComponent<MeshRenderer>();
                mr.sharedMaterials = mats;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                child.transform.localScale = baked ? Vector3.one : r.transform.lossyScale;
            }

            child.layer = r.gameObject.layer;
            child.transform.SetParent(root.transform, false);
            child.transform.localPosition = r.transform.position - rootPos;
            child.transform.localRotation = r.transform.rotation;
            made++;
        }

        if (made == 0)
        {
            Object.Destroy(root);
            return false;
        }

        template = root;
        templateSignature = signature;
        nextCheck = now + 0.25f;
        appliedOpacity = -1;
        if (DebugLogging)
        {
            Log.Msg($"Ghost preview for {key} built from {made} parts of {graphics.Count} pieces after {now - waitStart:0.00} s using shader " +
                    $"{(shader != null ? shader.name : "copies of the original materials")}");
        }
        return true;
    }

    private static Shader GhostShader()
    {
        if (shaderSearched) return shader;
        shaderSearched = true;
        foreach (var name in ShaderNames)
        {
            var s = Shader.Find(name);
            if (s != null)
            {
                shader = s;
                break;
            }
        }
        if (shader == null) Log.Warning("No transparent shader found; ghost previews may look solid.");
        return shader;
    }

    private static Texture MainTexture(Material src)
    {
        if (src == null) return null;
        foreach (var prop in TextureProperties)
        {
            if (!src.HasProperty(prop)) continue;
            var tex = src.GetTexture(prop);
            if (tex != null) return tex;
        }
        return null;
    }

    private static Material MakeMaterial(Material src)
    {
        var sh = GhostShader();
        Material m;
        if (sh != null)
        {
            m = new Material(sh);
            var tex = MainTexture(src);
            if (tex != null)
            {
                if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", tex);
                if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", tex);
            }
            if (sh.name.StartsWith("Universal Render Pipeline")) MakeUrpTransparent(m);
            m.renderQueue = 3000;
        }
        else
        {
            if (src == null) return null;
            m = new Material(src);
        }
        materials.Add(m);
        return m;
    }

    private static void MakeUrpTransparent(Material m)
    {
        m.SetFloat("_Surface", 1);
        m.SetFloat("_Blend", 0);
        m.SetFloat("_SrcBlend", (float) BlendMode.SrcAlpha);
        m.SetFloat("_DstBlend", (float) BlendMode.OneMinusSrcAlpha);
        m.SetFloat("_ZWrite", 0);
        m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
    }

    private static void ApplyOpacity()
    {
        float opacity = GhostOpacity;
        if (Math.Abs(opacity - appliedOpacity) < 0.001f) return;
        appliedOpacity = opacity;

        var color = new Color(0.85f, 0.95f, 1f, opacity);
        foreach (var m in materials)
        {
            if (m == null) continue;
            if (m.HasProperty("_Color")) m.SetColor("_Color", color);
            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", color);
        }
    }
}
