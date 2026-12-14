using System;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Client-only transparent yellow ghost mesh preview for placing a valid PickupItem onto a ShelfSection.
/// </summary>
public sealed class ShelfPlacementPreview : IDisposable
{
    private static readonly int BaseColorPropId = Shader.PropertyToID("_BaseColor");
    private static readonly int ColorPropId = Shader.PropertyToID("_Color");
    private static readonly int SurfacePropId = Shader.PropertyToID("_Surface");
    private static readonly int BlendPropId = Shader.PropertyToID("_Blend");
    private static readonly int SrcBlendPropId = Shader.PropertyToID("_SrcBlend");
    private static readonly int DstBlendPropId = Shader.PropertyToID("_DstBlend");
    private static readonly int ZWritePropId = Shader.PropertyToID("_ZWrite");

    private static readonly Color AllowedColor = new(1f, 0.88f, 0.15f, 0.45f);

    private GameObject cachedSourceObject;
    private GameObject ghostRoot;
    private Material allowedMaterial;

    public void Show(PickupItem sourceItem, Vector3 worldPosition, Quaternion worldRotation)
    {
        Show(sourceItem != null ? sourceItem.gameObject : null, worldPosition, worldRotation);
    }

    public void Show(GameObject sourceObject, Vector3 worldPosition, Quaternion worldRotation)
    {
        if (sourceObject == null)
        {
            Hide();
            return;
        }

        if (allowedMaterial == null)
            allowedMaterial = CreateTransparentGhostMaterial("ShelfGhost_Allowed", AllowedColor);

        if (cachedSourceObject != sourceObject || ghostRoot == null)
        {
            RebuildGhost(sourceObject);
        }

        if (ghostRoot == null)
            return;

        if (!ghostRoot.activeSelf)
            ghostRoot.SetActive(true);

        ghostRoot.transform.SetPositionAndRotation(worldPosition, worldRotation);
    }

    public void Hide()
    {
        if (ghostRoot != null && ghostRoot.activeSelf)
        {
            ghostRoot.SetActive(false);
        }
    }

    public void Dispose()
    {
        DestroyGhost();

        if (allowedMaterial != null)
        {
            UnityEngine.Object.Destroy(allowedMaterial);
            allowedMaterial = null;
        }
    }

    private void RebuildGhost(GameObject sourceObject)
    {
        DestroyGhost();
        cachedSourceObject = sourceObject;

        MeshFilter[] meshFilters = sourceObject.GetComponentsInChildren<MeshFilter>(false);
        if (meshFilters == null || meshFilters.Length == 0)
            return;

        ghostRoot = new GameObject($"ShelfGhost_{sourceObject.name}");
        ghostRoot.hideFlags = HideFlags.DontSave;
        ghostRoot.transform.SetPositionAndRotation(sourceObject.transform.position, sourceObject.transform.rotation);
        ghostRoot.transform.localScale = Vector3.one;

        int partCount = 0;

        for (int i = 0; i < meshFilters.Length; i++)
        {
            MeshFilter sourceFilter = meshFilters[i];
            if (sourceFilter == null || sourceFilter.sharedMesh == null)
                continue;

            MeshRenderer sourceRenderer = sourceFilter.GetComponent<MeshRenderer>();
            if (sourceRenderer == null || !sourceRenderer.enabled)
                continue;

            GameObject part = new($"MeshPart_{i}");
            part.hideFlags = HideFlags.DontSave;
            part.transform.SetPositionAndRotation(sourceFilter.transform.position, sourceFilter.transform.rotation);
            part.transform.localScale = sourceFilter.transform.lossyScale;
            part.transform.SetParent(ghostRoot.transform, worldPositionStays: true);

            MeshFilter ghostFilter = part.AddComponent<MeshFilter>();
            ghostFilter.sharedMesh = sourceFilter.sharedMesh;

            MeshRenderer ghostRenderer = part.AddComponent<MeshRenderer>();
            ghostRenderer.shadowCastingMode = ShadowCastingMode.Off;
            ghostRenderer.receiveShadows = false;
            ghostRenderer.lightProbeUsage = LightProbeUsage.Off;
            ghostRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;

            int subMeshCount = Mathf.Max(1, sourceFilter.sharedMesh.subMeshCount);
            Material[] mats = new Material[subMeshCount];
            for (int s = 0; s < subMeshCount; s++)
            {
                mats[s] = allowedMaterial;
            }
            ghostRenderer.sharedMaterials = mats;

            partCount++;
        }

        if (partCount == 0)
        {
            DestroyGhost();
        }
    }

    private static Material CreateTransparentGhostMaterial(string materialName, Color color)
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
        if (shader == null)
            shader = Shader.Find("Universal Render Pipeline/Lit");
        if (shader == null)
            shader = Shader.Find("Sprites/Default");
        if (shader == null)
            shader = Shader.Find("Standard");

        Material mat = new(shader)
        {
            name = materialName,
            hideFlags = HideFlags.DontSave
        };

        if (mat.HasProperty(SurfacePropId))
            mat.SetFloat(SurfacePropId, 1f);
        if (mat.HasProperty(BlendPropId))
            mat.SetFloat(BlendPropId, 0f);
        if (mat.HasProperty(SrcBlendPropId))
            mat.SetFloat(SrcBlendPropId, (float)BlendMode.SrcAlpha);
        if (mat.HasProperty(DstBlendPropId))
            mat.SetFloat(DstBlendPropId, (float)BlendMode.OneMinusSrcAlpha);
        if (mat.HasProperty(ZWritePropId))
            mat.SetFloat(ZWritePropId, 0f);

        mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        mat.SetOverrideTag("RenderType", "Transparent");
        mat.renderQueue = (int)RenderQueue.Transparent;

        if (mat.HasProperty(BaseColorPropId))
            mat.SetColor(BaseColorPropId, color);
        if (mat.HasProperty(ColorPropId))
            mat.SetColor(ColorPropId, color);

        return mat;
    }

    private void DestroyGhost()
    {
        cachedSourceObject = null;

        if (ghostRoot != null)
        {
            UnityEngine.Object.Destroy(ghostRoot);
            ghostRoot = null;
        }
    }
}
