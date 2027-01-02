using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

// Multi-ingredient auto-organizing rack for CocktailPrepStation (works like ShelfSection, but holds mixed cocktail ingredients)
[RequireComponent(typeof(BoxCollider))]
public class CocktailIngredientRack : NetworkBehaviour, IPlacementTarget
{
    private static readonly HashSet<CocktailIngredientRack> ActiveRacks = new();

    [Header("Rack Layout")]
    [Min(1)]
    [SerializeField] private int maxSlots = 6;
    [Min(0f)]
    [SerializeField] private float edgePadding = 0.04f;
    [SerializeField] private bool alignRotationToRack = true;

    [Header("Ingredient Filtering")]
    [SerializeField] private bool allowOnlyUniqueIngredients = true;
    // Leave empty to accept any cocktail ingredient (excludes Beer, BeerFoam, Peanuts)
    [SerializeField] private List<IngredientType> allowedIngredients = new();

    [Header("Live Readouts (Inspector Debug)")]
    [SerializeField] private int debugOccupiedSlots;
    [SerializeField] private int debugMaxSlots;

    [Header("Visualization")]
    [SerializeField] private bool alwaysShowGizmos = true;
    [SerializeField] private bool showSceneLabel = true;

    private static readonly Color EmptyColor = new(0.2f, 0.9f, 0.4f, 0.35f);
    private static readonly Color PartialColor = new(0.2f, 0.7f, 1f, 0.4f);
    private static readonly Color FullColor = new(1f, 0.65f, 0.2f, 0.45f);

    private BoxCollider rackCollider;
    private Station parentStation;

    // Fixed-length list (size = maxSlots); default entry means that slot is empty
    private readonly NetworkList<NetworkObjectReference> slotContainerRefs = new();
    private readonly List<IngredientContainer> serverSlotOccupants = new();

    public BoxCollider RackCollider
    {
        get
        {
            if (rackCollider == null)
                rackCollider = GetComponent<BoxCollider>();
            return rackCollider;
        }
    }

    public Vector3 SurfaceOriginWorld
    {
        get
        {
            BoxCollider box = RackCollider;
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
            BoxCollider box = RackCollider;
            if (box == null)
                return new Vector2(0.8f, 0.4f);

            Vector3 lossy = transform.lossyScale;
            return new Vector2(
                Mathf.Max(0.05f, Mathf.Abs(box.size.x * lossy.x)),
                Mathf.Max(0.05f, Mathf.Abs(box.size.z * lossy.z)));
        }
    }

    public int MaxSlots => Mathf.Max(1, maxSlots);
    public int OccupiedCount => CountOccupiedSlots();
    public bool IsFull => OccupiedCount >= MaxSlots;

    public event Action<CocktailIngredientRack, IngredientContainer, bool> RackContentsChanged;

    public static CocktailIngredientRack FindRackContaining(PickupItem item)
    {
        if (item == null || !item.IsSpawned)
            return null;

        if (item.CurrentIngredientRack != null)
            return item.CurrentIngredientRack;

        ulong targetId = item.NetworkObjectId;
        foreach (CocktailIngredientRack rack in ActiveRacks)
        {
            if (rack != null && rack.IsSpawned && rack.ContainsNetworkObjectId(targetId))
                return rack;
        }

        return null;
    }

    // Lifecycle

    private void Reset()
    {
        BoxCollider box = GetComponent<BoxCollider>();
        if (box != null)
        {
            box.size = new Vector3(0.9f, 0.35f, 0.35f);
            box.center = new Vector3(0f, 0.175f, 0f);
            box.isTrigger = false;
        }
    }

    private bool IsParentStationInUse => parentStation != null && parentStation.IsInUse;

    private void Awake()
    {
        rackCollider = GetComponent<BoxCollider>();
        parentStation = GetComponentInParent<Station>();
    }

    private void OnValidate()
    {
        maxSlots = Mathf.Max(1, maxSlots);
        edgePadding = Mathf.Max(0f, edgePadding);
        debugMaxSlots = maxSlots;
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        ActiveRacks.Add(this);

        if (IsServer)
        {
            slotContainerRefs.Clear();
            serverSlotOccupants.Clear();

            int count = MaxSlots;
            for (int i = 0; i < count; i++)
            {
                slotContainerRefs.Add(default);
                serverSlotOccupants.Add(null);
            }
        }

        slotContainerRefs.OnListChanged += HandleSlotRefsChanged;
        UpdateDebugReadouts();
    }

    public override void OnNetworkDespawn()
    {
        ActiveRacks.Remove(this);
        slotContainerRefs.OnListChanged -= HandleSlotRefsChanged;

        if (IsServer)
        {
            for (int i = 0; i < serverSlotOccupants.Count; i++)
            {
                UnsubscribeServerItem(serverSlotOccupants[i]);
                serverSlotOccupants[i] = null;
            }
        }

        base.OnNetworkDespawn();
    }

    // Queries

    public bool Contains(IngredientContainer container)
    {
        if (container == null || !container.IsSpawned)
            return false;

        return ContainsNetworkObjectId(container.NetworkObjectId);
    }

    public bool ContainsNetworkObjectId(ulong networkObjectId)
    {
        for (int i = 0; i < slotContainerRefs.Count; i++)
        {
            if (slotContainerRefs[i].TryGet(out NetworkObject netObj) &&
                netObj != null &&
                netObj.NetworkObjectId == networkObjectId)
            {
                return true;
            }
        }

        return false;
    }

    public bool HasIngredientType(IngredientType ingredient)
    {
        if (ingredient == IngredientType.None)
            return false;

        for (int i = 0; i < slotContainerRefs.Count; i++)
        {
            IngredientContainer container = GetContainerAtSlot(i);
            if (container != null && container.IngredientType == ingredient)
                return true;
        }

        return false;
    }

    public IngredientContainer GetContainerForIngredient(IngredientType ingredient)
    {
        if (ingredient == IngredientType.None)
            return null;

        for (int i = 0; i < slotContainerRefs.Count; i++)
        {
            IngredientContainer container = GetContainerAtSlot(i);
            if (container != null && container.IngredientType == ingredient)
                return container;
        }

        return null;
    }

    public IngredientContainer GetContainerAtSlot(int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= slotContainerRefs.Count)
            return null;

        if (slotContainerRefs[slotIndex].TryGet(out NetworkObject netObj) && netObj != null)
            return netObj.GetComponent<IngredientContainer>();

        return null;
    }

    public bool IsIngredientAllowed(IngredientType ingredient)
    {
        if (ingredient == IngredientType.None)
            return false;

        if (allowedIngredients != null && allowedIngredients.Count > 0)
            return allowedIngredients.Contains(ingredient);

        // Default: accept any cocktail ingredient, exclude beer tap & peanut station items
        return ingredient != IngredientType.Beer &&
               ingredient != IngredientType.BeerFoam &&
               ingredient != IngredientType.Peanuts;
    }

    // IPlacementTarget

    public bool CanAcceptHeldItem(PickupItem item)
    {
        if (!IsSpawned || IsParentStationInUse || item is not IngredientContainer container || !container.IsSpawned)
            return false;

        if (container.IsEmpty)
            return false;

        if (!IsIngredientAllowed(container.IngredientType))
            return false;

        if (Contains(container))
            return false;

        if (allowOnlyUniqueIngredients && HasIngredientType(container.IngredientType))
            return false;

        return FindFirstFreeSlot() >= 0;
    }

    public bool TryGetPreview(PickupItem item, out GameObject previewSource, out Vector3 worldPos, out Quaternion worldRot)
    {
        previewSource = item != null ? item.gameObject : null;
        worldPos = SurfaceOriginWorld;
        worldRot = alignRotationToRack
            ? transform.rotation
            : (item != null ? item.transform.rotation : transform.rotation);

        if (!CanAcceptHeldItem(item))
            return false;

        int slotIndex = FindFirstFreeSlot();
        if (slotIndex < 0)
            return false;

        Vector3 surfacePos = CalculateSlotWorldPosition(slotIndex);
        float bottomOffset = PlacementUtility.GetBottomOffset(item);
        worldPos = surfacePos + transform.up * bottomOffset;
        return true;
    }

    public void RequestPlaceHeldItem(FPSPlayerController player)
    {
        if (!IsSpawned || player == null || !player.IsSpawned || !player.IsOwner)
            return;

        PickupItem heldItem = player.CurrentlyHeldItem;
        if (!CanAcceptHeldItem(heldItem))
            return;

        RequestInstallHeldItemRpc(player.NetworkObjectId, heldItem.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestInstallHeldItemRpc(ulong playerObjectId, ulong itemObjectId, RpcParams rpcParams = default)
    {
        if (!IsServer || !IsSpawned)
            return;

        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerObjectId, out NetworkObject playerNetObj))
            return;

        FPSPlayerController player = playerNetObj.GetComponent<FPSPlayerController>();
        if (player == null || !player.IsSpawned || player.OwnerClientId != senderId)
            return;

        Vector3 referencePoint = RackCollider != null
            ? RackCollider.ClosestPoint(player.transform.position)
            : SurfaceOriginWorld;

        float maxDistance = player.InteractRange + 1.5f;
        if ((player.transform.position - referencePoint).sqrMagnitude > maxDistance * maxDistance)
            return;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(itemObjectId, out NetworkObject itemNetObj))
            return;

        if (!itemNetObj.TryGetComponent(out IngredientContainer container) || !container.IsSpawned)
            return;

        if (!container.IsHeldBy(senderId) || player.CurrentlyHeldItem != container)
            return;

        ServerTryInstallItem(container);
    }

    // Server Storage Operations

    public bool ServerTryInstallItem(IngredientContainer container)
    {
        if (!IsServer || !IsSpawned || container == null || !container.IsSpawned)
            return false;

        CleanupStaleServerSlots();

        if (!CanAcceptHeldItem(container))
            return false;

        int slotIndex = FindFirstFreeSlot();
        if (slotIndex < 0)
            return false;

        if (container.CurrentShelfSection != null)
            container.ServerSetShelfSection(null);

        if (container.CurrentStationSlot != null)
            container.ServerSetStationSlot(null);

        if (container.CurrentIngredientRack != null && container.CurrentIngredientRack != this)
            container.ServerSetIngredientRack(null);

        Quaternion targetRot = alignRotationToRack
            ? transform.rotation
            : container.transform.rotation;

        Vector3 surfacePos = CalculateSlotWorldPosition(slotIndex);
        float bottomOffset = PlacementUtility.GetBottomOffset(container);
        Vector3 placePos = surfacePos + transform.up * bottomOffset;

        container.ServerPlaceAt(placePos, targetRot, makeKinematic: true);

        serverSlotOccupants[slotIndex] = container;
        container.HolderChanged += HandleInstalledItemHolderChanged;
        container.Despawning += HandleInstalledItemDespawning;
        container.ServerSetIngredientRack(this);

        slotContainerRefs[slotIndex] = new NetworkObjectReference(container.NetworkObject);
        UpdateDebugReadouts();

        Debug.Log(
            $"[CocktailIngredientRack] Installed '{container.ObjectName}' ({container.IngredientType}) " +
            $"in slot {slotIndex + 1}/{MaxSlots} ({container.RemainingAmount:0.##}/{container.MaxAmount:0.##})",
            this);

        RackContentsChanged?.Invoke(this, container, true);
        return true;
    }

    public bool ServerTryRemoveItem(PickupItem item)
    {
        if (!IsServer || !IsSpawned || item == null)
            return false;

        for (int i = 0; i < serverSlotOccupants.Count; i++)
        {
            if (serverSlotOccupants[i] != item)
                continue;

            IngredientContainer removed = serverSlotOccupants[i];
            UnsubscribeServerItem(removed);
            serverSlotOccupants[i] = null;

            if (i < slotContainerRefs.Count)
                slotContainerRefs[i] = default;

            if (item.CurrentIngredientRack == this)
                item.ServerSetIngredientRack(null);

            UpdateDebugReadouts();

            Debug.Log(
                $"[CocktailIngredientRack] Removed '{removed.ObjectName}' ({removed.IngredientType}) from slot {i + 1}/{MaxSlots}.",
                this);

            RackContentsChanged?.Invoke(this, removed, false);
            return true;
        }

        return false;
    }

    // Slot Layout (matches ShelfSection bottom-face back-to-front, left-to-right packing)

    public Vector3 CalculateSlotWorldPosition(int slotIndex)
    {
        Vector3 origin = SurfaceOriginWorld;
        int totalSlots = MaxSlots;
        slotIndex = Mathf.Clamp(slotIndex, 0, totalSlots - 1);

        if (totalSlots == 1)
            return origin;

        GetUsableDimensions(out float usableWidth, out float usableDepth);
        GetGridDimensions(totalSlots, usableWidth, usableDepth, out int cols, out int rows);

        int col = slotIndex % cols;
        int row = slotIndex / cols;

        float cellWidth = usableWidth / cols;
        float cellDepth = usableDepth / rows;

        // Facing the front arrow (+forward pointing toward player):
        // +right is player's left; -forward is the back row
        float localX = (usableWidth * 0.5f) - (cellWidth * (col + 0.5f));
        float localZ = (-usableDepth * 0.5f) + (cellDepth * (row + 0.5f));

        return origin + transform.right * localX + transform.forward * localZ;
    }

    private void GetUsableDimensions(out float usableWidth, out float usableDepth)
    {
        Vector2 size = SurfaceSize;
        usableWidth = Mathf.Max(0.05f, size.x - edgePadding * 2f);
        usableDepth = Mathf.Max(0.05f, size.y - edgePadding * 2f);
    }

    private static void GetGridDimensions(int totalSlots, float usableWidth, float usableDepth, out int cols, out int rows)
    {
        float aspect = usableWidth / Mathf.Max(0.01f, usableDepth);
        cols = Mathf.Clamp(Mathf.RoundToInt(Mathf.Sqrt(totalSlots * aspect)), 1, totalSlots);
        rows = Mathf.CeilToInt((float)totalSlots / cols);
    }

    private int FindFirstFreeSlot()
    {
        if (IsServer)
        {
            for (int i = 0; i < serverSlotOccupants.Count; i++)
            {
                if (serverSlotOccupants[i] == null)
                    return i;
            }
            return -1;
        }

        for (int i = 0; i < slotContainerRefs.Count; i++)
        {
            if (!slotContainerRefs[i].TryGet(out NetworkObject netObj) || netObj == null)
                return i;
        }

        return -1;
    }

    private int CountOccupiedSlots()
    {
        int count = 0;
        for (int i = 0; i < slotContainerRefs.Count; i++)
        {
            if (slotContainerRefs[i].TryGet(out NetworkObject netObj) && netObj != null)
                count++;
        }
        return count;
    }

    private void CleanupStaleServerSlots()
    {
        if (!IsServer)
            return;

        for (int i = 0; i < serverSlotOccupants.Count; i++)
        {
            IngredientContainer occ = serverSlotOccupants[i];
            if (occ == null)
                continue;

            if (!occ.IsSpawned || occ.IsHeld)
            {
                UnsubscribeServerItem(occ);
                serverSlotOccupants[i] = null;
                if (i < slotContainerRefs.Count)
                    slotContainerRefs[i] = default;
            }
        }
    }

    private void UnsubscribeServerItem(IngredientContainer item)
    {
        if (item == null)
            return;

        item.HolderChanged -= HandleInstalledItemHolderChanged;
        item.Despawning -= HandleInstalledItemDespawning;
    }

    private void HandleInstalledItemHolderChanged(PickupItem item, ulong previousHolder, ulong newHolder)
    {
        if (!IsServer || !IsSpawned || item == null)
            return;

        if (newHolder != ulong.MaxValue)
            ServerTryRemoveItem(item);
    }

    private void HandleInstalledItemDespawning(PickupItem item)
    {
        if (!IsServer || !IsSpawned || item == null)
            return;

        ServerTryRemoveItem(item);
    }

    private void HandleSlotRefsChanged(NetworkListEvent<NetworkObjectReference> changeEvent)
    {
        UpdateDebugReadouts();
    }

    private void UpdateDebugReadouts()
    {
        debugOccupiedSlots = OccupiedCount;
        debugMaxSlots = MaxSlots;
    }

    // Gizmos

    private void OnDrawGizmos()
    {
        if (!alwaysShowGizmos)
            return;

        DrawRackGizmos(isSelected: false);
    }

    private void OnDrawGizmosSelected()
    {
        DrawRackGizmos(isSelected: true);
    }

    private void DrawRackGizmos(bool isSelected)
    {
        Vector3 origin = SurfaceOriginWorld;
        Vector2 size = SurfaceSize;

        Color stateColor = !Application.isPlaying || OccupiedCount == 0
            ? EmptyColor
            : (IsFull ? FullColor : PartialColor);

        Color fillColor = new(stateColor.r, stateColor.g, stateColor.b, isSelected ? stateColor.a : stateColor.a * 0.45f);
        Color wireColor = new(stateColor.r, stateColor.g, stateColor.b, isSelected ? 1f : 0.7f);

        Matrix4x4 oldMatrix = Gizmos.matrix;
        Gizmos.matrix = Matrix4x4.TRS(origin, transform.rotation, Vector3.one);

        Gizmos.color = fillColor;
        Gizmos.DrawCube(Vector3.zero, new Vector3(size.x, 0.01f, size.y));

        Gizmos.color = wireColor;
        Gizmos.DrawWireCube(Vector3.zero, new Vector3(size.x, 0.01f, size.y));

        Gizmos.matrix = oldMatrix;

        // Forward arrow so facing direction is clear
        Vector3 arrowStart = origin + transform.up * 0.015f;
        float arrowLength = Mathf.Min(0.22f, size.y * 0.45f);
        Vector3 arrowTip = arrowStart + transform.forward * arrowLength;
        Gizmos.color = wireColor;
        Gizmos.DrawLine(arrowStart, arrowTip);
        Gizmos.DrawLine(arrowTip, arrowTip - transform.forward * 0.045f + transform.right * 0.03f);
        Gizmos.DrawLine(arrowTip, arrowTip - transform.forward * 0.045f - transform.right * 0.03f);

        // Draw every auto-organized slot cell
        int totalSlots = MaxSlots;
        GetUsableDimensions(out float usableWidth, out float usableDepth);
        GetGridDimensions(totalSlots, usableWidth, usableDepth, out int cols, out int rows);
        float cellW = (usableWidth / cols) * 0.88f;
        float cellD = (usableDepth / rows) * 0.88f;

        for (int i = 0; i < totalSlots; i++)
        {
            Vector3 slotPos = CalculateSlotWorldPosition(i) + transform.up * 0.015f;
            bool occupied = Application.isPlaying && GetContainerAtSlot(i) != null;

            Gizmos.matrix = Matrix4x4.TRS(slotPos, transform.rotation, Vector3.one);
            Gizmos.color = occupied ? FullColor : new Color(1f, 0.9f, 0.25f, isSelected ? 0.95f : 0.55f);
            Gizmos.DrawWireCube(Vector3.zero, new Vector3(cellW, 0.015f, cellD));
            Gizmos.matrix = oldMatrix;
        }

#if UNITY_EDITOR
        if (showSceneLabel && (isSelected || Application.isPlaying))
        {
            string label = Application.isPlaying
                ? $"Cocktail Rack ({OccupiedCount}/{MaxSlots})"
                : $"Cocktail Rack (Max {MaxSlots})";

            UnityEditor.Handles.Label(origin + transform.up * 0.12f, label);
        }
#endif
    }
}
