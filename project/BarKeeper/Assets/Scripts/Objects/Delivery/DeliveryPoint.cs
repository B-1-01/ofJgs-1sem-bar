using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

// Server-authoritative delivery dock: batches orders on a 30s resetting timer,
// spawns boxes/items 1 by 1 into typed 3D bays, and retries on cooldown when a bay is full
[RequireComponent(typeof(NetworkObject))]
public class DeliveryPoint : NetworkBehaviour
{
    private struct QueuedDeliveryItem
    {
        public ProductDefinition Product;
        public bool SpawnAsPackage;
    }

    [Header("References")]
    [SerializeField] private ProductCatalog productCatalog;
    [SerializeField] private GameObject packagePrefab;
    [SerializeField] private List<DeliveryBay> deliveryBays = new();

    [Header("Delivery Timing")]
    [Min(0f)]
    [SerializeField] private float deliveryDelaySeconds = 30f;
    [Min(0.05f)]
    [SerializeField] private float spawnIntervalSeconds = 0.25f;
    [Min(0.5f)]
    [SerializeField] private float spaceRetryCooldownSeconds = 3f;

    [Header("Editor Testing")]
    [SerializeField] private ProductDefinition testProduct;
    [Min(1)]
    [SerializeField] private int testQuantity = 1;

    [Header("Live Readouts (Inspector Debug)")]
    [SerializeField] private float debugTimerRemaining;
    [SerializeField] private int debugPendingBatchCount;
    [SerializeField] private int debugAwaitingSpawnCount;
    [SerializeField] private bool debugWaitingForSpace;

    private readonly NetworkVariable<float> deliveryTimerRemaining = new(
        0f,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<int> pendingBatchCount = new(
        0,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<int> awaitingSpawnCount = new(
        0,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<bool> isWaitingForSpace = new(
        false,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    // Server-side queues
    private readonly List<QueuedDeliveryItem> pendingBatch = new();
    private readonly List<QueuedDeliveryItem> readyToSpawn = new();

    private float nextSpawnActionTime;

    public float DeliveryTimerRemaining => deliveryTimerRemaining.Value;
    public int PendingBatchCount => pendingBatchCount.Value;
    public int AwaitingSpawnCount => awaitingSpawnCount.Value;
    public int TotalUndeliveredCount => pendingBatchCount.Value + awaitingSpawnCount.Value;
    public bool IsWaitingForSpace => isWaitingForSpace.Value;
    public bool HasActiveDelivery => TotalUndeliveredCount > 0;
    public IReadOnlyList<DeliveryBay> DeliveryBays => deliveryBays;

    // Events for future Computer UI / HUD / audio
    public event Action<ProductDefinition, int> DeliveryRequested;
    public event Action<int> DeliveryBatchArrived;
    public event Action<ProductDefinition, NetworkObject> ItemDelivered;
    public event Action DeliveryWaitingForSpace;
    public event Action AllDeliveriesCompleted;

    // Lifecycle

    private void Awake()
    {
        if (deliveryBays.Count == 0)
            GetComponentsInChildren(true, deliveryBays);
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        if (deliveryBays.Count == 0)
            GetComponentsInChildren(true, deliveryBays);

        if (IsServer)
        {
            pendingBatch.Clear();
            readyToSpawn.Clear();
            deliveryTimerRemaining.Value = 0f;
            pendingBatchCount.Value = 0;
            awaitingSpawnCount.Value = 0;
            isWaitingForSpace.Value = false;
            nextSpawnActionTime = 0f;
        }

        UpdateDebugReadouts();
    }

    private void Update()
    {
        if (!IsSpawned)
            return;

        if (IsServer)
        {
            TickDeliveryCountdown();
            TickReadyQueueSpawning();
        }

        UpdateDebugReadouts();
    }

    // Public Delivery API (Server)

    public static bool ShouldSpawnAsPackage(ProductDefinition product)
    {
        if (product == null)
            return false;

        // Multi-unit products and shelf-unpackable products arrive in Packages;
        // single-unit non-shelf items (like Beer Kegs) arrive directly as their ItemPrefab
        return product.QuantityPerPackage > 1 || product.AllowOnShelf;
    }

    public bool RequestDeliveryById(string productId, int count = 1)
    {
        if (!IsServer || !IsSpawned || string.IsNullOrWhiteSpace(productId))
            return false;

        ProductDefinition product = productCatalog != null
            ? productCatalog.FindById(productId)
            : null;

        if (product == null)
            product = ProductCatalog.FindByIdFallback(productId);

        if (product == null)
        {
            Debug.LogWarning($"[DeliveryPoint] Unknown productId '{productId}'.", this);
            return false;
        }

        return RequestDelivery(product, count);
    }

    public bool RequestDelivery(ProductDefinition product, int count = 1)
    {
        if (!IsServer || !IsSpawned)
        {
            Debug.LogWarning("[DeliveryPoint] RequestDelivery must be called on the server while spawned.", this);
            return false;
        }

        if (product == null || count <= 0)
            return false;

        bool spawnAsPackage = ShouldSpawnAsPackage(product);
        GameObject prefabToSpawn = ResolvePrefabToSpawn(product, spawnAsPackage);
        if (prefabToSpawn == null || prefabToSpawn.GetComponent<NetworkObject>() == null)
        {
            Debug.LogError(
                $"[DeliveryPoint] Missing valid networked prefab for '{product.DisplayName}' " +
                $"(spawnAsPackage: {spawnAsPackage}). Assign packagePrefab or ProductDefinition.ItemPrefab.",
                this);
            return false;
        }

        if (FindBestBayFor(product, spawnAsPackage) == null)
        {
            Debug.LogWarning(
                $"[DeliveryPoint] No compatible DeliveryBay found for '{product.DisplayName}' " +
                $"(spawnAsPackage: {spawnAsPackage}). Add a matching DeliveryBay child.",
                this);
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            pendingBatch.Add(new QueuedDeliveryItem
            {
                Product = product,
                SpawnAsPackage = spawnAsPackage
            });
        }

        pendingBatchCount.Value = pendingBatch.Count;
        // Any new request during the countdown resets the timer back to deliveryDelaySeconds
        deliveryTimerRemaining.Value = deliveryDelaySeconds;

        Debug.Log(
            $"[DeliveryPoint] Delivery requested: +{count}x '{product.DisplayName}' " +
            $"({(spawnAsPackage ? "Package" : "Direct")}) | " +
            $"Pending batch: {pendingBatch.Count} | Timer reset to {deliveryDelaySeconds:0.#}s",
            this);

        DeliveryRequested?.Invoke(product, count);
        return true;
    }

    // Countdown & Spawning Loop (Server)

    private void TickDeliveryCountdown()
    {
        if (pendingBatch.Count == 0)
            return;

        float nextTimer = Mathf.Max(0f, deliveryTimerRemaining.Value - Time.deltaTime);
        deliveryTimerRemaining.Value = nextTimer;

        if (nextTimer <= 0f)
        {
            ReleasePendingBatch();
        }
    }

    private void ReleasePendingBatch()
    {
        if (pendingBatch.Count == 0)
            return;

        int releasedCount = pendingBatch.Count;
        readyToSpawn.AddRange(pendingBatch);
        pendingBatch.Clear();

        pendingBatchCount.Value = 0;
        deliveryTimerRemaining.Value = 0f;
        awaitingSpawnCount.Value = readyToSpawn.Count;
        nextSpawnActionTime = Mathf.Min(nextSpawnActionTime, Time.time);

        Debug.Log($"[DeliveryPoint] Delivery arrived! Spawning {releasedCount} item(s) 1 by 1.", this);
        DeliveryBatchArrived?.Invoke(releasedCount);
    }

    private void TickReadyQueueSpawning()
    {
        if (readyToSpawn.Count == 0)
        {
            if (isWaitingForSpace.Value)
                isWaitingForSpace.Value = false;
            return;
        }

        if (Time.time < nextSpawnActionTime)
            return;

        // Find the first queued item whose bay currently has free 3D grid space
        // (so a full Package bay does not block a free Beer Keg bay)
        for (int i = 0; i < readyToSpawn.Count; i++)
        {
            QueuedDeliveryItem item = readyToSpawn[i];
            GameObject prefab = ResolvePrefabToSpawn(item.Product, item.SpawnAsPackage);
            if (prefab == null)
            {
                readyToSpawn.RemoveAt(i);
                awaitingSpawnCount.Value = readyToSpawn.Count;
                return;
            }

            if (TryFindFreeBayCell(item.Product, item.SpawnAsPackage, prefab, out Vector3 spawnPos, out Quaternion spawnRot))
            {
                if (SpawnDeliveredItem(item, prefab, spawnPos, spawnRot, out NetworkObject spawnedNetObj))
                {
                    readyToSpawn.RemoveAt(i);
                    awaitingSpawnCount.Value = readyToSpawn.Count;
                    isWaitingForSpace.Value = false;
                    nextSpawnActionTime = Time.time + spawnIntervalSeconds;

                    ItemDelivered?.Invoke(item.Product, spawnedNetObj);

                    if (readyToSpawn.Count == 0 && pendingBatch.Count == 0)
                    {
                        Debug.Log("[DeliveryPoint] All queued deliveries completed.", this);
                        AllDeliveriesCompleted?.Invoke();
                    }
                    return;
                }
            }
        }

        // All target bays for remaining items are currently full: wait for space and retry on cooldown
        if (!isWaitingForSpace.Value)
        {
            isWaitingForSpace.Value = true;
            Debug.Log(
                $"[DeliveryPoint] Delivery bay full ({readyToSpawn.Count} item(s) remaining). " +
                $"Waiting for space (retrying every {spaceRetryCooldownSeconds:0.#}s).",
                this);
            DeliveryWaitingForSpace?.Invoke();
        }

        nextSpawnActionTime = Time.time + spaceRetryCooldownSeconds;
    }

    private bool SpawnDeliveredItem(
        QueuedDeliveryItem item,
        GameObject prefab,
        Vector3 position,
        Quaternion rotation,
        out NetworkObject netObj)
    {
        netObj = null;

        GameObject instance = Instantiate(prefab, position, rotation);
        netObj = instance.GetComponent<NetworkObject>();
        if (netObj == null)
        {
            Destroy(instance);
            return false;
        }

        if (item.SpawnAsPackage && instance.TryGetComponent(out Package pkg))
        {
            pkg.ServerInitialize(item.Product);
        }

        netObj.Spawn(true);
        Physics.SyncTransforms();

        Debug.Log(
            $"[DeliveryPoint] Delivered '{item.Product.DisplayName}' " +
            $"({(item.SpawnAsPackage ? "Package" : "Direct")}) | Remaining in queue: {readyToSpawn.Count - 1}",
            this);

        return true;
    }

    private GameObject ResolvePrefabToSpawn(ProductDefinition product, bool spawnAsPackage)
    {
        if (product == null)
            return null;

        return spawnAsPackage ? packagePrefab : product.ItemPrefab;
    }

    private DeliveryBay FindBestBayFor(ProductDefinition product, bool spawnAsPackage)
    {
        DeliveryBay bestBay = null;
        int bestPriority = -1;

        for (int i = 0; i < deliveryBays.Count; i++)
        {
            DeliveryBay bay = deliveryBays[i];
            if (bay == null || !bay.gameObject.activeInHierarchy)
                continue;

            int priority = bay.GetMatchPriority(product, spawnAsPackage);
            if (priority > bestPriority)
            {
                bestPriority = priority;
                bestBay = bay;
            }
        }

        return bestBay;
    }

    // Checks all compatible bays in priority order so multiple bays of the same type can overflow into each other
    private bool TryFindFreeBayCell(
        ProductDefinition product,
        bool spawnAsPackage,
        GameObject prefab,
        out Vector3 worldPos,
        out Quaternion worldRot)
    {
        worldPos = Vector3.zero;
        worldRot = Quaternion.identity;

        List<DeliveryBay> matchingBays = new();
        for (int i = 0; i < deliveryBays.Count; i++)
        {
            DeliveryBay bay = deliveryBays[i];
            if (bay == null || !bay.gameObject.activeInHierarchy)
                continue;

            if (bay.GetMatchPriority(product, spawnAsPackage) >= 0)
                matchingBays.Add(bay);
        }

        matchingBays.Sort((a, b) =>
            b.GetMatchPriority(product, spawnAsPackage).CompareTo(a.GetMatchPriority(product, spawnAsPackage)));

        for (int i = 0; i < matchingBays.Count; i++)
        {
            if (matchingBays[i].TryFindFreeCell(prefab, out worldPos, out worldRot))
                return true;
        }

        return false;
    }

    private void UpdateDebugReadouts()
    {
        debugTimerRemaining = deliveryTimerRemaining.Value;
        debugPendingBatchCount = pendingBatchCount.Value;
        debugAwaitingSpawnCount = awaitingSpawnCount.Value;
        debugWaitingForSpace = isWaitingForSpace.Value;
    }

    // Editor Testing Commands

#if UNITY_EDITOR
    [ContextMenu("Test: Request Delivery (testProduct x testQuantity)")]
    private void EditorTestRequestDelivery()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        RequestDelivery(testProduct, testQuantity);
    }

    [ContextMenu("Test: Request 5x testProduct")]
    private void EditorTestRequest5()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        RequestDelivery(testProduct, 5);
    }

    [ContextMenu("Test: Request 20x testProduct (Overflow)")]
    private void EditorTestRequest20()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        RequestDelivery(testProduct, 20);
    }

    [ContextMenu("Test: Force Deliver Now (Skip Timer)")]
    private void EditorTestForceDeliverNow()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        if (pendingBatch.Count > 0)
            ReleasePendingBatch();
    }
#endif
}
