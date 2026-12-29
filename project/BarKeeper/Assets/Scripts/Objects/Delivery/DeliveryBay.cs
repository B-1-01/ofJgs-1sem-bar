using System.Collections.Generic;
using UnityEngine;

public enum DeliveryBayType
{
    Packages,
    DirectProduct
}

// 3D grid delivery sub-zone inside a BoxCollider (fills floor first, then stacks upward in layers)
[RequireComponent(typeof(BoxCollider))]
public class DeliveryBay : MonoBehaviour
{
    private const float MinDimension = 0.05f;
    private const float SpawnClearanceY = 0.005f;

    [Header("Bay Filtering")]
    [SerializeField] private DeliveryBayType bayType = DeliveryBayType.Packages;
    [SerializeField] private ProductDefinition allowedProduct;
    [SerializeField] private List<ProductCategory> allowedCategories = new();

    [Header("3D Grid Layout")]
    [Min(0f)]
    [SerializeField] private float edgePadding = 0.05f;
    [Min(0f)]
    [SerializeField] private float itemSpacing = 0.04f;
    [Min(0f)]
    [SerializeField] private float verticalSpacing = 0.01f;
    [SerializeField] private LayerMask occupancyLayers = ~0;

    [Header("Visualization")]
    [SerializeField] private GameObject gizmoPreviewPrefab;
    [SerializeField] private bool alwaysShowGizmos = true;
    [SerializeField] private bool showSceneLabel = true;

    private static readonly Color PackageBayColor = new(0.25f, 0.8f, 1f, 0.25f);
    private static readonly Color DirectBayColor = new(1f, 0.72f, 0.2f, 0.25f);

    private BoxCollider bayCollider;

    public DeliveryBayType BayType => bayType;
    public ProductDefinition AllowedProduct => allowedProduct;
    public IReadOnlyList<ProductCategory> AllowedCategories => allowedCategories;

    public BoxCollider BayCollider
    {
        get
        {
            if (bayCollider == null)
                bayCollider = GetComponent<BoxCollider>();
            return bayCollider;
        }
    }

    public Vector3 FloorCenterWorld
    {
        get
        {
            BoxCollider box = BayCollider;
            if (box == null)
                return transform.position;

            Vector3 localBottomCenter = box.center - new Vector3(0f, box.size.y * 0.5f, 0f);
            return transform.TransformPoint(localBottomCenter);
        }
    }

    public Vector3 VolumeSizeWorld
    {
        get
        {
            BoxCollider box = BayCollider;
            if (box == null)
                return new Vector3(2f, 1.5f, 2f);

            Vector3 lossy = transform.lossyScale;
            return new Vector3(
                Mathf.Max(0.1f, Mathf.Abs(box.size.x * lossy.x)),
                Mathf.Max(0.1f, Mathf.Abs(box.size.y * lossy.y)),
                Mathf.Max(0.1f, Mathf.Abs(box.size.z * lossy.z)));
        }
    }

    private void Reset()
    {
        BoxCollider box = GetComponent<BoxCollider>();
        if (box != null)
        {
            box.size = new Vector3(2f, 1.5f, 2f);
            box.center = new Vector3(0f, 0.75f, 0f);
            box.isTrigger = true;
        }
    }

    private void Awake()
    {
        bayCollider = GetComponent<BoxCollider>();
        if (bayCollider != null)
            bayCollider.isTrigger = true;
    }

    private void OnValidate()
    {
        edgePadding = Mathf.Max(0f, edgePadding);
        itemSpacing = Mathf.Max(0f, itemSpacing);
        verticalSpacing = Mathf.Max(0f, verticalSpacing);

        BoxCollider box = GetComponent<BoxCollider>();
        if (box != null && !box.isTrigger)
            box.isTrigger = true;
    }

    // Matching priority: higher = more specific match, -1 = incompatible
    public int GetMatchPriority(ProductDefinition product, bool isPackage)
    {
        if (product == null)
            return -1;

        if (isPackage)
            return bayType == DeliveryBayType.Packages ? 10 : -1;

        if (bayType != DeliveryBayType.DirectProduct)
            return -1;

        if (allowedProduct != null)
            return allowedProduct == product ? 30 : -1;

        if (allowedCategories != null && allowedCategories.Count > 0)
            return allowedCategories.Contains(product.Category) ? 20 : -1;

        // Generic direct-product fallback bay
        return 5;
    }

    // Scans floor first (layer 0), then stacks upward layer by layer
    public bool TryFindFreeCell(GameObject prefab, out Vector3 worldPos, out Quaternion worldRot)
    {
        worldPos = FloorCenterWorld;
        worldRot = transform.rotation;

        if (prefab == null)
            return false;

        Physics.SyncTransforms();

        MeasurePrefabBounds(prefab, out Vector3 itemSize, out float bottomOffset);
        ComputeGridCounts(itemSize, out int cols, out int rows, out int layers);

        if (cols <= 0 || rows <= 0 || layers <= 0)
            return false;

        Vector3 checkHalfExtents = new(
            Mathf.Max(0.02f, itemSize.x * 0.44f),
            Mathf.Max(0.02f, itemSize.y * 0.44f),
            Mathf.Max(0.02f, itemSize.z * 0.44f));

        for (int layer = 0; layer < layers; layer++)
        {
            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < cols; col++)
                {
                    Vector3 cellFloorPos = CalculateCellFloorPosition(col, row, layer, cols, rows, itemSize);
                    Vector3 cellCenter = cellFloorPos + transform.up * (itemSize.y * 0.5f);

                    if (IsSpaceOccupied(cellCenter, checkHalfExtents))
                        continue;

                    // Do not spawn floating in mid-air if the box underneath was removed
                    if (layer > 0)
                    {
                        Vector3 belowFloorPos = CalculateCellFloorPosition(col, row, layer - 1, cols, rows, itemSize);
                        Vector3 belowCenter = belowFloorPos + transform.up * (itemSize.y * 0.5f);
                        if (!IsSpaceOccupied(belowCenter, checkHalfExtents))
                            continue;
                    }

                    worldPos = cellFloorPos + transform.up * (bottomOffset + SpawnClearanceY);
                    worldRot = transform.rotation;
                    return true;
                }
            }
        }

        return false;
    }

    private bool IsSpaceOccupied(Vector3 center, Vector3 halfExtents)
    {
        Collider[] hits = Physics.OverlapBox(
            center,
            halfExtents,
            transform.rotation,
            occupancyLayers,
            QueryTriggerInteraction.Ignore);

        return hits != null && hits.Length > 0;
    }

    public void ComputeGridCounts(Vector3 itemSize, out int cols, out int rows, out int layers)
    {
        Vector3 volume = VolumeSizeWorld;
        float usableW = Mathf.Max(MinDimension, volume.x - edgePadding * 2f);
        float usableD = Mathf.Max(MinDimension, volume.z - edgePadding * 2f);
        float usableH = Mathf.Max(MinDimension, volume.y);

        float sizeX = Mathf.Max(MinDimension, itemSize.x);
        float sizeY = Mathf.Max(MinDimension, itemSize.y);
        float sizeZ = Mathf.Max(MinDimension, itemSize.z);

        cols = Mathf.Max(1, Mathf.FloorToInt((usableW + itemSpacing) / (sizeX + itemSpacing)));
        rows = Mathf.Max(1, Mathf.FloorToInt((usableD + itemSpacing) / (sizeZ + itemSpacing)));
        layers = Mathf.Max(1, Mathf.FloorToInt((usableH + verticalSpacing) / (sizeY + verticalSpacing)));
    }

    public Vector3 CalculateCellFloorPosition(int col, int row, int layer, int cols, int rows, Vector3 itemSize)
    {
        Vector3 origin = FloorCenterWorld;
        Vector3 volume = VolumeSizeWorld;

        float usableW = Mathf.Max(MinDimension, volume.x - edgePadding * 2f);
        float usableD = Mathf.Max(MinDimension, volume.z - edgePadding * 2f);

        float sizeX = Mathf.Max(MinDimension, itemSize.x);
        float sizeY = Mathf.Max(MinDimension, itemSize.y);
        float sizeZ = Mathf.Max(MinDimension, itemSize.z);

        float stepX = sizeX + itemSpacing;
        float stepZ = sizeZ + itemSpacing;
        float stepY = sizeY + verticalSpacing;

        float availW = Mathf.Max(0f, usableW - sizeX);
        float availD = Mathf.Max(0f, usableD - sizeZ);

        float effStepX = cols > 1 ? Mathf.Min(stepX, availW / (cols - 1)) : 0f;
        float effStepZ = rows > 1 ? Mathf.Min(stepZ, availD / (rows - 1)) : 0f;

        // Back-to-front (-forward to +forward) and left-to-right (+right to -right)
        float localX = cols <= 1 ? 0f : (availW * 0.5f) - col * effStepX;
        float localZ = rows <= 1 ? 0f : (-availD * 0.5f) + row * effStepZ;
        float localY = layer * stepY;

        return origin + transform.right * localX + transform.forward * localZ + transform.up * localY;
    }

    public static void MeasurePrefabBounds(GameObject prefab, out Vector3 size, out float bottomOffset)
    {
        size = new Vector3(0.45f, 0.35f, 0.45f);
        bottomOffset = size.y * 0.5f;

        if (prefab == null)
            return;

        Transform root = prefab.transform;
        Vector3 rootScale = new(
            Mathf.Abs(root.localScale.x),
            Mathf.Abs(root.localScale.y),
            Mathf.Abs(root.localScale.z));

        bool hasBounds = false;
        Bounds combined = default;

        MeshFilter[] filters = prefab.GetComponentsInChildren<MeshFilter>(false);
        for (int i = 0; i < filters.Length; i++)
        {
            MeshFilter mf = filters[i];
            if (mf == null || mf.sharedMesh == null)
                continue;

            // Skip World Space UI canvas meshes if any
            if (mf.GetComponentInParent<Canvas>() != null)
                continue;

            Bounds meshBounds = mf.sharedMesh.bounds;
            Matrix4x4 localToRoot = root.worldToLocalMatrix * mf.transform.localToWorldMatrix;

            Vector3 min = meshBounds.min;
            Vector3 max = meshBounds.max;

            for (int x = 0; x < 2; x++)
            {
                for (int y = 0; y < 2; y++)
                {
                    for (int z = 0; z < 2; z++)
                    {
                        Vector3 corner = new(
                            x == 0 ? min.x : max.x,
                            y == 0 ? min.y : max.y,
                            z == 0 ? min.z : max.z);

                        Vector3 rootLocal = localToRoot.MultiplyPoint3x4(corner);
                        Vector3 scaled = Vector3.Scale(rootLocal, rootScale);

                        if (!hasBounds)
                        {
                            combined = new Bounds(scaled, Vector3.zero);
                            hasBounds = true;
                        }
                        else
                        {
                            combined.Encapsulate(scaled);
                        }
                    }
                }
            }
        }

        if (hasBounds)
        {
            size = new Vector3(
                Mathf.Max(MinDimension, combined.size.x),
                Mathf.Max(MinDimension, combined.size.y),
                Mathf.Max(MinDimension, combined.size.z));
            bottomOffset = Mathf.Max(0f, -combined.min.y);
            return;
        }

        BoxCollider box = prefab.GetComponent<BoxCollider>();
        if (box != null)
        {
            size = new Vector3(
                Mathf.Max(MinDimension, Mathf.Abs(box.size.x * rootScale.x)),
                Mathf.Max(MinDimension, Mathf.Abs(box.size.y * rootScale.y)),
                Mathf.Max(MinDimension, Mathf.Abs(box.size.z * rootScale.z)));
            bottomOffset = Mathf.Max(0f, -(box.center.y - box.size.y * 0.5f) * rootScale.y);
        }
    }

    // Gizmos

    private void OnDrawGizmos()
    {
        if (!alwaysShowGizmos)
            return;

        DrawBayGizmos(isSelected: false);
    }

    private void OnDrawGizmosSelected()
    {
        DrawBayGizmos(isSelected: true);
    }

    private void DrawBayGizmos(bool isSelected)
    {
        Vector3 floorOrigin = FloorCenterWorld;
        Vector3 volume = VolumeSizeWorld;

        Color baseColor = bayType == DeliveryBayType.Packages ? PackageBayColor : DirectBayColor;
        Color fillColor = new(baseColor.r, baseColor.g, baseColor.b, isSelected ? baseColor.a : baseColor.a * 0.45f);
        Color wireColor = new(baseColor.r, baseColor.g, baseColor.b, isSelected ? 1f : 0.65f);

        Matrix4x4 oldMatrix = Gizmos.matrix;
        Vector3 volumeCenter = floorOrigin + transform.up * (volume.y * 0.5f);

        // Outer 3D delivery volume
        Gizmos.matrix = Matrix4x4.TRS(volumeCenter, transform.rotation, Vector3.one);
        Gizmos.color = wireColor;
        Gizmos.DrawWireCube(Vector3.zero, volume);

        // Floor pad
        Gizmos.matrix = Matrix4x4.TRS(floorOrigin, transform.rotation, Vector3.one);
        Gizmos.color = fillColor;
        Gizmos.DrawCube(Vector3.zero, new Vector3(volume.x, 0.01f, volume.z));
        Gizmos.matrix = oldMatrix;

        // Forward arrow
        Vector3 arrowStart = floorOrigin + transform.up * 0.02f;
        float arrowLen = Mathf.Min(0.35f, volume.z * 0.4f);
        Vector3 arrowTip = arrowStart + transform.forward * arrowLen;
        Gizmos.color = wireColor;
        Gizmos.DrawLine(arrowStart, arrowTip);
        Gizmos.DrawLine(arrowTip, arrowTip - transform.forward * 0.07f + transform.right * 0.05f);
        Gizmos.DrawLine(arrowTip, arrowTip - transform.forward * 0.07f - transform.right * 0.05f);

        // Draw 3D grid cells using gizmoPreviewPrefab (or default size)
        GameObject previewSource = gizmoPreviewPrefab != null
            ? gizmoPreviewPrefab
            : (allowedProduct != null ? allowedProduct.ItemPrefab : null);

        MeasurePrefabBounds(previewSource, out Vector3 itemSize, out _);
        ComputeGridCounts(itemSize, out int cols, out int rows, out int layers);

        if (isSelected)
        {
            Gizmos.color = new Color(wireColor.r, wireColor.g, wireColor.b, 0.45f);
            for (int l = 0; l < layers; l++)
            {
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        Vector3 cellFloor = CalculateCellFloorPosition(c, r, l, cols, rows, itemSize);
                        Vector3 cellCenter = cellFloor + transform.up * (itemSize.y * 0.5f);
                        Gizmos.matrix = Matrix4x4.TRS(cellCenter, transform.rotation, Vector3.one);
                        Gizmos.DrawWireCube(Vector3.zero, itemSize * 0.96f);
                    }
                }
            }
            Gizmos.matrix = oldMatrix;
        }

#if UNITY_EDITOR
        if (showSceneLabel && (isSelected || Application.isPlaying))
        {
            string kindLabel = bayType == DeliveryBayType.Packages
                ? "Packages"
                : (allowedProduct != null
                    ? allowedProduct.DisplayName
                    : (allowedCategories.Count > 0 ? string.Join("/", allowedCategories) : "Direct Items"));

            int totalCap = cols * rows * layers;
            string label = $"{kindLabel} Bay ({cols}x{rows}x{layers} = {totalCap})";
            UnityEditor.Handles.Label(floorOrigin + transform.up * (volume.y + 0.12f), label);
        }
#endif
    }
}
