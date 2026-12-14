using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Non-interactable disposal object that accepts empty Packages (and optionally empty IngredientContainers)
/// when held by a player, despawning them on the server and optionally crediting a recycling reward.
/// </summary>
[RequireComponent(typeof(NetworkObject))]
[RequireComponent(typeof(Collider))]
public class TrashCan : NetworkBehaviour
{
    [Header("Recycling Reward")]
    [SerializeField] private BarEconomyManager economyManager;
    [Min(0f)][SerializeField] private float emptyPackageReward = 0f;
    [Min(0f)][SerializeField] private float emptyContainerReward = 0f;

    [Header("Disposal Rules")]
    [SerializeField] private bool allowEmptyIngredientContainers = true;

    private Collider trashCollider;

    public float EmptyPackageReward => emptyPackageReward;

    private void Awake()
    {
        trashCollider = GetComponent<Collider>();
    }

    private void OnValidate()
    {
        if (float.IsNaN(emptyPackageReward) || float.IsInfinity(emptyPackageReward))
            emptyPackageReward = 0f;
        emptyPackageReward = Mathf.Max(0f, Mathf.Round(emptyPackageReward * 100f) / 100f);

        if (float.IsNaN(emptyContainerReward) || float.IsInfinity(emptyContainerReward))
            emptyContainerReward = 0f;
        emptyContainerReward = Mathf.Max(0f, Mathf.Round(emptyContainerReward * 100f) / 100f);
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        if (IsServer && economyManager == null)
        {
            economyManager = FindFirstObjectByType<BarEconomyManager>();
        }
    }

    /// <summary>
    /// Returns true if the given held PickupItem is eligible to be recycled/trashed here.
    /// </summary>
    public bool CanDispose(PickupItem item)
    {
        if (item == null || !item.IsSpawned)
            return false;

        if (item is Package package)
            return package.CanBeRecycled;

        if (allowEmptyIngredientContainers && item is IngredientContainer container)
            return container.IsEmpty;

        return false;
    }

    /// <summary>
    /// Requests recycling/disposing the player's currently held item on the server.
    /// </summary>
    public void RequestDisposeHeldItem(FPSPlayerController player)
    {
        if (!IsSpawned || player == null || !player.IsSpawned || !player.IsOwner)
            return;

        PickupItem heldItem = player.CurrentlyHeldItem;
        if (!CanDispose(heldItem))
            return;

        RequestDisposeHeldItemRpc(player.NetworkObjectId, heldItem.NetworkObjectId);
    }

    [Rpc(SendTo.Server)]
    private void RequestDisposeHeldItemRpc(ulong playerObjectId, ulong itemObjectId, RpcParams rpcParams = default)
    {
        if (!IsServer || !IsSpawned)
            return;

        ulong senderId = rpcParams.Receive.SenderClientId;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(playerObjectId, out NetworkObject playerNetObj))
            return;

        FPSPlayerController player = playerNetObj.GetComponent<FPSPlayerController>();
        if (player == null || !player.IsSpawned || player.OwnerClientId != senderId)
            return;

        Vector3 referencePoint = trashCollider != null
            ? trashCollider.ClosestPoint(player.transform.position)
            : transform.position;

        float maxDistance = player.InteractRange + 1.5f;
        if ((player.transform.position - referencePoint).sqrMagnitude > maxDistance * maxDistance)
            return;

        if (!NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(itemObjectId, out NetworkObject itemNetObj))
            return;

        if (!itemNetObj.TryGetComponent(out PickupItem item) || !item.IsSpawned)
            return;

        if (!item.IsHeldBy(senderId) || player.CurrentlyHeldItem != item)
            return;

        if (!CanDispose(item))
            return;

        float reward = GetRewardForItem(item);
        string itemName = item.ObjectName;

        // Despawn first so duplicate RPCs cannot double-reward.
        if (itemNetObj.InScenePlaced)
        {
            HideDisposedSceneItemRpc(itemNetObj.NetworkObjectId);
            itemNetObj.Despawn(false);
        }
        else
        {
            itemNetObj.Despawn(true);
        }

        if (reward > 0f)
        {
            if (economyManager == null)
                economyManager = FindFirstObjectByType<BarEconomyManager>();

            if (economyManager != null)
            {
                economyManager.ServerModifyBalance(reward);
            }
        }

        Debug.Log($"[TrashCan] Recycled '{itemName}' | Reward: +{reward:0.00}€", this);
    }

    [Rpc(SendTo.Everyone)]
    private void HideDisposedSceneItemRpc(ulong itemObjectId)
    {
        if (NetworkManager.SpawnManager.SpawnedObjects.TryGetValue(itemObjectId, out NetworkObject netObj))
        {
            netObj.gameObject.SetActive(false);
        }
    }

    private float GetRewardForItem(PickupItem item)
    {
        if (item is Package)
            return emptyPackageReward;

        if (item is IngredientContainer)
            return emptyContainerReward;

        return 0f;
    }
}
