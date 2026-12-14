using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Represents one storage section on an immovable shelf.
/// Calculates capacity from the first stored item's ProductDefinition.MaxShelfQuantity
/// multiplied by quantityMultiplier and clamped by physical fit on the ground zone.
/// Locks to the first stored product type and unlocks when empty.
/// </summary>
public class ShelfSection : NetworkBehaviour
{
    private const float MinFootprintDimension = 0.02f;

    [Header("Ground Zone (Auto-Organization)")]
    [SerializeField] private Transform placementSurface;
    [SerializeField] private Vector2 surfaceSize = new(1.2f, 0.4f);
    [Min(0f)][SerializeField] private float edgePadding = 0.08f;
    [Min(0f)][SerializeField] private float itemSpacing = 0.02f;
    [SerializeField] private bool alignRotationToSurface = true;

    [Header("Capacity")]
    [Min(0.1f)][SerializeField] private float quantityMultiplier = 1f;
    [Min(1)][SerializeField] private int boxCapacity = 1;

    [Header("Live Readouts (Inspector Debug)")]
    [SerializeField] private string debugAssignedProductId;
    [SerializeField] private bool debugStoresBoxes;
    [SerializeField] private int debugStoredCount;
    [SerializeField] private int debugActiveCapacity;
    [SerializeField] private Vector2 debugItemFootprint;

    [Header("Visualization")]
    [SerializeField] private bool alwaysShowGizmos = true;
    [SerializeField] private bool showSceneLabel = true;

    private static readonly Color EmptyColor = new(0.2f, 0.9f, 0.4f, 0.35f);
    private static readonly Color OccupiedColor = new(0.2f, 0.7f, 1f, 0.4f);
    private static readonly Color FullColor = new(1f, 0.45f, 0.2f, 0.45f);

    // Synchronized server-authoritative state.
    private readonly NetworkVariable<FixedString64Bytes> assignedProductId = new(
        default,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<bool> storesBoxes = new(
        false,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<int> activeCapacity = new(
        0,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<Vector2> storedItemFootprint = new(
        Vector2.zero,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkList<NetworkObjectReference> storedItems = new();

    // Server-only slot array keeping each item pinned to its slot index until removed.
    private readonly List<PickupItem> slotOccupants = new();

    public Transform PlacementSurface => placementSurface != null ? placementSurface : transform;
    public Vector2 SurfaceSize => surfaceSize;
    public float QuantityMultiplier => quantityMultiplier;
    public int BoxCapacity => boxCapacity;

    public string AssignedProductId => assignedProductId.Value.ToString();
    public bool StoresBoxes => storesBoxes.Value;
    public int ActiveCapacity => activeCapacity.Value;
    public Vector2 StoredItemFootprint => storedItemFootprint.Value;
    public int StoredCount => storedItems.Count;
    public bool IsEmpty => storedItems.Count == 0;
    public bool IsFull => !IsEmpty && activeCapacity.Value > 0 && storedItems.Count >= activeCapacity.Value;

    /// <summary>
    /// Fired on Host and Clients whenever the section's stored items or assigned product change.
    /// </summary>
    public event Action<ShelfSection> ContentsChanged;

    private void OnValidate()
    {
        surfaceSize.x = Mathf.Max(0.05f, surfaceSize.x);
        surfaceSize.y = Mathf.Max(0.05f, surfaceSize.y);
        edgePadding = Mathf.Max(0f, edgePadding);
        itemSpacing = Mathf.Max(0f, itemSpacing);
        quantityMultiplier = Mathf.Max(0.1f, quantityMultiplier);
        boxCapacity = Mathf.Max(1, boxCapacity);
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        if (IsServer)
        {
            ClearServerState();
        }

        assignedProductId.OnValueChanged += HandleAssignedProductChanged;
        storesBoxes.OnValueChanged += HandleStoresBoxesChanged;
        activeCapacity.OnValueChanged += HandleActiveCapacityChanged;
        storedItemFootprint.OnValueChanged += HandleFootprintChanged;
        storedItems.OnListChanged += HandleStoredItemsChanged;

        UpdateDebugReadouts();
    }

    public override void OnNetworkDespawn()
    {
        assignedProductId.OnValueChanged -= HandleAssignedProductChanged;
        storesBoxes.OnValueChanged -= HandleStoresBoxesChanged;
        activeCapacity.OnValueChanged -= HandleActiveCapacityChanged;
        storedItemFootprint.OnValueChanged -= HandleFootprintChanged;
        storedItems.OnListChanged -= HandleStoredItemsChanged;

        if (IsServer)
        {
            UnsubscribeAllOccupants();
            slotOccupants.Clear();
        }

        base.OnNetworkDespawn();
    }

    /// <summary>
    /// Calculates the target capacity for a product using ProductDefinition.MaxShelfQuantity * quantityMultiplier (floored).
    /// Returns 0 if the product is not allowed on this section in the requested mode.
    /// </summary>
    public int GetCapacityForProduct(ProductDefinition product, bool isBox)
    {
        if (product == null)
            return 0;

        if (isBox)
            return Mathf.Max(0, Mathf.FloorToInt(boxCapacity * quantityMultiplier));

        if (!product.AllowOnShelf)
            return 0;

        return Mathf.Max(0, Mathf.FloorToInt(product.MaxShelfQuantity * quantityMultiplier));
    }

    /// <summary>
    /// Checks whether this section can currently accept a product.
    /// </summary>
    public bool CanAcceptProduct(ProductDefinition product, bool isBox)
    {
        if (product == null || !TryCreateProductKey(product.ProductId, out FixedString64Bytes productKey))
            return false;

        int capacityForProduct = GetCapacityForProduct(product, isBox);
        if (capacityForProduct <= 0)
            return false;

        if (IsEmpty)
            return true;

        if (storesBoxes.Value != isBox)
            return false;

        if (!assignedProductId.Value.Equals(productKey))
            return false;

        int currentMax = activeCapacity.Value > 0 ? activeCapacity.Value : capacityForProduct;
        return StoredCount < currentMax;
    }

    /// <summary>
    /// Checks whether this section can currently accept the given PickupItem.
    /// </summary>
    public bool CanAcceptItem(PickupItem item)
    {
        if (item == null || !item.IsSpawned)
            return false;

        if (item is not IProductItem productItem)
            return false;

        if (IsItemStoredHere(item))
            return false;

        return CanAcceptProduct(productItem.ProductDefinition, productItem.IsBox);
    }

    /// <summary>
    /// Computes the world position and rotation where the given item would be placed next.
    /// Safe to call on both Server and Clients (ready for placement ghost previews).
    /// </summary>
    public bool TryGetNextSlotPose(PickupItem item, out Vector3 worldPosition, out Quaternion worldRotation)
    {
        worldPosition = Vector3.zero;
        worldRotation = PlacementSurface.rotation;

        if (!CanAcceptItem(item))
            return false;

        IProductItem productItem = (IProductItem)item;
        ProductDefinition product = productItem.ProductDefinition;
        bool isBox = productItem.IsBox;

        Vector2 footprint;
        int totalSlots;
        int slotIndex;

        if (IsEmpty)
        {
            footprint = MeasureItemFootprint(item);
            int targetCapacity = GetCapacityForProduct(product, isBox);
            totalSlots = CalculateEffectiveCapacity(targetCapacity, footprint);
            slotIndex = 0;
        }
        else
        {
            footprint = storedItemFootprint.Value;
            totalSlots = Mathf.Max(1, activeCapacity.Value);
            slotIndex = IsServer ? FindFirstFreeSlot() : FindFirstFreeSlotClient(totalSlots, footprint);
        }

        if (totalSlots <= 0 || slotIndex < 0)
            return false;

        worldRotation = alignRotationToSurface
            ? PlacementSurface.rotation
            : item.transform.rotation;

        Vector3 surfacePos = CalculateSlotWorldPosition(slotIndex, totalSlots, footprint);
        float bottomOffset = EstimateBottomOffset(item);
        worldPosition = surfacePos + PlacementSurface.up * bottomOffset;
        return true;
    }

    /// <summary>
    /// Attempts to store a PickupItem in the first available auto-organized slot on the server.
    /// Locks the section to the item's product type and size layout if it was empty.
    /// </summary>
    public bool ServerTryStoreItem(PickupItem item)
    {
        if (!IsServer || !IsSpawned || item == null || !item.IsSpawned)
            return false;

        CleanupStaleOccupants();

        if (!CanAcceptItem(item))
            return false;

        IProductItem productItem = (IProductItem)item;
        ProductDefinition product = productItem.ProductDefinition;
        bool isBox = productItem.IsBox;

        if (!TryCreateProductKey(product.ProductId, out FixedString64Bytes productKey))
            return false;

        int targetCapacity = GetCapacityForProduct(product, isBox);
        if (targetCapacity <= 0)
            return false;

        Quaternion targetRot = alignRotationToSurface
            ? PlacementSurface.rotation
            : item.transform.rotation;

        // Detach from any previous shelf section before storing here.
        if (item.CurrentShelfSection != null && item.CurrentShelfSection != this)
        {
            item.ServerSetShelfSection(null);
        }

        // Release from holder and align rotation first so colliders are enabled for exact bounds measurement.
        item.ServerPlaceAt(PlacementSurface.position, targetRot, makeKinematic: true);
        Physics.SyncTransforms();

        if (IsEmpty)
        {
            Vector2 measuredFootprint = MeasureItemFootprint(item);
            int effectiveCapacity = CalculateEffectiveCapacity(targetCapacity, measuredFootprint);
            if (effectiveCapacity <= 0)
                return false;

            assignedProductId.Value = productKey;
            storesBoxes.Value = isBox;
            storedItemFootprint.Value = measuredFootprint;
            activeCapacity.Value = effectiveCapacity;
            EnsureSlotListSize(effectiveCapacity);
        }

        int slotIndex = FindFirstFreeSlot();
        if (slotIndex < 0)
            return false;

        int totalSlots = Mathf.Max(1, activeCapacity.Value);
        Vector2 footprint = storedItemFootprint.Value;
        Vector3 surfacePos = CalculateSlotWorldPosition(slotIndex, totalSlots, footprint);

        item.ServerPlaceAt(surfacePos, targetRot, makeKinematic: true);

        // Adjust vertically so the bottom of the item sits flush on top of the shelf ground zone.
        Vector3 flushPos = AdjustPositionFlushOnSurface(item, surfacePos);
        if ((flushPos - surfacePos).sqrMagnitude > 0.000001f)
        {
            item.ServerPlaceAt(flushPos, targetRot, makeKinematic: true);
        }

        slotOccupants[slotIndex] = item;
        storedItems.Add(new NetworkObjectReference(item.NetworkObject));
        item.ServerSetShelfSection(this);
        SubscribeToItem(item);

        Debug.Log(
            $"[ShelfSection] Stored '{product.DisplayName}' (Box: {isBox}) on '{name}' " +
            $"at slot {slotIndex + 1}/{totalSlots} | Assigned: {assignedProductId.Value} ({StoredCount}/{totalSlots})",
            this);

        return true;
    }

    /// <summary>
    /// Removes a specific stored item from this section on the server.
    /// Unlocks the section if it becomes empty.
    /// </summary>
    public bool ServerTryRemoveItem(PickupItem item)
    {
        if (!IsServer || !IsSpawned || item == null)
            return false;

        int slotIndex = slotOccupants.IndexOf(item);
        if (slotIndex < 0)
            return false;

        RemoveFromSlot(slotIndex, item);
        return true;
    }

    /// <summary>
    /// Removes and returns the last occupied item from this section on the server.
    /// Returns null if the section is empty.
    /// </summary>
    public PickupItem ServerRemoveLastItem()
    {
        if (!IsServer || !IsSpawned)
            return null;

        CleanupStaleOccupants();

        for (int i = slotOccupants.Count - 1; i >= 0; i--)
        {
            PickupItem item = slotOccupants[i];
            if (item != null && item.IsSpawned)
            {
                RemoveFromSlot(i, item);
                return item;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the last occupied PickupItem without removing it, or null if empty.
    /// </summary>
    public PickupItem PeekLastItem()
    {
        for (int i = storedItems.Count - 1; i >= 0; i--)
        {
            if (storedItems[i].TryGet(out NetworkObject netObj) &&
                netObj.TryGetComponent(out PickupItem item))
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>
    /// Calculates the world position on the ground zone for a given slot index,
    /// packed cleanly using the item's measured footprint and itemSpacing.
    /// </summary>
    public Vector3 CalculateSlotWorldPosition(int slotIndex, int totalSlots, Vector2 itemFootprint)
    {
        Transform surface = PlacementSurface;
        totalSlots = Mathf.Max(1, totalSlots);
        slotIndex = Mathf.Clamp(slotIndex, 0, totalSlots - 1);

        if (totalSlots == 1)
            return surface.position;

        GetUsableDimensions(out float usableWidth, out float usableDepth);

        float stepX = Mathf.Max(MinFootprintDimension, itemFootprint.x) + itemSpacing;
        float stepZ = Mathf.Max(MinFootprintDimension, itemFootprint.y) + itemSpacing;

        int maxFitCols = Mathf.Max(1, Mathf.FloorToInt((usableWidth + itemSpacing) / stepX));
        int cols = Mathf.Min(totalSlots, maxFitCols);
        int rows = Mathf.CeilToInt((float)totalSlots / cols);

        int col = slotIndex % cols;
        int row = slotIndex / cols;

        int itemsInThisRow = row == rows - 1
            ? totalSlots - row * cols
            : cols;

        // If the requested count slightly exceeds width/depth in a tight space, shrink step to fit inside the board.
        float effectiveStepX = itemsInThisRow > 1
            ? Mathf.Min(stepX, usableWidth / (itemsInThisRow - 1))
            : 0f;

        float effectiveStepZ = rows > 1
            ? Mathf.Min(stepZ, usableDepth / (rows - 1))
            : 0f;

        float rowWidth = (itemsInThisRow - 1) * effectiveStepX;
        float blockDepth = (rows - 1) * effectiveStepZ;

        float localX = itemsInThisRow <= 1
            ? 0f
            : -rowWidth * 0.5f + col * effectiveStepX;

        // Pack front-to-back along +forward (row 0 nearest front, subsequent rows behind).
        float localZ = rows <= 1
            ? 0f
            : blockDepth * 0.5f - row * effectiveStepZ;

        return surface.position + surface.right * localX + surface.forward * localZ;
    }

    private void GetUsableDimensions(out float usableWidth, out float usableDepth)
    {
        usableWidth = Mathf.Max(0.01f, surfaceSize.x - edgePadding * 2f);
        usableDepth = Mathf.Max(0.01f, surfaceSize.y - edgePadding * 2f);
    }

    private int CalculateEffectiveCapacity(int targetCapacity, Vector2 itemFootprint)
    {
        if (targetCapacity <= 0)
            return 0;

        if (targetCapacity == 1)
            return 1;

        GetUsableDimensions(out float usableWidth, out float usableDepth);

        float stepX = Mathf.Max(MinFootprintDimension, itemFootprint.x) + itemSpacing;
        float stepZ = Mathf.Max(MinFootprintDimension, itemFootprint.y) + itemSpacing;

        int fitCols = Mathf.Max(1, Mathf.FloorToInt((usableWidth + itemSpacing) / stepX));
        int fitRows = Mathf.Max(1, Mathf.FloorToInt((usableDepth + itemSpacing) / stepZ));
        int physicalMax = fitCols * fitRows;

        return Mathf.Min(targetCapacity, physicalMax);
    }

    private Vector2 MeasureItemFootprint(PickupItem item)
    {
        if (!TryGetCombinedBounds(item, out Bounds bounds))
            return new Vector2(0.12f, 0.12f);

        Transform surface = PlacementSurface;
        float spanX = GetBoundsSpanAlongAxis(bounds, surface.right);
        float spanZ = GetBoundsSpanAlongAxis(bounds, surface.forward);

        return new Vector2(
            Mathf.Max(MinFootprintDimension, spanX),
            Mathf.Max(MinFootprintDimension, spanZ));
    }

    private float EstimateBottomOffset(PickupItem item)
    {
        if (!TryGetCombinedBounds(item, out Bounds bounds))
            return 0f;

        Vector3 up = PlacementSurface.up;
        float centerProj = Vector3.Dot(item.transform.position, up);
        float minProj = GetBoundsMinProjection(bounds, up);
        return Mathf.Max(0f, centerProj - minProj);
    }

    private Vector3 AdjustPositionFlushOnSurface(PickupItem item, Vector3 surfaceWorldPos)
    {
        Physics.SyncTransforms();

        if (!TryGetCombinedBounds(item, out Bounds bounds))
            return surfaceWorldPos;

        Vector3 up = PlacementSurface.up;
        float lowestProjection = GetBoundsMinProjection(bounds, up);
        float surfaceProjection = Vector3.Dot(surfaceWorldPos, up);
        float lift = surfaceProjection - lowestProjection;

        return surfaceWorldPos + up * lift;
    }

    private static bool TryGetCombinedBounds(PickupItem item, out Bounds combinedBounds)
    {
        combinedBounds = default;
        bool hasBounds = false;

        Collider[] colliders = item.GetComponentsInChildren<Collider>(false);
        for (int i = 0; i < colliders.Length; i++)
        {
            Collider col = colliders[i];
            if (col == null || !col.enabled || col.isTrigger)
                continue;

            if (!hasBounds)
            {
                combinedBounds = col.bounds;
                hasBounds = true;
            }
            else
            {
                combinedBounds.Encapsulate(col.bounds);
            }
        }

        if (hasBounds)
            return true;

        Renderer[] renderers = item.GetComponentsInChildren<Renderer>(false);
        for (int i = 0; i < renderers.Length; i++)
        {
            Renderer r = renderers[i];
            if (r == null || !r.enabled)
                continue;

            if (!hasBounds)
            {
                combinedBounds = r.bounds;
                hasBounds = true;
            }
            else
            {
                combinedBounds.Encapsulate(r.bounds);
            }
        }

        return hasBounds;
    }

    private static float GetBoundsSpanAlongAxis(Bounds bounds, Vector3 axis)
    {
        Vector3 extents = bounds.extents;
        float halfSpan =
            Mathf.Abs(axis.x) * extents.x +
            Mathf.Abs(axis.y) * extents.y +
            Mathf.Abs(axis.z) * extents.z;

        return halfSpan * 2f;
    }

    private static float GetBoundsMinProjection(Bounds bounds, Vector3 axis)
    {
        Vector3 center = bounds.center;
        Vector3 extents = bounds.extents;
        float centerProj = Vector3.Dot(center, axis);
        float extentProj =
            Mathf.Abs(axis.x) * extents.x +
            Mathf.Abs(axis.y) * extents.y +
            Mathf.Abs(axis.z) * extents.z;

        return centerProj - extentProj;
    }

    private int FindFirstFreeSlotClient(int totalSlots, Vector2 footprint)
    {
        float thresholdSqr = Mathf.Pow(Mathf.Min(footprint.x, footprint.y) * 0.45f, 2f);
        thresholdSqr = Mathf.Max(thresholdSqr, 0.0004f);

        for (int slot = 0; slot < totalSlots; slot++)
        {
            Vector3 slotPos = CalculateSlotWorldPosition(slot, totalSlots, footprint);
            bool occupied = false;

            for (int i = 0; i < storedItems.Count; i++)
            {
                if (!storedItems[i].TryGet(out NetworkObject netObj))
                    continue;

                Vector3 delta = netObj.transform.position - slotPos;
                delta -= Vector3.Project(delta, PlacementSurface.up);

                if (delta.sqrMagnitude <= thresholdSqr)
                {
                    occupied = true;
                    break;
                }
            }

            if (!occupied)
                return slot;
        }

        return -1;
    }

    private bool IsItemStoredHere(PickupItem item)
    {
        if (item == null || !item.IsSpawned)
            return false;

        ulong targetId = item.NetworkObjectId;
        for (int i = 0; i < storedItems.Count; i++)
        {
            if (storedItems[i].NetworkObjectId == targetId)
                return true;
        }

        return false;
    }

    private void EnsureSlotListSize(int targetSize)
    {
        slotOccupants.Clear();
        for (int i = 0; i < targetSize; i++)
        {
            slotOccupants.Add(null);
        }
    }

    private int FindFirstFreeSlot()
    {
        for (int i = 0; i < slotOccupants.Count; i++)
        {
            if (slotOccupants[i] == null)
                return i;
        }

        return -1;
    }

    private void RemoveFromSlot(int slotIndex, PickupItem item)
    {
        if (slotIndex >= 0 && slotIndex < slotOccupants.Count)
            slotOccupants[slotIndex] = null;

        if (item != null)
        {
            UnsubscribeFromItem(item);
            RemoveFromNetworkList(item.NetworkObjectId);

            if (item.CurrentShelfSection == this)
                item.ServerSetShelfSection(null);
        }

        if (storedItems.Count == 0)
        {
            ClearServerState();
            Debug.Log($"[ShelfSection] '{name}' is now empty and accepts any allowed product again.", this);
        }
    }

    private void RemoveFromNetworkList(ulong networkObjectId)
    {
        for (int i = storedItems.Count - 1; i >= 0; i--)
        {
            if (storedItems[i].NetworkObjectId == networkObjectId)
            {
                storedItems.RemoveAt(i);
                return;
            }
        }
    }

    private void CleanupStaleOccupants()
    {
        if (!IsServer)
            return;

        bool removedAny = false;

        for (int i = 0; i < slotOccupants.Count; i++)
        {
            PickupItem occupant = slotOccupants[i];
            if (occupant != null && (!occupant.IsSpawned || occupant.IsHeld))
            {
                UnsubscribeFromItem(occupant);
                if (occupant.NetworkObject != null)
                    RemoveFromNetworkList(occupant.NetworkObjectId);
                slotOccupants[i] = null;
                removedAny = true;
            }
        }

        for (int i = storedItems.Count - 1; i >= 0; i--)
        {
            if (!storedItems[i].TryGet(out NetworkObject netObj) || !netObj.IsSpawned)
            {
                storedItems.RemoveAt(i);
                removedAny = true;
            }
        }

        if (removedAny && storedItems.Count == 0)
        {
            ClearServerState();
        }
    }

    private void ClearServerState()
    {
        UnsubscribeAllOccupants();
        slotOccupants.Clear();
        storedItems.Clear();
        assignedProductId.Value = default;
        storesBoxes.Value = false;
        activeCapacity.Value = 0;
        storedItemFootprint.Value = Vector2.zero;
    }

    private void SubscribeToItem(PickupItem item)
    {
        if (item == null)
            return;

        item.HolderChanged += HandleStoredItemHolderChanged;
        item.Despawning += HandleStoredItemDespawning;
    }

    private void UnsubscribeFromItem(PickupItem item)
    {
        if (item == null)
            return;

        item.HolderChanged -= HandleStoredItemHolderChanged;
        item.Despawning -= HandleStoredItemDespawning;
    }

    private void UnsubscribeAllOccupants()
    {
        for (int i = 0; i < slotOccupants.Count; i++)
        {
            if (slotOccupants[i] != null)
                UnsubscribeFromItem(slotOccupants[i]);
        }
    }

    private void HandleStoredItemHolderChanged(PickupItem item, ulong previousHolder, ulong newHolder)
    {
        if (!IsServer || !IsSpawned || item == null)
            return;

        // If a player picks this item directly off the shelf, free its slot immediately.
        if (item.IsHeld)
        {
            ServerTryRemoveItem(item);
        }
    }

    private void HandleStoredItemDespawning(PickupItem item)
    {
        if (!IsServer || !IsSpawned || item == null)
            return;

        ServerTryRemoveItem(item);
    }

    private void HandleAssignedProductChanged(FixedString64Bytes previous, FixedString64Bytes current)
    {
        UpdateDebugReadouts();
        ContentsChanged?.Invoke(this);
    }

    private void HandleStoresBoxesChanged(bool previous, bool current)
    {
        UpdateDebugReadouts();
        ContentsChanged?.Invoke(this);
    }

    private void HandleActiveCapacityChanged(int previous, int current)
    {
        UpdateDebugReadouts();
        ContentsChanged?.Invoke(this);
    }

    private void HandleFootprintChanged(Vector2 previous, Vector2 current)
    {
        UpdateDebugReadouts();
        ContentsChanged?.Invoke(this);
    }

    private void HandleStoredItemsChanged(NetworkListEvent<NetworkObjectReference> changeEvent)
    {
        UpdateDebugReadouts();
        ContentsChanged?.Invoke(this);
    }

    private void UpdateDebugReadouts()
    {
        debugAssignedProductId = AssignedProductId;
        debugStoresBoxes = storesBoxes.Value;
        debugStoredCount = storedItems.Count;
        debugActiveCapacity = activeCapacity.Value;
        debugItemFootprint = storedItemFootprint.Value;
    }

    private Color GetCurrentStateColor()
    {
        if (!Application.isPlaying || IsEmpty)
            return EmptyColor;

        return IsFull ? FullColor : OccupiedColor;
    }

    private static bool TryCreateProductKey(string productId, out FixedString64Bytes key)
    {
        key = default;

        if (string.IsNullOrWhiteSpace(productId))
            return false;

        string trimmed = productId.Trim();
        if (Encoding.UTF8.GetByteCount(trimmed) > FixedString64Bytes.UTF8MaxLengthInBytes)
            return false;

        key = new FixedString64Bytes(trimmed);
        return true;
    }

    private void OnDrawGizmos()
    {
        if (!alwaysShowGizmos)
            return;

        DrawSectionGizmos(isSelected: false);
    }

    private void OnDrawGizmosSelected()
    {
        DrawSectionGizmos(isSelected: true);
    }

    private void DrawSectionGizmos(bool isSelected)
    {
        Transform surface = PlacementSurface;
        if (surface == null)
            return;

        Color stateColor = GetCurrentStateColor();
        Color fillColor = new(stateColor.r, stateColor.g, stateColor.b, isSelected ? stateColor.a : stateColor.a * 0.45f);
        Color wireColor = new(stateColor.r, stateColor.g, stateColor.b, isSelected ? 1f : 0.7f);

        // Draw outer ground zone and inner padded placement area.
        Matrix4x4 oldMatrix = Gizmos.matrix;
        Gizmos.matrix = Matrix4x4.TRS(surface.position, surface.rotation, Vector3.one);

        Gizmos.color = fillColor;
        Gizmos.DrawCube(Vector3.zero, new Vector3(surfaceSize.x, 0.01f, surfaceSize.y));

        Gizmos.color = wireColor;
        Gizmos.DrawWireCube(Vector3.zero, new Vector3(surfaceSize.x, 0.01f, surfaceSize.y));

        if (isSelected && edgePadding > 0.001f)
        {
            GetUsableDimensions(out float usableWidth, out float usableDepth);
            Gizmos.color = new Color(1f, 1f, 1f, 0.65f);
            Gizmos.DrawWireCube(new Vector3(0f, 0.006f, 0f), new Vector3(usableWidth, 0.005f, usableDepth));
        }

        Gizmos.matrix = oldMatrix;

        // Draw forward direction arrow so item facing is clear.
        Vector3 arrowStart = surface.position + surface.up * 0.015f;
        float arrowLength = Mathf.Min(0.25f, surfaceSize.y * 0.45f);
        Vector3 arrowTip = arrowStart + surface.forward * arrowLength;
        Gizmos.color = wireColor;
        Gizmos.DrawLine(arrowStart, arrowTip);
        Gizmos.DrawLine(arrowTip, arrowTip - surface.forward * 0.05f + surface.right * 0.035f);
        Gizmos.DrawLine(arrowTip, arrowTip - surface.forward * 0.05f - surface.right * 0.035f);

        // Draw computed item-sized slots only once a product is assigned.
        if (Application.isPlaying && !IsEmpty && activeCapacity.Value > 0)
        {
            int slotCount = activeCapacity.Value;
            Vector2 footprint = storedItemFootprint.Value;

            for (int i = 0; i < slotCount; i++)
            {
                Vector3 slotPos = CalculateSlotWorldPosition(i, slotCount, footprint) + surface.up * 0.02f;
                bool isOccupied = IsServer && i < slotOccupants.Count && slotOccupants[i] != null;

                Gizmos.matrix = Matrix4x4.TRS(slotPos, surface.rotation, Vector3.one);
                Gizmos.color = isOccupied ? FullColor : Color.yellow;
                Gizmos.DrawWireCube(Vector3.zero, new Vector3(footprint.x, 0.02f, footprint.y));
                Gizmos.matrix = oldMatrix;
            }
        }

#if UNITY_EDITOR
        if (showSceneLabel && (isSelected || Application.isPlaying))
        {
            string label = Application.isPlaying && !IsEmpty
                ? $"{AssignedProductId} ({(StoresBoxes ? "Box" : "Item")}) {StoredCount}/{ActiveCapacity}"
                : $"Empty (x{quantityMultiplier:0.##} | Boxes {Mathf.FloorToInt(boxCapacity * quantityMultiplier)})";

            UnityEditor.Handles.Label(surface.position + surface.up * 0.12f, label);
        }
#endif
    }

    [ContextMenu("Test Store Nearest Product Item (Server Only)")]
    private void DebugStoreNearestItem()
    {
        if (!IsServer || !IsSpawned)
            return;

        PickupItem[] candidates = FindObjectsByType<PickupItem>(FindObjectsSortMode.None);
        PickupItem nearest = null;
        float bestSqrDist = 9f; // 3m search radius

        Vector3 origin = PlacementSurface.position;

        for (int i = 0; i < candidates.Length; i++)
        {
            PickupItem candidate = candidates[i];
            if (candidate == null || !candidate.IsSpawned || candidate is not IProductItem)
                continue;

            if (IsItemStoredHere(candidate))
                continue;

            float sqrDist = (candidate.transform.position - origin).sqrMagnitude;
            if (sqrDist < bestSqrDist)
            {
                bestSqrDist = sqrDist;
                nearest = candidate;
            }
        }

        if (nearest == null)
        {
            Debug.LogWarning($"[ShelfSection] No nearby IProductItem found within 3m of '{name}'.", this);
            return;
        }

        bool stored = ServerTryStoreItem(nearest);
        if (!stored)
        {
            IProductItem p = (IProductItem)nearest;
            ProductDefinition def = p.ProductDefinition;
            string id = def != null ? def.ProductId : "null";
            string reason = def == null
                ? "Missing ProductDefinition"
                : (!p.IsBox && !def.AllowOnShelf)
                    ? "Not allowed singularly on shelf (MaxShelfQuantity == 0)"
                    : IsFull
                        ? "Section is full"
                        : $"Section is locked to '{AssignedProductId}'";

            Debug.LogWarning(
                $"[ShelfSection] Rejected '{nearest.ObjectName}' (ProductId: '{id}', IsBox: {p.IsBox}) on '{name}' " +
                $"| Reason: {reason} | Current: '{AssignedProductId}' ({StoredCount}/{ActiveCapacity})",
                this);
        }
    }

    [ContextMenu("Test Remove Last Item (Server Only)")]
    private void DebugRemoveLastItem()
    {
        if (!IsServer || !IsSpawned)
            return;

        PickupItem removed = ServerRemoveLastItem();
        if (removed == null)
        {
            Debug.Log($"[ShelfSection] '{name}' is already empty.", this);
            return;
        }

        Vector3 releasePos = PlacementSurface.position + PlacementSurface.forward * (surfaceSize.y * 0.5f + 0.35f) + PlacementSurface.up * 0.1f;
        removed.ServerPlaceAt(releasePos, removed.transform.rotation, makeKinematic: false);
        Debug.Log($"[ShelfSection] Removed '{removed.ObjectName}' from '{name}'. Remaining: {StoredCount}", this);
    }
}
