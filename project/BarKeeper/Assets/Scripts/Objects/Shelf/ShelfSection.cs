using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Represents one storage section on an immovable shelf.
/// Uses the bottom face of its required BoxCollider as the placement ground,
/// auto-organizes stored products by their real footprint, supports unpacking items
/// one by one from a held Package, rejects partially used containers, and unlocks when empty.
/// </summary>
[RequireComponent(typeof(BoxCollider))]
public class ShelfSection : NetworkBehaviour, IPlacementTarget
{
    private const float MinFootprintDimension = 0.02f;

    private static readonly HashSet<ShelfSection> ActiveSections = new();

    [Header("Auto-Organization")]
    [Min(0f)][SerializeField] private float edgePadding = 0.08f;
    [Min(0f)][SerializeField] private float itemSpacing = 0.02f;
    [SerializeField] private bool alignRotationToSurface = true;

    [Header("Capacity")]
    [Min(0.1f)][SerializeField] private float quantityMultiplier = 1f;

    [Header("Live Readouts (Inspector Debug)")]
    [SerializeField] private string debugAssignedProductId;
    [SerializeField] private int debugStoredCount;
    [SerializeField] private int debugActiveCapacity;
    [SerializeField] private Vector2 debugItemFootprint;

    [Header("Visualization")]
    [SerializeField] private bool alwaysShowGizmos = true;
    [SerializeField] private bool showSceneLabel = true;

    private static readonly Color EmptyColor = new(0.2f, 0.9f, 0.4f, 0.35f);
    private static readonly Color OccupiedColor = new(0.2f, 0.7f, 1f, 0.4f);
    private static readonly Color FullColor = new(1f, 0.45f, 0.2f, 0.45f);

    private BoxCollider sectionCollider;

    // Synchronized server-authoritative state.
    private readonly NetworkVariable<FixedString64Bytes> assignedProductId = new(
        default,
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

    public BoxCollider SectionCollider
    {
        get
        {
            if (sectionCollider == null)
                sectionCollider = GetComponent<BoxCollider>();
            return sectionCollider;
        }
    }

    public Vector3 SurfaceOriginWorld
    {
        get
        {
            BoxCollider box = SectionCollider;
            if (box == null)
                return transform.position;

            Vector3 localBottomCenter = box.center - new Vector3(0f, box.size.y * 0.5f, 0f);
            return transform.TransformPoint(localBottomCenter);
        }
    }

    public Vector2 SurfaceSize
    {
        get
        {
            BoxCollider box = SectionCollider;
            if (box == null)
                return new Vector2(1.2f, 0.4f);

            Vector3 lossy = transform.lossyScale;
            return new Vector2(
                Mathf.Max(0.05f, Mathf.Abs(box.size.x * lossy.x)),
                Mathf.Max(0.05f, Mathf.Abs(box.size.z * lossy.z)));
        }
    }

    public float QuantityMultiplier => quantityMultiplier;

    public string AssignedProductId => assignedProductId.Value.ToString();
    public int ActiveCapacity => activeCapacity.Value;
    public Vector2 StoredItemFootprint => storedItemFootprint.Value;
    public int StoredCount => storedItems.Count;

    public void GetStoredItems(List<PickupItem> results)
    {
        if (results == null)
            return;

        for (int i = 0; i < storedItems.Count; i++)
        {
            if (storedItems[i].TryGet(out NetworkObject netObj) &&
                netObj != null &&
                netObj.TryGetComponent(out PickupItem item) &&
                item.IsSpawned)
            {
                results.Add(item);
            }
        }
    }
    public bool IsEmpty => storedItems.Count == 0;
    public bool IsFull => !IsEmpty && activeCapacity.Value > 0 && storedItems.Count >= activeCapacity.Value;

    /// <summary>
    /// Fired on Host and Clients whenever the section's stored items or assigned product change.
    /// </summary>
    public event Action<ShelfSection> ContentsChanged;

    /// <summary>
    /// Finds the active ShelfSection currently holding the given PickupItem (works on Host and Clients).
    /// </summary>
    public static IReadOnlyCollection<ShelfSection> AllActiveSections => ActiveSections;

    public static ShelfSection FindSectionContaining(PickupItem item)
    {
        if (item == null || !item.IsSpawned)
            return null;

        if (item.CurrentShelfSection != null)
            return item.CurrentShelfSection;

        foreach (ShelfSection section in ActiveSections)
        {
            if (section != null && section.IsSpawned && section.IsItemStoredHere(item))
                return section;
        }

        return null;
    }

    private void Reset()
    {
        BoxCollider box = GetComponent<BoxCollider>();
        if (box != null)
        {
            box.size = new Vector3(1.2f, 0.4f, 0.4f);
            box.center = new Vector3(0f, 0.2f, 0f);
            box.isTrigger = false;
        }
    }

    private void Awake()
    {
        sectionCollider = GetComponent<BoxCollider>();
    }

    private void OnValidate()
    {
        edgePadding = Mathf.Max(0f, edgePadding);
        itemSpacing = Mathf.Max(0f, itemSpacing);
        quantityMultiplier = Mathf.Max(0.1f, quantityMultiplier);
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        ActiveSections.Add(this);

        if (IsServer)
        {
            ClearServerState();
        }

        assignedProductId.OnValueChanged += HandleAssignedProductChanged;
        activeCapacity.OnValueChanged += HandleActiveCapacityChanged;
        storedItemFootprint.OnValueChanged += HandleFootprintChanged;
        storedItems.OnListChanged += HandleStoredItemsChanged;

        UpdateDebugReadouts();
    }

    public override void OnNetworkDespawn()
    {
        ActiveSections.Remove(this);

        assignedProductId.OnValueChanged -= HandleAssignedProductChanged;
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
    /// Returns 0 if the product is not allowed on shelves.
    /// </summary>
    public int GetCapacityForProduct(ProductDefinition product)
    {
        if (product == null || !product.AllowOnShelf)
            return 0;

        return Mathf.Max(0, Mathf.FloorToInt(product.MaxShelfQuantity * quantityMultiplier));
    }

    /// <summary>
    /// Checks whether this section can currently accept a product.
    /// </summary>
    public bool CanAcceptProduct(ProductDefinition product)
    {
        if (product == null || !TryCreateProductKey(product.ProductId, out FixedString64Bytes productKey))
            return false;

        int capacityForProduct = GetCapacityForProduct(product);
        if (capacityForProduct <= 0)
            return false;

        if (IsEmpty)
            return true;

        if (!assignedProductId.Value.Equals(productKey))
            return false;

        int currentMax = activeCapacity.Value > 0 ? activeCapacity.Value : capacityForProduct;
        return StoredCount < currentMax;
    }

    public bool CanAcceptHeldItem(PickupItem item) => item is not Package && CanAcceptItem(item);

    public bool TryGetPreview(PickupItem item, out GameObject previewSource, out Vector3 worldPos, out Quaternion worldRot)
    {
        if (item is Package package)
            return TryGetUnpackPreviewPose(package, out previewSource, out worldPos, out worldRot);

        previewSource = item != null ? item.gameObject : null;
        return TryGetNextSlotPose(item, out worldPos, out worldRot);
    }

    public void RequestPlaceHeldItem(FPSPlayerController player) => RequestStoreHeldItem(player);

    /// <summary>
    /// Checks whether this section can currently accept the given singular PickupItem.
    /// Rejects Packages, non-products, blacklisted items, partially used containers, wrong products, and full sections.
    /// </summary>
    public bool CanAcceptItem(PickupItem item)
    {
        if (item == null || !item.IsSpawned)
            return false;

        if (item is not IProductItem productItem)
            return false;

        if (productItem.IsPartiallyUsed)
            return false;

        if (IsItemStoredHere(item))
            return false;

        return CanAcceptProduct(productItem.ProductDefinition);
    }

    /// <summary>
    /// Checks whether at least 1 item can currently be unpacked from the given Package into this section.
    /// </summary>
    public bool CanUnpackPackage(Package package)
    {
        if (package == null || !package.IsSpawned || package.IsEmpty)
            return false;

        ProductDefinition product = package.ProductDefinition;
        if (!CanAcceptProduct(product))
            return false;

        if (product.ItemPrefab == null)
            return false;

        if (!product.ItemPrefab.TryGetComponent(out PickupItem prefabItem) ||
            prefabItem is not IProductItem ||
            product.ItemPrefab.GetComponent<NetworkObject>() == null)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Computes the world position and rotation where a singular PickupItem would be placed next.
    /// Returns false if placement is not allowed.
    /// </summary>
    public bool TryGetNextSlotPose(PickupItem item, out Vector3 worldPosition, out Quaternion worldRotation)
    {
        worldPosition = SurfaceOriginWorld;
        worldRotation = alignRotationToSurface
            ? transform.rotation
            : (item != null ? item.transform.rotation : transform.rotation);

        if (!CanAcceptItem(item))
            return false;

        IProductItem productItem = (IProductItem)item;
        ProductDefinition product = productItem.ProductDefinition;

        Vector2 footprint;
        int totalSlots;
        int slotIndex;

        if (IsEmpty)
        {
            footprint = MeasureItemFootprint(item);
            int targetCapacity = GetCapacityForProduct(product);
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

        Vector3 surfacePos = CalculateSlotWorldPosition(slotIndex, totalSlots, footprint);
        float bottomOffset = EstimateBottomOffset(item);
        worldPosition = surfacePos + transform.up * bottomOffset;
        return true;
    }

    /// <summary>
    /// Computes the preview prefab, world position, and rotation for unpacking 1 item from a held Package.
    /// Returns false if unpacking is not allowed (empty package, wrong product, full section, or missing ItemPrefab).
    /// </summary>
    public bool TryGetUnpackPreviewPose(
        Package package,
        out GameObject itemPrefab,
        out Vector3 worldPosition,
        out Quaternion worldRotation)
    {
        itemPrefab = null;
        worldPosition = SurfaceOriginWorld;
        worldRotation = transform.rotation;

        if (!CanUnpackPackage(package))
            return false;

        ProductDefinition product = package.ProductDefinition;
        itemPrefab = product.ItemPrefab;

        worldRotation = alignRotationToSurface
            ? transform.rotation
            : itemPrefab.transform.rotation;

        Vector2 footprint;
        int totalSlots;
        int slotIndex;

        if (IsEmpty)
        {
            footprint = MeasurePrefabFootprint(itemPrefab);
            int targetCapacity = GetCapacityForProduct(product);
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

        Vector3 surfacePos = CalculateSlotWorldPosition(slotIndex, totalSlots, footprint);
        float bottomOffset = EstimatePrefabBottomOffset(itemPrefab);
        worldPosition = surfacePos + transform.up * bottomOffset;
        return true;
    }

    /// <summary>
    /// Requests storing the player's currently held singular item onto this shelf section.
    /// </summary>
    public void RequestStoreHeldItem(FPSPlayerController player)
    {
        if (!IsSpawned || player == null || !player.IsSpawned || !player.IsOwner)
            return;

        PickupItem heldItem = player.CurrentlyHeldItem;
        if (heldItem == null || !heldItem.IsSpawned)
            return;

        RequestStoreHeldItemRpc(player.NetworkObjectId, heldItem.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestStoreHeldItemRpc(ulong playerObjectId, ulong itemObjectId, RpcParams rpcParams = default)
    {
        if (!IsServer || !IsSpawned)
            return;

        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!TryValidateRequestingPlayer(playerObjectId, senderId, out FPSPlayerController player))
            return;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(itemObjectId, out NetworkObject itemNetObj))
            return;

        if (!itemNetObj.TryGetComponent(out PickupItem item) || !item.IsSpawned)
            return;

        if (!item.IsHeldBy(senderId) || player.CurrentlyHeldItem != item)
            return;

        ServerTryStoreItem(item);
    }

    /// <summary>
    /// Requests unpacking 1 item from the player's currently held Package onto this shelf section.
    /// </summary>
    public void RequestUnpackOne(FPSPlayerController player)
    {
        if (!IsSpawned || player == null || !player.IsSpawned || !player.IsOwner)
            return;

        if (player.CurrentlyHeldItem is not Package heldPackage || !heldPackage.IsSpawned)
            return;

        RequestUnpackOneRpc(player.NetworkObjectId, heldPackage.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestUnpackOneRpc(ulong playerObjectId, ulong packageObjectId, RpcParams rpcParams = default)
    {
        if (!IsServer || !IsSpawned)
            return;

        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!TryValidateRequestingPlayer(playerObjectId, senderId, out FPSPlayerController player))
            return;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(packageObjectId, out NetworkObject packageNetObj))
            return;

        if (!packageNetObj.TryGetComponent(out Package package) || !package.IsSpawned)
            return;

        if (!package.IsHeldBy(senderId) || player.CurrentlyHeldItem != package)
            return;

        ServerTryUnpackOne(package);
    }

    /// <summary>
    /// Requests taking the last stored item from this shelf section into the player's hands.
    /// </summary>
    public void RequestTakeItem(FPSPlayerController player)
    {
        if (!IsSpawned || player == null || !player.IsSpawned || !player.IsOwner)
            return;

        if (player.HasHeldItem || IsEmpty)
            return;

        RequestTakeItemRpc(player.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestTakeItemRpc(ulong playerObjectId, RpcParams rpcParams = default)
    {
        if (!IsServer || !IsSpawned)
            return;

        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!TryValidateRequestingPlayer(playerObjectId, senderId, out FPSPlayerController player))
            return;

        if (player.HasHeldItem)
            return;

        CleanupStaleOccupants();

        PickupItem item = PeekLastOccupiedServerItem();
        if (item == null || !item.IsSpawned)
            return;

        // Atomic handoff: verifies item is free and player's hands are empty, then detaches from this shelf.
        item.ServerTryGiveToPlayer(player);
    }

    private bool TryValidateRequestingPlayer(ulong playerObjectId, ulong senderId, out FPSPlayerController player)
    {
        player = null;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerObjectId, out NetworkObject playerNetObj))
            return false;

        player = playerNetObj.GetComponent<FPSPlayerController>();
        if (player == null || !player.IsSpawned || player.OwnerClientId != senderId)
            return false;

        Vector3 referencePoint = SectionCollider != null
            ? SectionCollider.ClosestPoint(player.transform.position)
            : SurfaceOriginWorld;

        float maxDistance = player.InteractRange + 1.5f;
        float sqrDist = (player.transform.position - referencePoint).sqrMagnitude;
        return sqrDist <= maxDistance * maxDistance;
    }

    /// <summary>
    /// Spawns 1 item from the given Package and stores it in the next available slot on the server.
    /// If there is no space left, nothing is taken from the Package and the remainder stays inside.
    /// </summary>
    public bool ServerTryUnpackOne(Package package)
    {
        if (!IsServer || !IsSpawned || package == null || !package.IsSpawned)
            return false;

        CleanupStaleOccupants();

        if (!CanUnpackPackage(package))
        {
            ProductDefinition def = package.ProductDefinition;
            if (def != null && def.ItemPrefab == null)
            {
                Debug.LogWarning($"[ShelfSection] Cannot unpack '{def.DisplayName}' — ItemPrefab is not assigned on ProductDefinition.", this);
            }
            return false;
        }

        if (!IsEmpty && FindFirstFreeSlot() < 0)
            return false;

        ProductDefinition product = package.ProductDefinition;
        Quaternion spawnRot = alignRotationToSurface
            ? transform.rotation
            : product.ItemPrefab.transform.rotation;

        GameObject spawnedObj = Instantiate(product.ItemPrefab, SurfaceOriginWorld, spawnRot);
        if (!spawnedObj.TryGetComponent(out NetworkObject netObj) ||
            !spawnedObj.TryGetComponent(out PickupItem spawnedItem))
        {
            Debug.LogError($"[ShelfSection] ItemPrefab on '{product.DisplayName}' must have NetworkObject and PickupItem.", this);
            Destroy(spawnedObj);
            return false;
        }

        netObj.Spawn(true);

        if (!ServerTryStoreItem(spawnedItem))
        {
            netObj.Despawn();
            return false;
        }

        // Only decrement the package after the spawned item is safely stored on the shelf.
        package.ServerTryTakeOne(out _);

        Debug.Log(
            $"[ShelfSection] Unpacked 1 '{product.DisplayName}' into '{name}' ({StoredCount}/{ActiveCapacity}) " +
            $"| Package remaining: {package.RemainingQuantity}/{package.MaxQuantity}",
            this);

        return true;
    }

    /// <summary>
    /// Attempts to store a singular PickupItem in the first available auto-organized slot on the server.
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

        if (!TryCreateProductKey(product.ProductId, out FixedString64Bytes productKey))
            return false;

        int targetCapacity = GetCapacityForProduct(product);
        if (targetCapacity <= 0)
            return false;

        Quaternion targetRot = alignRotationToSurface
            ? transform.rotation
            : item.transform.rotation;

        // Detach from any previous shelf section before storing here.
        if (item.CurrentShelfSection != null && item.CurrentShelfSection != this)
        {
            item.ServerSetShelfSection(null);
        }

        // Release from holder and align rotation first so colliders are enabled for exact bounds measurement.
        item.ServerPlaceAt(SurfaceOriginWorld, targetRot, makeKinematic: true);
        Physics.SyncTransforms();

        if (IsEmpty)
        {
            Vector2 measuredFootprint = MeasureItemFootprint(item);
            int effectiveCapacity = CalculateEffectiveCapacity(targetCapacity, measuredFootprint);
            if (effectiveCapacity <= 0)
                return false;

            assignedProductId.Value = productKey;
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

        // Adjust vertically so the bottom of the item sits flush on top of the BoxCollider bottom face.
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
            $"[ShelfSection] Stored '{product.DisplayName}' on '{name}' " +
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

    private PickupItem PeekLastOccupiedServerItem()
    {
        for (int i = slotOccupants.Count - 1; i >= 0; i--)
        {
            PickupItem item = slotOccupants[i];
            if (item != null && item.IsSpawned && !item.IsHeld)
                return item;
        }

        return null;
    }

    /// <summary>
    /// Calculates the world position on the bottom face of the BoxCollider for a given slot index.
    /// Packs back-to-front (-forward to +forward) and left-to-right (+right to -right when facing the front arrow),
    /// using the item's measured footprint and itemSpacing.
    /// </summary>
    public Vector3 CalculateSlotWorldPosition(int slotIndex, int totalSlots, Vector2 itemFootprint)
    {
        Vector3 origin = SurfaceOriginWorld;
        totalSlots = Mathf.Max(1, totalSlots);
        slotIndex = Mathf.Clamp(slotIndex, 0, totalSlots - 1);

        if (totalSlots == 1)
            return origin;

        GetUsableDimensions(out float usableWidth, out float usableDepth);

        float clampedFootprintX = Mathf.Min(Mathf.Max(MinFootprintDimension, itemFootprint.x), usableWidth);
        float clampedFootprintZ = Mathf.Min(Mathf.Max(MinFootprintDimension, itemFootprint.y), usableDepth);

        float stepX = clampedFootprintX + itemSpacing;
        float stepZ = clampedFootprintZ + itemSpacing;

        int maxFitCols = Mathf.Max(1, Mathf.FloorToInt((usableWidth + itemSpacing) / stepX));
        int cols = Mathf.Min(totalSlots, maxFitCols);
        int rows = Mathf.CeilToInt((float)totalSlots / cols);

        int col = slotIndex % cols;
        int row = slotIndex / cols;

        float availWidth = Mathf.Max(0f, usableWidth - clampedFootprintX);
        float availDepth = Mathf.Max(0f, usableDepth - clampedFootprintZ);

        float effectiveStepX = cols > 1
            ? Mathf.Min(stepX, availWidth / (cols - 1))
            : 0f;

        float effectiveStepZ = rows > 1
            ? Mathf.Min(stepZ, availDepth / (rows - 1))
            : 0f;

        // Facing the front arrow (+forward pointing at the player):
        // +right is the player's left; -forward is the back (furthest from the player).
        float startX = availWidth * 0.5f;
        float startZ = -availDepth * 0.5f;

        float localX = cols <= 1 ? 0f : startX - col * effectiveStepX;
        float localZ = startZ + row * effectiveStepZ;

        return origin + transform.right * localX + transform.forward * localZ;
    }

    private void GetUsableDimensions(out float usableWidth, out float usableDepth)
    {
        Vector2 size = SurfaceSize;
        usableWidth = Mathf.Max(0.01f, size.x - edgePadding * 2f);
        usableDepth = Mathf.Max(0.01f, size.y - edgePadding * 2f);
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

        float spanX = GetBoundsSpanAlongAxis(bounds, transform.right);
        float spanZ = GetBoundsSpanAlongAxis(bounds, transform.forward);

        return new Vector2(
            Mathf.Max(MinFootprintDimension, spanX),
            Mathf.Max(MinFootprintDimension, spanZ));
    }

    private static Vector2 MeasurePrefabFootprint(GameObject prefab)
    {
        if (!TryGetPrefabLocalBounds(prefab, out Bounds localBounds))
            return new Vector2(0.12f, 0.12f);

        return new Vector2(
            Mathf.Max(MinFootprintDimension, localBounds.size.x),
            Mathf.Max(MinFootprintDimension, localBounds.size.z));
    }

    private static float EstimatePrefabBottomOffset(GameObject prefab)
    {
        if (!TryGetPrefabLocalBounds(prefab, out Bounds localBounds))
            return 0f;

        return Mathf.Max(0f, -localBounds.min.y);
    }

    /// <summary>
    /// Computes combined mesh bounds in prefab-root scaled space (works on uninstantiated prefab assets
    /// where Collider.bounds / Renderer.bounds would otherwise be zero).
    /// </summary>
    private static bool TryGetPrefabLocalBounds(GameObject prefab, out Bounds combinedBounds)
    {
        combinedBounds = default;
        if (prefab == null)
            return false;

        MeshFilter[] meshFilters = prefab.GetComponentsInChildren<MeshFilter>(false);
        if (meshFilters == null || meshFilters.Length == 0)
            return false;

        Transform root = prefab.transform;
        Matrix4x4 worldToRootUnscaled = Matrix4x4.TRS(root.position, root.rotation, Vector3.one).inverse;
        bool hasBounds = false;

        for (int i = 0; i < meshFilters.Length; i++)
        {
            MeshFilter mf = meshFilters[i];
            if (mf == null || mf.sharedMesh == null)
                continue;

            MeshRenderer mr = mf.GetComponent<MeshRenderer>();
            if (mr == null || !mr.enabled)
                continue;

            Bounds meshBounds = mf.sharedMesh.bounds;
            Matrix4x4 toRootSpace = worldToRootUnscaled * mf.transform.localToWorldMatrix;

            Vector3 c = meshBounds.center;
            Vector3 e = meshBounds.extents;

            for (int sx = -1; sx <= 1; sx += 2)
            {
                for (int sy = -1; sy <= 1; sy += 2)
                {
                    for (int sz = -1; sz <= 1; sz += 2)
                    {
                        Vector3 corner = toRootSpace.MultiplyPoint3x4(
                            new Vector3(c.x + e.x * sx, c.y + e.y * sy, c.z + e.z * sz));

                        if (!hasBounds)
                        {
                            combinedBounds = new Bounds(corner, Vector3.zero);
                            hasBounds = true;
                        }
                        else
                        {
                            combinedBounds.Encapsulate(corner);
                        }
                    }
                }
            }
        }

        return hasBounds;
    }

    private float EstimateBottomOffset(PickupItem item)
    {
        if (!TryGetCombinedBounds(item, out Bounds bounds))
            return 0f;

        Vector3 up = transform.up;
        float centerProj = Vector3.Dot(item.transform.position, up);
        float minProj = GetBoundsMinProjection(bounds, up);
        return Mathf.Max(0f, centerProj - minProj);
    }

    private Vector3 AdjustPositionFlushOnSurface(PickupItem item, Vector3 surfaceWorldPos)
    {
        Physics.SyncTransforms();

        if (!TryGetCombinedBounds(item, out Bounds bounds))
            return surfaceWorldPos;

        Vector3 up = transform.up;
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
                delta -= Vector3.Project(delta, transform.up);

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
        Vector3 origin = SurfaceOriginWorld;
        Vector2 size = SurfaceSize;

        Color stateColor = GetCurrentStateColor();
        Color fillColor = new(stateColor.r, stateColor.g, stateColor.b, isSelected ? stateColor.a : stateColor.a * 0.45f);
        Color wireColor = new(stateColor.r, stateColor.g, stateColor.b, isSelected ? 1f : 0.7f);

        // Draw bottom face of the BoxCollider and inner padded placement area.
        Matrix4x4 oldMatrix = Gizmos.matrix;
        Gizmos.matrix = Matrix4x4.TRS(origin, transform.rotation, Vector3.one);

        Gizmos.color = fillColor;
        Gizmos.DrawCube(Vector3.zero, new Vector3(size.x, 0.01f, size.y));

        Gizmos.color = wireColor;
        Gizmos.DrawWireCube(Vector3.zero, new Vector3(size.x, 0.01f, size.y));

        if (isSelected && edgePadding > 0.001f)
        {
            GetUsableDimensions(out float usableWidth, out float usableDepth);
            Gizmos.color = new Color(1f, 1f, 1f, 0.65f);
            Gizmos.DrawWireCube(new Vector3(0f, 0.006f, 0f), new Vector3(usableWidth, 0.005f, usableDepth));
        }

        Gizmos.matrix = oldMatrix;

        // Draw forward direction arrow so item facing is clear.
        Vector3 arrowStart = origin + transform.up * 0.015f;
        float arrowLength = Mathf.Min(0.25f, size.y * 0.45f);
        Vector3 arrowTip = arrowStart + transform.forward * arrowLength;
        Gizmos.color = wireColor;
        Gizmos.DrawLine(arrowStart, arrowTip);
        Gizmos.DrawLine(arrowTip, arrowTip - transform.forward * 0.05f + transform.right * 0.035f);
        Gizmos.DrawLine(arrowTip, arrowTip - transform.forward * 0.05f - transform.right * 0.035f);

        // Draw computed item-sized slots once a product is assigned.
        if (Application.isPlaying && !IsEmpty && activeCapacity.Value > 0)
        {
            int slotCount = activeCapacity.Value;
            Vector2 footprint = storedItemFootprint.Value;

            for (int i = 0; i < slotCount; i++)
            {
                Vector3 slotPos = CalculateSlotWorldPosition(i, slotCount, footprint) + transform.up * 0.02f;
                bool isOccupied = IsServer && i < slotOccupants.Count && slotOccupants[i] != null;

                Gizmos.matrix = Matrix4x4.TRS(slotPos, transform.rotation, Vector3.one);
                Gizmos.color = isOccupied ? FullColor : Color.yellow;
                Gizmos.DrawWireCube(Vector3.zero, new Vector3(footprint.x, 0.02f, footprint.y));
                Gizmos.matrix = oldMatrix;
            }
        }

#if UNITY_EDITOR
        if (showSceneLabel && (isSelected || Application.isPlaying))
        {
            string label = Application.isPlaying && !IsEmpty
                ? $"{AssignedProductId} {StoredCount}/{ActiveCapacity}"
                : $"Empty (x{quantityMultiplier:0.##})";

            UnityEditor.Handles.Label(origin + transform.up * 0.12f, label);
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

        Vector3 origin = SurfaceOriginWorld;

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
                : p.IsPartiallyUsed
                    ? "Item is partially used"
                    : !def.AllowOnShelf
                        ? "Not allowed on shelf (MaxShelfQuantity == 0)"
                        : IsFull
                            ? "Section is full"
                            : $"Section is locked to '{AssignedProductId}'";

            Debug.LogWarning(
                $"[ShelfSection] Rejected '{nearest.ObjectName}' (ProductId: '{id}') on '{name}' " +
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

        Vector2 size = SurfaceSize;
        Vector3 releasePos = SurfaceOriginWorld + transform.forward * (size.y * 0.5f + 0.35f) + transform.up * 0.1f;
        removed.ServerPlaceAt(releasePos, removed.transform.rotation, makeKinematic: false);
        Debug.Log($"[ShelfSection] Removed '{removed.ObjectName}' from '{name}'. Remaining: {StoredCount}", this);
    }
}
