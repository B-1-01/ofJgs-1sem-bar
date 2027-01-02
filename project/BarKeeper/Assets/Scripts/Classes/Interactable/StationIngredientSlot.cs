using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

// Single restock slot on a station (Beer keg, Rum, Coke, Lime, Ice, etc.)
[RequireComponent(typeof(BoxCollider))]
public class StationIngredientSlot : NetworkBehaviour, IPlacementTarget
{
    private static readonly HashSet<StationIngredientSlot> ActiveSlots = new();

    [Header("Slot Rules")]
    [SerializeField] private IngredientType requiredIngredient = IngredientType.Beer;
    [SerializeField] private ProductDefinition requiredProduct;
    [SerializeField] private bool alignRotationToSlot = true;

    [Header("Live Readouts (Inspector Debug)")]
    [SerializeField] private string debugInstalledItemName;
    [SerializeField] private float debugRemainingAmount;
    [SerializeField] private float debugMaxAmount;
    [SerializeField] private bool debugNeedsReplacement;

    [Header("Visualization")]
    [SerializeField] private bool alwaysShowGizmos = true;
    [SerializeField] private bool showSceneLabel = true;

    private static readonly Color EmptySlotColor = new(0.2f, 0.9f, 0.4f, 0.35f);
    private static readonly Color InstalledColor = new(0.2f, 0.7f, 1f, 0.4f);
    private static readonly Color NeedsReplacementColor = new(1f, 0.3f, 0.2f, 0.45f);

    private BoxCollider slotCollider;
    private Station parentStation;

    private readonly NetworkVariable<NetworkObjectReference> installedContainerRef = new(
        default,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private IngredientContainer cachedContainer;
    private IngredientContainer subscribedServerContainer;

    public BoxCollider SlotCollider
    {
        get
        {
            if (slotCollider == null)
                slotCollider = GetComponent<BoxCollider>();
            return slotCollider;
        }
    }

    public Vector3 SurfaceOriginWorld
    {
        get
        {
            BoxCollider box = SlotCollider;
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
            BoxCollider box = SlotCollider;
            if (box == null)
                return new Vector2(0.4f, 0.4f);

            Vector3 lossy = transform.lossyScale;
            return new Vector2(
                Mathf.Max(0.05f, Mathf.Abs(box.size.x * lossy.x)),
                Mathf.Max(0.05f, Mathf.Abs(box.size.z * lossy.z)));
        }
    }

    public IngredientType RequiredIngredient =>
        requiredProduct != null ? requiredProduct.IngredientType : requiredIngredient;

    public ProductDefinition RequiredProduct => requiredProduct;

    public IngredientContainer InstalledContainer
    {
        get
        {
            ResolveCachedContainer();
            return cachedContainer;
        }
    }

    public bool HasInstalledContainer => InstalledContainer != null;
    public bool HasAvailableIngredient => HasInstalledContainer && !InstalledContainer.IsEmpty;
    public bool NeedsReplacement => HasInstalledContainer && InstalledContainer.IsEmpty;
    public float RemainingAmount => HasInstalledContainer ? InstalledContainer.RemainingAmount : 0f;
    public float MaxAmount => HasInstalledContainer ? InstalledContainer.MaxAmount : 0f;

    public event Action<StationIngredientSlot, IngredientContainer> InstalledContainerChanged;

    public static IReadOnlyCollection<StationIngredientSlot> AllActiveSlots => ActiveSlots;

    public static StationIngredientSlot FindSlotContaining(PickupItem item)
    {
        if (item == null || !item.IsSpawned)
            return null;

        if (item.CurrentStationSlot != null)
            return item.CurrentStationSlot;

        ulong targetId = item.NetworkObjectId;
        foreach (StationIngredientSlot slot in ActiveSlots)
        {
            if (slot != null &&
                slot.IsSpawned &&
                slot.installedContainerRef.Value.NetworkObjectId == targetId &&
                slot.HasInstalledContainer)
            {
                return slot;
            }
        }

        return null;
    }

    private void Reset()
    {
        BoxCollider box = GetComponent<BoxCollider>();
        if (box != null)
        {
            box.size = new Vector3(0.45f, 0.5f, 0.45f);
            box.center = new Vector3(0f, 0.25f, 0f);
            box.isTrigger = false;
        }
    }

    private bool IsParentStationInUse => parentStation != null && parentStation.IsInUse;

    private void Awake()
    {
        slotCollider = GetComponent<BoxCollider>();
        parentStation = GetComponentInParent<Station>();
    }

    private void OnValidate()
    {
        if (requiredProduct != null)
            requiredIngredient = requiredProduct.IngredientType;
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        ActiveSlots.Add(this);

        if (IsServer)
        {
            ClearServerSlot();
        }

        installedContainerRef.OnValueChanged += HandleInstalledContainerRefChanged;

        ResolveCachedContainer();
        SubscribeToVisualContainer(cachedContainer);
        UpdateDebugReadouts();
    }

    public override void OnNetworkDespawn()
    {
        ActiveSlots.Remove(this);
        installedContainerRef.OnValueChanged -= HandleInstalledContainerRefChanged;

        UnsubscribeFromVisualContainer(cachedContainer);

        if (IsServer)
        {
            UnsubscribeFromServerContainer();
        }

        cachedContainer = null;

        base.OnNetworkDespawn();
    }

    public bool CanAcceptHeldItem(PickupItem item) => CanAcceptItem(item);

    public bool TryGetPreview(PickupItem item, out GameObject previewSource, out Vector3 worldPos, out Quaternion worldRot)
    {
        previewSource = item != null ? item.gameObject : null;
        return TryGetInstallPreviewPose(item, out worldPos, out worldRot);
    }

    public void RequestPlaceHeldItem(FPSPlayerController player) => RequestInstallHeldItem(player);

    public bool CanAcceptItem(PickupItem item)
    {
        if (item == null || !item.IsSpawned)
            return false;

        if (IsParentStationInUse)
            return false;

        // Current container has to be removed before putting a new one
        if (HasInstalledContainer)
            return false;

        if (item is not IngredientContainer container)
            return false;

        if (container.IsEmpty)
            return false;

        if (requiredProduct != null)
            return container.ProductDefinition == requiredProduct;

        IngredientType expected = RequiredIngredient;
        if (expected == IngredientType.None)
            return false;

        return container.IngredientType == expected;
    }

    public bool TryGetInstallPreviewPose(PickupItem item, out Vector3 worldPosition, out Quaternion worldRotation)
    {
        worldPosition = SurfaceOriginWorld;
        worldRotation = alignRotationToSlot
            ? transform.rotation
            : (item != null ? item.transform.rotation : transform.rotation);

        if (!CanAcceptItem(item))
            return false;

        float bottomOffset = EstimateBottomOffset(item);
        worldPosition = SurfaceOriginWorld + transform.up * bottomOffset;
        return true;
    }

    public void RequestInstallHeldItem(FPSPlayerController player)
    {
        if (!IsSpawned || player == null || !player.IsSpawned || !player.IsOwner)
            return;

        PickupItem heldItem = player.CurrentlyHeldItem;
        if (!CanAcceptItem(heldItem))
            return;

        RequestInstallHeldItemRpc(player.NetworkObjectId, heldItem.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestInstallHeldItemRpc(ulong playerObjectId, ulong itemObjectId, RpcParams rpcParams = default)
    {
        if (!IsServer || !IsSpawned)
            return;

        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!TryValidateRequestingPlayer(playerObjectId, senderId, out FPSPlayerController player))
            return;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(itemObjectId, out NetworkObject itemNetObj))
            return;

        if (!itemNetObj.TryGetComponent(out IngredientContainer container) || !container.IsSpawned)
            return;

        if (!container.IsHeldBy(senderId) || player.CurrentlyHeldItem != container)
            return;

        ServerTryInstallItem(container);
    }

    public void RequestRemoveInstalledItem(FPSPlayerController player)
    {
        if (!IsSpawned || player == null || !player.IsSpawned || !player.IsOwner)
            return;

        if (IsParentStationInUse || player.HasHeldItem || !HasInstalledContainer)
            return;

        RequestRemoveInstalledItemRpc(player.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestRemoveInstalledItemRpc(ulong playerObjectId, RpcParams rpcParams = default)
    {
        if (!IsServer || !IsSpawned || IsParentStationInUse)
            return;

        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!TryValidateRequestingPlayer(playerObjectId, senderId, out FPSPlayerController player))
            return;

        if (player.HasHeldItem)
            return;

        CleanupStaleContainer();

        IngredientContainer container = InstalledContainer;
        if (container == null || !container.IsSpawned)
            return;

        // Hands item straight to the player and clears this slot
        container.ServerTryGiveToPlayer(player);
    }

    public bool ServerTryInstallItem(IngredientContainer container)
    {
        if (!IsServer || !IsSpawned || container == null || !container.IsSpawned)
            return false;

        CleanupStaleContainer();

        if (!CanAcceptItem(container))
            return false;

        if (container.CurrentShelfSection != null)
            container.ServerSetShelfSection(null);

        if (container.CurrentStationSlot != null && container.CurrentStationSlot != this)
            container.ServerSetStationSlot(null);

        Quaternion targetRot = alignRotationToSlot
            ? transform.rotation
            : container.transform.rotation;

        Vector3 surfacePos = SurfaceOriginWorld;
        container.ServerPlaceAt(surfacePos, targetRot, makeKinematic: true);

        Vector3 flushPos = AdjustPositionFlushOnSurface(container, surfacePos);
        if ((flushPos - surfacePos).sqrMagnitude > 0.000001f)
        {
            container.ServerPlaceAt(flushPos, targetRot, makeKinematic: true);
        }

        subscribedServerContainer = container;
        container.HolderChanged += HandleInstalledItemHolderChanged;
        container.Despawning += HandleInstalledItemDespawning;
        container.ServerSetStationSlot(this);

        installedContainerRef.Value = new NetworkObjectReference(container.NetworkObject);

        Debug.Log(
            $"[StationIngredientSlot] Installed '{container.ObjectName}' ({container.RemainingAmount:0.##}/{container.MaxAmount:0.##}) " +
            $"into '{name}' (Requires: {RequiredIngredient})",
            this);

        return true;
    }

    public bool ServerTryRemoveItem(PickupItem item)
    {
        if (!IsServer || !IsSpawned || item == null)
            return false;

        if (subscribedServerContainer != item &&
            installedContainerRef.Value.NetworkObjectId != item.NetworkObjectId)
        {
            return false;
        }

        IngredientContainer removed = subscribedServerContainer;
        UnsubscribeFromServerContainer();
        installedContainerRef.Value = default;

        if (item.CurrentStationSlot == this)
            item.ServerSetStationSlot(null);

        Debug.Log(
            $"[StationIngredientSlot] Removed '{(removed != null ? removed.ObjectName : item.ObjectName)}' " +
            $"from '{name}'. Slot is now ready for replacement.",
            this);

        return true;
    }

    private bool TryValidateRequestingPlayer(ulong playerObjectId, ulong senderId, out FPSPlayerController player)
    {
        player = null;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerObjectId, out NetworkObject playerNetObj))
            return false;

        player = playerNetObj.GetComponent<FPSPlayerController>();
        if (player == null || !player.IsSpawned || player.OwnerClientId != senderId)
            return false;

        Vector3 referencePoint = SlotCollider != null
            ? SlotCollider.ClosestPoint(player.transform.position)
            : SurfaceOriginWorld;

        float maxDistance = player.InteractRange + 1.5f;
        return (player.transform.position - referencePoint).sqrMagnitude <= maxDistance * maxDistance;
    }

    private void ResolveCachedContainer()
    {
        NetworkObjectReference currentRef = installedContainerRef.Value;
        if (currentRef.TryGet(out NetworkObject netObj) &&
            netObj.IsSpawned &&
            netObj.TryGetComponent(out IngredientContainer container))
        {
            cachedContainer = container;
        }
        else
        {
            cachedContainer = null;
        }
    }

    private void CleanupStaleContainer()
    {
        if (!IsServer)
            return;

        if (subscribedServerContainer != null && (!subscribedServerContainer.IsSpawned || subscribedServerContainer.IsHeld))
        {
            UnsubscribeFromServerContainer();
            installedContainerRef.Value = default;
            return;
        }

        if (installedContainerRef.Value.NetworkObjectId != 0 &&
            (!installedContainerRef.Value.TryGet(out NetworkObject netObj) || !netObj.IsSpawned))
        {
            UnsubscribeFromServerContainer();
            installedContainerRef.Value = default;
        }
    }

    private void ClearServerSlot()
    {
        UnsubscribeFromServerContainer();
        installedContainerRef.Value = default;
    }

    private void UnsubscribeFromServerContainer()
    {
        if (subscribedServerContainer == null)
            return;

        subscribedServerContainer.HolderChanged -= HandleInstalledItemHolderChanged;
        subscribedServerContainer.Despawning -= HandleInstalledItemDespawning;
        subscribedServerContainer = null;
    }

    private void HandleInstalledItemHolderChanged(PickupItem item, ulong previousHolder, ulong newHolder)
    {
        if (!IsServer || !IsSpawned || item == null)
            return;

        if (item.IsHeld)
        {
            ServerTryRemoveItem(item);
        }
    }

    private void HandleInstalledItemDespawning(PickupItem item)
    {
        if (!IsServer || !IsSpawned || item == null)
            return;

        ServerTryRemoveItem(item);
    }

    private void HandleInstalledContainerRefChanged(NetworkObjectReference previous, NetworkObjectReference current)
    {
        UnsubscribeFromVisualContainer(cachedContainer);
        ResolveCachedContainer();
        SubscribeToVisualContainer(cachedContainer);

        UpdateDebugReadouts();
        InstalledContainerChanged?.Invoke(this, cachedContainer);
    }

    private void SubscribeToVisualContainer(IngredientContainer container)
    {
        if (container != null)
            container.AmountChanged += HandleInstalledContainerAmountChanged;
    }

    private void UnsubscribeFromVisualContainer(IngredientContainer container)
    {
        if (container != null)
            container.AmountChanged -= HandleInstalledContainerAmountChanged;
    }

    private void HandleInstalledContainerAmountChanged(IngredientContainer container, float previous, float current)
    {
        UpdateDebugReadouts();
    }

    private void UpdateDebugReadouts()
    {
        IngredientContainer container = InstalledContainer;
        debugInstalledItemName = container != null ? container.ObjectName : string.Empty;
        debugRemainingAmount = container != null ? container.RemainingAmount : 0f;
        debugMaxAmount = container != null ? container.MaxAmount : 0f;
        debugNeedsReplacement = NeedsReplacement;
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

    private Color GetCurrentStateColor()
    {
        if (!Application.isPlaying || !HasInstalledContainer)
            return EmptySlotColor;

        return NeedsReplacement ? NeedsReplacementColor : InstalledColor;
    }

    private void OnDrawGizmos()
    {
        if (!alwaysShowGizmos)
            return;

        DrawSlotGizmos(isSelected: false);
    }

    private void OnDrawGizmosSelected()
    {
        DrawSlotGizmos(isSelected: true);
    }

    private void DrawSlotGizmos(bool isSelected)
    {
        Vector3 origin = SurfaceOriginWorld;
        Vector2 size = SurfaceSize;

        Color stateColor = GetCurrentStateColor();
        Color fillColor = new(stateColor.r, stateColor.g, stateColor.b, isSelected ? stateColor.a : stateColor.a * 0.45f);
        Color wireColor = new(stateColor.r, stateColor.g, stateColor.b, isSelected ? 1f : 0.7f);

        Matrix4x4 oldMatrix = Gizmos.matrix;
        Gizmos.matrix = Matrix4x4.TRS(origin, transform.rotation, Vector3.one);

        Gizmos.color = fillColor;
        Gizmos.DrawCube(Vector3.zero, new Vector3(size.x, 0.01f, size.y));

        Gizmos.color = wireColor;
        Gizmos.DrawWireCube(Vector3.zero, new Vector3(size.x, 0.01f, size.y));

        Gizmos.matrix = oldMatrix;

        // Forward arrow.
        Vector3 arrowStart = origin + transform.up * 0.015f;
        float arrowLength = Mathf.Min(0.2f, size.y * 0.45f);
        Vector3 arrowTip = arrowStart + transform.forward * arrowLength;
        Gizmos.color = wireColor;
        Gizmos.DrawLine(arrowStart, arrowTip);
        Gizmos.DrawLine(arrowTip, arrowTip - transform.forward * 0.04f + transform.right * 0.03f);
        Gizmos.DrawLine(arrowTip, arrowTip - transform.forward * 0.04f - transform.right * 0.03f);

#if UNITY_EDITOR
        if (showSceneLabel && (isSelected || Application.isPlaying))
        {
            string label;
            if (Application.isPlaying && HasInstalledContainer)
            {
                label = NeedsReplacement
                    ? $"{RequiredIngredient}: EMPTY (Remove to replace)"
                    : $"{RequiredIngredient}: {InstalledContainer.ObjectName} ({RemainingAmount:0.##}/{MaxAmount:0.##})";
            }
            else
            {
                label = $"{RequiredIngredient} Slot (Empty)";
            }

            UnityEditor.Handles.Label(origin + transform.up * 0.12f, label);
        }
#endif
    }
}
