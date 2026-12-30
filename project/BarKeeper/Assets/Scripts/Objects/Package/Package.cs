using System;
using System.Collections.Generic;
using System.Text;
using TMPro;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Transportable networked delivery package storing a product type and a remaining item quantity.
/// Synchronizes contents across Host and Clients, drives the front icon and progress bar UI,
/// and remains in the world when empty so it can be recycled/trashed later.
/// </summary>
public class Package : PickupItem
{
    private static readonly HashSet<Package> ActivePackages = new();

    [Header("Product Configuration")]
    [SerializeField] private ProductCatalog productCatalog;
    [SerializeField] private ProductDefinition initialProduct;

    [SerializeField] private bool useProductPackageQuantity = true;
    [Min(0)][SerializeField] private int customMaxQuantity = 1;
    [Min(0)][SerializeField] private int customStartingQuantity = 1;

    [Header("Front Label UI (World Space Canvas)")]
    [SerializeField] private Image productIconImage;
    [SerializeField] private Image progressBarFill;
    [SerializeField] private TMP_Text quantityText;
    [SerializeField] private TMP_Text productNameText;

    [Header("Live Readouts (Inspector Debug)")]
    [SerializeField] private string debugProductId;
    [SerializeField] private int debugRemainingQuantity;
    [SerializeField] private int debugMaxQuantity;

    // Server-authoritative synchronized state.
    private readonly NetworkVariable<FixedString64Bytes> syncedProductId = new(
        default,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<int> maxQuantity = new(
        0,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<int> remainingQuantity = new(
        0,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private ProductDefinition resolvedProduct;
    private bool hasPendingServerInit;
    private ProductDefinition pendingProduct;
    private int pendingQuantity;

    public static IReadOnlyCollection<Package> AllActivePackages => ActivePackages;

    public ProductDefinition ProductDefinition => resolvedProduct != null ? resolvedProduct : initialProduct;

    public string ProductId => syncedProductId.Value.ToString();
    public int MaxQuantity => maxQuantity.Value;
    public int RemainingQuantity => remainingQuantity.Value;

    public float FillRatio =>
        maxQuantity.Value > 0
            ? Mathf.Clamp01((float)remainingQuantity.Value / maxQuantity.Value)
            : 0f;

    public bool IsEmpty => remainingQuantity.Value <= 0;
    public bool IsFull => maxQuantity.Value > 0 && remainingQuantity.Value >= maxQuantity.Value;
    public bool CanBeRecycled => IsEmpty;

    public override string ObjectName =>
        ProductDefinition != null && !string.IsNullOrWhiteSpace(ProductDefinition.DisplayName)
            ? $"{ProductDefinition.DisplayName} Package"
            : base.ObjectName;

    public override float Weight =>
        base.Weight + (ProductDefinition != null ? ProductDefinition.Weight * RemainingQuantity : 0f);

    /// <summary>
    /// Fired on Host and Clients whenever the package's remaining quantity changes (package, previous, current).
    /// </summary>
    public event Action<Package, int, int> QuantityChanged;

    /// <summary>
    /// Fired on Host and Clients when the package reaches 0 remaining items.
    /// </summary>
    public event Action<Package> Emptied;

    private void OnValidate()
    {
        if (useProductPackageQuantity && initialProduct != null)
        {
            customMaxQuantity = Mathf.Max(1, initialProduct.QuantityPerPackage);
            customStartingQuantity = customMaxQuantity;
        }
        else
        {
            customMaxQuantity = Mathf.Max(0, customMaxQuantity);
            customStartingQuantity = Mathf.Clamp(customStartingQuantity, 0, customMaxQuantity);
        }

        if (!Application.isPlaying)
        {
            resolvedProduct = initialProduct;
            ApplyFrontVisuals(initialProduct, customStartingQuantity, customMaxQuantity);
        }
    }

    /// <summary>
    /// Initializes this package on the server with a product and optional custom quantity.
    /// Can be called either right before NetworkObject.Spawn() or while already spawned.
    /// </summary>
    public void ServerInitialize(ProductDefinition product, int overrideQuantity = -1)
    {
        if (product == null)
        {
            Debug.LogWarning("[Package] ServerInitialize called with null ProductDefinition.", this);
            return;
        }

        int resolvedQty = overrideQuantity >= 0
            ? overrideQuantity
            : Mathf.Max(1, product.QuantityPerPackage);

        if (!IsSpawned)
        {
            hasPendingServerInit = true;
            pendingProduct = product;
            pendingQuantity = resolvedQty;
            initialProduct = product;
            resolvedProduct = product;
            return;
        }

        if (!IsServer)
            return;

        ApplyServerInitialization(product, resolvedQty, resolvedQty);
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        ActivePackages.Add(this);

        if (IsServer)
        {
            if (hasPendingServerInit && pendingProduct != null)
            {
                ApplyServerInitialization(pendingProduct, pendingQuantity, pendingQuantity);
                hasPendingServerInit = false;
                pendingProduct = null;
            }
            else if (initialProduct != null)
            {
                int max = useProductPackageQuantity
                    ? Mathf.Max(1, initialProduct.QuantityPerPackage)
                    : Mathf.Max(0, customMaxQuantity);

                int starting = useProductPackageQuantity
                    ? max
                    : Mathf.Clamp(customStartingQuantity, 0, max);

                ApplyServerInitialization(initialProduct, max, starting);
            }
        }

        syncedProductId.OnValueChanged += HandleProductIdChanged;
        maxQuantity.OnValueChanged += HandleMaxQuantityChanged;
        remainingQuantity.OnValueChanged += HandleRemainingQuantityChanged;

        ResolveProductFromSyncedId();
        UpdateDebugAndVisuals();
    }

    public override void OnNetworkDespawn()
    {
        ActivePackages.Remove(this);

        syncedProductId.OnValueChanged -= HandleProductIdChanged;
        maxQuantity.OnValueChanged -= HandleMaxQuantityChanged;
        remainingQuantity.OnValueChanged -= HandleRemainingQuantityChanged;

        base.OnNetworkDespawn();
    }

    /// <summary>
    /// Removes 1 item from this package on the server (used by unpacking).
    /// Returns true and outputs the product definition if an item was available.
    /// Does not destroy the package when empty so it can be recycled in the trash.
    /// </summary>
    public bool ServerTryTakeOne(out ProductDefinition product)
    {
        product = null;

        if (!IsServer || !IsSpawned)
            return false;

        if (remainingQuantity.Value <= 0 || ProductDefinition == null)
            return false;

        product = ProductDefinition;
        remainingQuantity.Value = Mathf.Max(0, remainingQuantity.Value - 1);
        return true;
    }

    /// <summary>
    /// Removes up to the requested quantity on the server (never negative).
    /// Returns the actual number of items removed.
    /// </summary>
    public int ServerRemoveQuantity(int amount)
    {
        if (!IsServer || !IsSpawned || amount <= 0)
            return 0;

        int current = remainingQuantity.Value;
        if (current <= 0)
            return 0;

        int removed = Mathf.Min(amount, current);
        remainingQuantity.Value = Mathf.Max(0, current - removed);
        return removed;
    }

    /// <summary>
    /// Adds up to the specified quantity without exceeding MaxQuantity.
    /// Returns the actual number of items added.
    /// </summary>
    public int ServerAddQuantity(int amount)
    {
        if (!IsServer || !IsSpawned || amount <= 0)
            return 0;

        int space = Mathf.Max(0, maxQuantity.Value - remainingQuantity.Value);
        if (space <= 0)
            return 0;

        int added = Mathf.Min(amount, space);
        remainingQuantity.Value = Mathf.Clamp(remainingQuantity.Value + added, 0, maxQuantity.Value);
        return added;
    }

    /// <summary>
    /// Sets the remaining quantity directly on the server, clamped to [0, MaxQuantity].
    /// </summary>
    public void ServerSetQuantity(int amount)
    {
        if (!IsServer || !IsSpawned)
            return;

        remainingQuantity.Value = Mathf.Clamp(amount, 0, maxQuantity.Value);
    }

    private void ApplyServerInitialization(ProductDefinition product, int max, int starting)
    {
        resolvedProduct = product;

        if (TryCreateProductKey(product.ProductId, out FixedString64Bytes key))
        {
            syncedProductId.Value = key;
        }
        else
        {
            Debug.LogWarning($"[Package] Product '{product.name}' has an invalid or empty ProductId.", this);
            syncedProductId.Value = default;
        }

        int clampedMax = Mathf.Max(0, max);
        maxQuantity.Value = clampedMax;
        remainingQuantity.Value = Mathf.Clamp(starting, 0, clampedMax);
    }

    private void ResolveProductFromSyncedId()
    {
        string id = syncedProductId.Value.ToString();

        if (string.IsNullOrWhiteSpace(id))
        {
            resolvedProduct = initialProduct;
            return;
        }

        if (resolvedProduct != null &&
            !string.IsNullOrWhiteSpace(resolvedProduct.ProductId) &&
            resolvedProduct.ProductId.Trim() == id)
        {
            return;
        }

        if (initialProduct != null &&
            !string.IsNullOrWhiteSpace(initialProduct.ProductId) &&
            initialProduct.ProductId.Trim() == id)
        {
            resolvedProduct = initialProduct;
            return;
        }

        ProductDefinition found = productCatalog != null
            ? productCatalog.FindById(id)
            : null;

        if (found == null)
            found = ProductCatalog.FindByIdFallback(id);

        resolvedProduct = found;

        if (resolvedProduct == null)
        {
            Debug.LogWarning($"[Package] Could not resolve ProductDefinition for synced ProductId '{id}'. Assign a ProductCatalog on the Package prefab.", this);
        }
    }

    private void HandleProductIdChanged(FixedString64Bytes previous, FixedString64Bytes current)
    {
        ResolveProductFromSyncedId();
        UpdateDebugAndVisuals();
    }

    private void HandleMaxQuantityChanged(int previous, int current)
    {
        UpdateDebugAndVisuals();
    }

    private void HandleRemainingQuantityChanged(int previous, int current)
    {
        UpdateDebugAndVisuals();

        QuantityChanged?.Invoke(this, previous, current);

        if (previous > 0 && current <= 0)
        {
            Emptied?.Invoke(this);
        }
    }

    private void UpdateDebugAndVisuals()
    {
        debugProductId = ProductId;
        debugRemainingQuantity = remainingQuantity.Value;
        debugMaxQuantity = maxQuantity.Value;

        ApplyFrontVisuals(ProductDefinition, remainingQuantity.Value, maxQuantity.Value);
    }

    private void ApplyFrontVisuals(ProductDefinition product, int remaining, int max)
    {
        if (productIconImage != null)
        {
            Sprite icon = productCatalog != null
                ? productCatalog.GetIconOrPlaceholder(product)
                : (product != null ? product.Icon : null);

            productIconImage.sprite = icon;
            productIconImage.enabled = icon != null;
        }

        if (progressBarFill != null)
        {
            progressBarFill.fillAmount = max > 0
                ? Mathf.Clamp01((float)remaining / max)
                : 0f;
        }

        if (quantityText != null)
        {
            quantityText.text = $"{remaining}/{max}";
        }

        if (productNameText != null)
        {
            productNameText.text = product != null && !string.IsNullOrWhiteSpace(product.DisplayName)
                ? product.DisplayName
                : string.Empty;
        }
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

    [ContextMenu("Test Take 1 (Server Only)")]
    private void DebugTakeOne()
    {
        if (!IsServer || !IsSpawned)
            return;

        if (ServerTryTakeOne(out ProductDefinition taken))
        {
            Debug.Log($"[Package] Took 1 '{taken.DisplayName}' | Remaining: {RemainingQuantity}/{MaxQuantity}", this);
        }
        else
        {
            Debug.Log($"[Package] Cannot take from '{ObjectName}' — already empty ({RemainingQuantity}/{MaxQuantity}).", this);
        }
    }

    [ContextMenu("Test Empty Package (Server Only)")]
    private void DebugEmptyPackage()
    {
        if (!IsServer || !IsSpawned)
            return;

        ServerSetQuantity(0);
        Debug.Log($"[Package] Emptied '{ObjectName}' | Remaining: {RemainingQuantity}/{MaxQuantity} | CanBeRecycled: {CanBeRecycled}", this);
    }

    [ContextMenu("Test Refill Package (Server Only)")]
    private void DebugRefillPackage()
    {
        if (!IsServer || !IsSpawned)
            return;

        ServerSetQuantity(MaxQuantity);
        Debug.Log($"[Package] Refilled '{ObjectName}' | Remaining: {RemainingQuantity}/{MaxQuantity}", this);
    }
}
