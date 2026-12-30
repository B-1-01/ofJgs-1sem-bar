using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

public class PeanutsStation : Interactable, IPlacementTarget
{
    private const float Epsilon = 0.001f;
    private static readonly HashSet<PeanutsStation> ActiveStations = new();

    [Header("Dispenser Setup")]
    [SerializeField] private Transform bowlRestPoint;
    [Min(0.05f)]
    [SerializeField] private float detectionRadius = 0.35f;
    [Min(1f)]
    [SerializeField] private float dispenseAmountGrams = 100f;

    [Header("Peanut Storage")]
    [SerializeField] private StationIngredientSlot peanutSupplySlot;
    [SerializeField] private ProductDefinition peanutSackProduct;
    [Min(1f)]
    [SerializeField] private float capacityMultiplier = 1.25f;
    [Min(1f)]
    [SerializeField] private float fallbackMaxStoredGrams = 1250f;

    [Header("Live Readouts (Inspector Debug)")]
    [SerializeField] private float debugStoredPeanutsGrams;
    [SerializeField] private float debugMaxStoredPeanutsGrams;
    [SerializeField] private float debugInstalledSackRemainingGrams;

    private readonly NetworkVariable<float> storedPeanutsGrams = new(
        0f,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<float> maxStoredPeanutsGrams = new(
        0f,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    public static IReadOnlyCollection<PeanutsStation> AllActiveStations => ActiveStations;

    public Transform BowlRestPoint => bowlRestPoint;
    public float DispenseAmountGrams => dispenseAmountGrams;

    public StationIngredientSlot PeanutSupplySlot => peanutSupplySlot;
    public ProductDefinition PeanutSackProduct => peanutSackProduct != null
        ? peanutSackProduct
        : (peanutSupplySlot != null ? peanutSupplySlot.RequiredProduct : null);
    public IngredientContainer InstalledSack => peanutSupplySlot != null ? peanutSupplySlot.InstalledContainer : null;
    public bool HasInstalledSack => peanutSupplySlot != null && peanutSupplySlot.HasInstalledContainer;
    public bool NeedsSackRemoval => peanutSupplySlot != null && peanutSupplySlot.NeedsReplacement;

    public float StoredPeanutsGrams => storedPeanutsGrams.Value;
    public float MaxStoredPeanutsGrams => maxStoredPeanutsGrams.Value;
    public float FillRatio => maxStoredPeanutsGrams.Value > 0f
        ? Mathf.Clamp01(storedPeanutsGrams.Value / maxStoredPeanutsGrams.Value)
        : 0f;
    public bool HasEnoughPeanutsToDispense => storedPeanutsGrams.Value + Epsilon >= dispenseAmountGrams;

    public event Action<PeanutsStation, PeanutBowl, float> PeanutsDispensed;
    public event Action<PeanutsStation, float, float> StoredPeanutsChanged;

    // Lifecycle

    protected override void Awake()
    {
        base.Awake();
        ResolveSupplySlot();
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        ActiveStations.Add(this);
        ResolveSupplySlot();

        if (IsServer)
        {
            maxStoredPeanutsGrams.Value = ResolveConfiguredMaxCapacity();
            storedPeanutsGrams.Value = Mathf.Clamp(storedPeanutsGrams.Value, 0f, maxStoredPeanutsGrams.Value);
        }

        storedPeanutsGrams.OnValueChanged += HandleStoredPeanutsChanged;
        maxStoredPeanutsGrams.OnValueChanged += HandleMaxStoredPeanutsChanged;

        if (peanutSupplySlot != null)
            peanutSupplySlot.InstalledContainerChanged += HandleSupplySlotChanged;

        if (IsServer)
            ServerTransferFromInstalledSack();

        UpdateDebugReadouts();
    }

    public override void OnNetworkDespawn()
    {
        ActiveStations.Remove(this);
        storedPeanutsGrams.OnValueChanged -= HandleStoredPeanutsChanged;
        maxStoredPeanutsGrams.OnValueChanged -= HandleMaxStoredPeanutsChanged;

        if (peanutSupplySlot != null)
            peanutSupplySlot.InstalledContainerChanged -= HandleSupplySlotChanged;

        base.OnNetworkDespawn();
    }

    private void ResolveSupplySlot()
    {
        if (peanutSupplySlot != null)
            return;

        peanutSupplySlot = GetComponentInChildren<StationIngredientSlot>();

        // Button may be a child of the machine root while the top slot is a sibling
        if (peanutSupplySlot == null && NetworkObject != null)
            peanutSupplySlot = NetworkObject.GetComponentInChildren<StationIngredientSlot>();
    }

    private float ResolveConfiguredMaxCapacity()
    {
        ProductDefinition sackDef = peanutSackProduct;
        if (sackDef == null && peanutSupplySlot != null)
            sackDef = peanutSupplySlot.RequiredProduct;

        if (sackDef != null && sackDef.InitialContentAmount > 0f)
            return Mathf.Round(sackDef.InitialContentAmount * capacityMultiplier * 100f) / 100f;

        return Mathf.Max(1f, fallbackMaxStoredGrams);
    }

    // Bowl Placement

    public bool CanAcceptHeldItem(PickupItem item) => CanAcceptBowl(item);

    public bool TryGetPreview(PickupItem item, out GameObject previewSource, out Vector3 worldPos, out Quaternion worldRot)
    {
        previewSource = item != null ? item.gameObject : null;
        return TryGetBowlPlacementPose(item, out worldPos, out worldRot);
    }

    public void RequestPlaceHeldItem(FPSPlayerController player) => RequestPlaceBowl(player);

    public bool CanAcceptBowl(PickupItem item)
    {
        if (!IsSpawned || bowlRestPoint == null)
            return false;

        if (item is not PeanutBowl bowl || !bowl.IsSpawned || !bowl.CanPrepare)
            return false;

        return FindBowlOnRestPoint() == null;
    }

    public bool TryGetBowlPlacementPose(PickupItem item, out Vector3 worldPos, out Quaternion worldRot)
    {
        worldPos = Vector3.zero;
        worldRot = Quaternion.identity;

        if (!CanAcceptBowl(item))
            return false;

        float bottomOffset = PlacementUtility.GetBottomOffset(item);
        worldPos = bowlRestPoint.position + bowlRestPoint.up * bottomOffset;
        worldRot = bowlRestPoint.rotation;
        return true;
    }

    public void RequestPlaceBowl(FPSPlayerController player)
    {
        if (!IsSpawned || player == null || !player.HasHeldItem)
            return;

        if (!CanAcceptBowl(player.CurrentlyHeldItem))
            return;

        RequestPlaceBowlRpc(player.NetworkObjectId, player.CurrentlyHeldItem.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestPlaceBowlRpc(ulong playerNetworkObjectId, ulong bowlNetworkObjectId, RpcParams rpcParams = default)
    {
        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerNetworkObjectId, out NetworkObject playerNetObj))
            return;

        FPSPlayerController player = playerNetObj.GetComponent<FPSPlayerController>();
        if (player == null || player.OwnerClientId != senderId)
            return;

        float maxRange = player.InteractRange;
        float sqrDist = (player.transform.position - transform.position).sqrMagnitude;
        if (sqrDist > (maxRange * maxRange) + 2f)
            return;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(bowlNetworkObjectId, out NetworkObject bowlNetObj))
            return;

        PeanutBowl bowl = bowlNetObj.GetComponent<PeanutBowl>();
        if (bowl == null || !bowl.IsHeldBy(senderId))
            return;

        if (!TryGetBowlPlacementPose(bowl, out Vector3 placePos, out Quaternion placeRot))
            return;

        bowl.ServerPlaceAt(placePos, placeRot, makeKinematic: true);
    }

    // Interaction

    public override bool CanInteract(FPSPlayerController player)
    {
        return IsSpawned && player != null && !player.HasHeldItem;
    }

    public override void Interact(FPSPlayerController player)
    {
        if (!CanInteract(player))
            return;

        RequestDispenseRpc(player.NetworkObjectId);
    }

    // Server Dispense & Refill

    [Rpc(SendTo.Server)]
    private void RequestDispenseRpc(ulong playerNetworkObjectId, RpcParams rpcParams = default)
    {
        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerNetworkObjectId, out NetworkObject playerNetObj))
            return;

        FPSPlayerController player = playerNetObj.GetComponent<FPSPlayerController>();
        if (player == null || player.OwnerClientId != senderId || player.HasHeldItem)
            return;

        float maxRange = player.InteractRange;
        float sqrDist = (player.transform.position - transform.position).sqrMagnitude;
        if (sqrDist > (maxRange * maxRange) + 2f)
            return;

        PeanutBowl bowl = FindBowlOnRestPoint();
        if (bowl == null)
        {
            Debug.Log("[PeanutsStation] No bowl detected on rest point.", this);
            return;
        }

        if (!bowl.CanPrepare)
        {
            Debug.Log("[PeanutsStation] Bowl is dirty or unavailable.", this);
            return;
        }

        if (bowl.IsFull)
        {
            Debug.Log("[PeanutsStation] Bowl is already full.", this);
            return;
        }

        // Top up from any sack sitting on the machine before checking stock
        ServerTransferFromInstalledSack();

        float requiredGrams = Mathf.Min(dispenseAmountGrams, bowl.RemainingCapacityGrams);
        if (requiredGrams <= Epsilon)
            return;

        if (storedPeanutsGrams.Value + Epsilon < requiredGrams)
        {
            Debug.Log(
                $"[PeanutsStation] Not enough peanuts in machine " +
                $"({storedPeanutsGrams.Value:0.##}g / {requiredGrams:0.##}g needed).",
                this);
            return;
        }

        float addedGrams = bowl.ServerAddPeanuts(requiredGrams);
        if (addedGrams <= 0f)
            return;

        float nextStored = storedPeanutsGrams.Value - addedGrams;
        storedPeanutsGrams.Value = nextStored <= Epsilon ? 0f : nextStored;

        // Immediately pull any remaining peanuts from a sack still on top
        ServerTransferFromInstalledSack();

        Debug.Log(
            $"[PeanutsStation] Dispensed {addedGrams:0.##}g peanuts into '{bowl.ObjectName}' | " +
            $"Machine stock: {storedPeanutsGrams.Value:0.##}/{maxStoredPeanutsGrams.Value:0.##}g",
            this);

        PeanutsDispensed?.Invoke(this, bowl, addedGrams);
    }

    private void ServerTransferFromInstalledSack()
    {
        if (!IsServer || !IsSpawned || peanutSupplySlot == null)
            return;

        IngredientContainer sack = peanutSupplySlot.InstalledContainer;
        if (sack == null || sack.IsEmpty || sack.IngredientType != IngredientType.Peanuts)
            return;

        // Match machine capacity to 125% of the sack size
        if (sack.MaxAmount > 0f)
        {
            float targetMax = Mathf.Round(sack.MaxAmount * capacityMultiplier * 100f) / 100f;
            if (!Mathf.Approximately(maxStoredPeanutsGrams.Value, targetMax))
                maxStoredPeanutsGrams.Value = targetMax;
        }

        float spaceAvailable = Mathf.Max(0f, maxStoredPeanutsGrams.Value - storedPeanutsGrams.Value);
        if (spaceAvailable <= Epsilon)
            return;

        float transferred = sack.ServerConsume(spaceAvailable);
        if (transferred <= 0f)
            return;

        storedPeanutsGrams.Value = Mathf.Clamp(
            storedPeanutsGrams.Value + transferred,
            0f,
            maxStoredPeanutsGrams.Value);

        UpdateDebugReadouts();

        Debug.Log(
            $"[PeanutsStation] Refilled +{transferred:0.##}g from '{sack.ObjectName}' | " +
            $"Machine: {storedPeanutsGrams.Value:0.##}/{maxStoredPeanutsGrams.Value:0.##}g | " +
            $"Sack left: {sack.RemainingAmount:0.##}g",
            this);
    }

    private PeanutBowl FindBowlOnRestPoint()
    {
        if (bowlRestPoint == null)
            return null;

        Collider[] hits = Physics.OverlapSphere(bowlRestPoint.position, detectionRadius);
        PeanutBowl closestBowl = null;
        float closestSqrDist = float.MaxValue;

        for (int i = 0; i < hits.Length; i++)
        {
            PeanutBowl bowl = hits[i].GetComponentInParent<PeanutBowl>();
            if (bowl == null || !bowl.IsSpawned || bowl.IsHeld || bowl.IsBeingConsumed)
                continue;

            float sqrDist = (bowl.transform.position - bowlRestPoint.position).sqrMagnitude;
            if (sqrDist < closestSqrDist)
            {
                closestSqrDist = sqrDist;
                closestBowl = bowl;
            }
        }

        return closestBowl;
    }

    // Sync Callbacks

    private void HandleSupplySlotChanged(StationIngredientSlot slot, IngredientContainer container)
    {
        if (IsServer && container != null)
            ServerTransferFromInstalledSack();

        UpdateDebugReadouts();
    }

    private void HandleStoredPeanutsChanged(float previous, float current)
    {
        UpdateDebugReadouts();
        StoredPeanutsChanged?.Invoke(this, previous, current);
    }

    private void HandleMaxStoredPeanutsChanged(float previous, float current)
    {
        UpdateDebugReadouts();
    }

    private void UpdateDebugReadouts()
    {
        debugStoredPeanutsGrams = storedPeanutsGrams.Value;
        debugMaxStoredPeanutsGrams = maxStoredPeanutsGrams.Value;
        debugInstalledSackRemainingGrams = InstalledSack != null ? InstalledSack.RemainingAmount : 0f;
    }

    // Gizmos

    private void OnDrawGizmosSelected()
    {
        if (bowlRestPoint == null)
            return;

        Gizmos.color = new Color(0.85f, 0.65f, 0.25f, 0.35f);
        Gizmos.DrawSphere(bowlRestPoint.position, detectionRadius);
        Gizmos.color = new Color(0.85f, 0.65f, 0.25f, 0.9f);
        Gizmos.DrawWireSphere(bowlRestPoint.position, detectionRadius);
    }
}
