using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// For the future: When players can select the sell price!
/// </summary>
[Serializable]
public struct RecipePriceOverride : INetworkSerializable, IEquatable<RecipePriceOverride>
{
    public FixedString64Bytes RecipeId;
    public float Price;
    public float MaxPrice;

    public RecipePriceOverride(FixedString64Bytes recipeId, float price, float basePrice)
    {
        RecipeId = recipeId;
        Price = price;
        MaxPrice = Mathf.Round(basePrice * 1.2f * 100f) / 100f;
    }

    public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
    {
        serializer.SerializeValue(ref RecipeId);
        serializer.SerializeValue(ref Price);
        serializer.SerializeValue(ref MaxPrice);
    }

    public bool Equals(RecipePriceOverride other)
    {
        return RecipeId.Equals(other.RecipeId) &&
               Mathf.Approximately(Price, other.Price) &&
               Mathf.Approximately(MaxPrice, other.MaxPrice);
    }

    public bool CheckValueRestriction()
    {
        return Price <= MaxPrice;
    }
}

/// <summary>
/// Manages the server-authoritative shared bar balance, completed order payouts,
/// and synchronized runtime drink price overrides.
/// </summary>
[RequireComponent(typeof(NetworkObject))]
public class BarEconomyManager : NetworkBehaviour
{
    [Header("References")]
    [SerializeField] private DrinkOrderManager orderManager;

    [Header("Economy Settings")]
    [SerializeField] private float startingBalance = 0f;
    // Balance below this triggers the bankrupt (game over) state
    [SerializeField] private float minMoneyAmount = -1000f;

    // Server-authoritative shared team bank balance synchronized to all players.
    private readonly NetworkVariable<float> sharedBalance = new(
        0f,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<bool> isBankrupt = new(
        false,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    // Optional runtime price overrides keyed by recipeId (falls back to DrinkRecipeDefinition.DefaultPrice).
    private readonly NetworkList<RecipePriceOverride> recipePriceOverrides = new();

    // Server-side guard: each completed orderId only pay out at most once.
    private readonly HashSet<int> settledOrderIds = new();

    private bool isSubscribedToOrderManager;

    public float CurrentBalance => sharedBalance.Value;
    public float MinMoneyAmount => minMoneyAmount;
    public bool IsBankrupt => isBankrupt.Value;

    /// <summary>
    /// Fired on Host and Clients whenever the synchronized bar balance changes (previousBalance, newBalance).
    /// </summary>
    public event Action<float, float> BalanceChanged;

    /// <summary>
    /// Fired on the server when a completed order is settled (orderId, recipe, payoutAmount, newBalance).
    /// </summary>
    public event Action<int, DrinkRecipeDefinition, float, float> OrderPaid;

    /// <summary>
    /// Fired on Host and Clients whenever a runtime recipe price override is added, updated, or removed.
    /// </summary>
    public event Action RecipePricesChanged;

    // Server-side transaction events (amount, balance, reason)
    public event Action<float, float, string> MoneyAdded;
    public event Action<float, float, string> PurchaseSucceeded;
    public event Action<float, float, string> PurchaseRejected;
    public event Action<float, float, string> ExpenseApplied;

    // Fired on Host and Clients when balance drops below minMoneyAmount
    public event Action<float> BankruptTriggered;

    private void OnValidate()
    {
        if (float.IsNaN(startingBalance) || float.IsInfinity(startingBalance))
            startingBalance = 0f;

        if (float.IsNaN(minMoneyAmount) || float.IsInfinity(minMoneyAmount))
            minMoneyAmount = -1000f;

        startingBalance = RoundCurrency(startingBalance);
        minMoneyAmount = RoundCurrency(minMoneyAmount);
    }

    public override void OnNetworkSpawn()
    {
        if (IsServer)
        {
            settledOrderIds.Clear();
            recipePriceOverrides.Clear();
            sharedBalance.Value = RoundCurrency(startingBalance);
            isBankrupt.Value = sharedBalance.Value < minMoneyAmount;

            if (orderManager == null)
                orderManager = FindFirstObjectByType<DrinkOrderManager>();

            if (orderManager != null)
            {
                orderManager.OrderStatusChanged += HandleOrderStatusChanged;
                isSubscribedToOrderManager = true;
            }
            else
            {
                Debug.LogError("[BarEconomyManager] DrinkOrderManager not found.", this);
            }
        }

        sharedBalance.OnValueChanged += HandleBalanceChanged;
        isBankrupt.OnValueChanged += HandleBankruptChanged;
        recipePriceOverrides.OnListChanged += HandleRecipePricesChanged;

        Debug.Log($"[Economy] Initialized | Balance: {sharedBalance.Value:0.00}€ | Min: {minMoneyAmount:0.00}€", this);
    }

    public override void OnNetworkDespawn()
    {
        sharedBalance.OnValueChanged -= HandleBalanceChanged;
        isBankrupt.OnValueChanged -= HandleBankruptChanged;
        recipePriceOverrides.OnListChanged -= HandleRecipePricesChanged;

        if (isSubscribedToOrderManager && orderManager != null)
        {
            orderManager.OrderStatusChanged -= HandleOrderStatusChanged;
            isSubscribedToOrderManager = false;
        }

        settledOrderIds.Clear();
    }

    /// <summary>
    /// Returns the active selling price for a recipe, using any runtime override
    /// or falling back to the recipe's configured DefaultPrice.
    /// </summary>
    public float GetRecipePrice(DrinkRecipeDefinition recipe)
    {
        if (recipe == null)
            return 0f;

        return GetRecipePrice(recipe.RecipeId, recipe.DefaultPrice);
    }

    /// <summary>
    /// Returns the active selling price for a recipe ID, or the provided fallback price if no override exists.
    /// </summary>
    public float GetRecipePrice(string recipeId, float fallbackPrice = 0f)
    {
        if (TryCreateRecipeKey(recipeId, out FixedString64Bytes key))
        {
            for (int i = 0; i < recipePriceOverrides.Count; i++)
            {
                if (recipePriceOverrides[i].RecipeId.Equals(key))
                    return SanitizePrice(recipePriceOverrides[i].Price);
            }
        }

        return SanitizePrice(fallbackPrice);
    }

    /// <summary>
    /// Calculates the payout amount for a completed drink order.
    /// </summary>
    public float CalculateOrderAmount(DrinkOrder order)
    {
        if (order == null || order.Recipe == null)
            return 0f;

        return GetRecipePrice(order.Recipe);
    }

    /// <summary>
    /// Requests a runtime price change for a recipe from either Host or Client.
    /// </summary>
    public void RequestSetRecipePrice(string recipeId, float newPrice)
    {
        if (!IsSpawned || string.IsNullOrWhiteSpace(recipeId))
            return;

        if (IsServer)
        {
            ServerSetRecipePrice(recipeId, newPrice);
        }
        else
        {
            RequestSetRecipePriceRpc(recipeId, newPrice);
        }
    }

    [Rpc(SendTo.Server)]
    private void RequestSetRecipePriceRpc(string recipeId, float newPrice)
    {
        ServerSetRecipePrice(recipeId, newPrice);
    }

    /// <summary>
    /// Sets or updates a runtime price override for a recipe on the server.
    /// </summary>
    public bool ServerSetRecipePrice(string recipeId, float newPrice)
    {
        if (!IsServer || !IsSpawned)
            return false;

        if (float.IsNaN(newPrice) || float.IsInfinity(newPrice) || newPrice < 0f)
            return false;

        if (!TryCreateRecipeKey(recipeId, out FixedString64Bytes key))
        {
            Debug.LogWarning($"[Economy] Invalid or overly long recipeId for price override: '{recipeId}'.", this);
            return false;
        }

        float sanitizedPrice = SanitizePrice(newPrice);
        DrinkRecipeDefinition recipe = orderManager != null ? orderManager.FindRecipeById(recipeId) : null;
        float basePrice = recipe != null ? SanitizePrice(recipe.DefaultPrice) : sanitizedPrice;

        RecipePriceOverride updatedOverride = new(key, sanitizedPrice, basePrice);

        if (!updatedOverride.CheckValueRestriction())
        {
            Debug.LogWarning(
                $"[Economy] Rejected price override | Recipe: {recipeId} | " +
                $"Price {sanitizedPrice:0.00}€ exceeds max {updatedOverride.MaxPrice:0.00}€.",
                this);
            return false;
        }

        for (int i = 0; i < recipePriceOverrides.Count; i++)
        {
            if (recipePriceOverrides[i].RecipeId.Equals(key))
            {
                recipePriceOverrides[i] = updatedOverride;
                Debug.Log($"[Economy] Updated price override | Recipe: {recipeId} | Price: {sanitizedPrice:0.00}€", this);
                return true;
            }
        }

        recipePriceOverrides.Add(updatedOverride);
        Debug.Log($"[Economy] Added price override | Recipe: {recipeId} | Price: {sanitizedPrice:0.00}€", this);
        return true;
    }

    /// <summary>
    /// Removes a runtime price override so the recipe reverts to its DefaultPrice.
    /// </summary>
    public bool ServerResetRecipePrice(string recipeId)
    {
        if (!IsServer || !IsSpawned)
            return false;

        if (!TryCreateRecipeKey(recipeId, out FixedString64Bytes key))
            return false;

        for (int i = 0; i < recipePriceOverrides.Count; i++)
        {
            if (recipePriceOverrides[i].RecipeId.Equals(key))
            {
                recipePriceOverrides.RemoveAt(i);
                Debug.Log($"[Economy] Reset price override | Recipe: {recipeId}", this);
                return true;
            }
        }

        return false;
    }

    // Balance Operations

    public bool CanAfford(float amount)
    {
        if (IsBankrupt || float.IsNaN(amount) || float.IsInfinity(amount) || amount < 0f)
            return false;

        float roundedCost = RoundCurrency(amount);
        // Small epsilon avoids float rounding rejecting exact-balance purchases
        return RoundCurrency(sharedBalance.Value) + 0.0001f >= roundedCost;
    }

    public bool CanAffordProduct(ProductDefinition product, int quantity = 1)
    {
        if (product == null || quantity <= 0)
            return false;

        return CanAfford(product.PurchasePrice * quantity);
    }

    public bool ServerAddMoney(float amount, string reason = null)
    {
        if (!IsServer || !IsSpawned)
            return false;

        if (float.IsNaN(amount) || float.IsInfinity(amount) || amount <= 0f)
            return false;

        float roundedAmount = RoundCurrency(amount);
        if (roundedAmount <= 0f)
            return false;

        sharedBalance.Value = RoundCurrency(sharedBalance.Value + roundedAmount);

        string label = string.IsNullOrWhiteSpace(reason) ? "Income" : reason;
        Debug.Log(
            $"[Economy] Received +{roundedAmount:0.00}€ ({label}) | " +
            $"Shared Balance: {sharedBalance.Value:0.00}€",
            this);

        MoneyAdded?.Invoke(roundedAmount, sharedBalance.Value, label);
        return true;
    }

    public bool ServerTrySpend(float amount, string reason = null)
    {
        if (!IsServer || !IsSpawned)
            return false;

        if (float.IsNaN(amount) || float.IsInfinity(amount) || amount <= 0f)
            return false;

        float cost = RoundCurrency(amount);
        if (cost <= 0f)
            return false;

        string label = string.IsNullOrWhiteSpace(reason) ? "Purchase" : reason;

        if (!CanAfford(cost))
        {
            Debug.LogWarning(
                $"[Economy] Purchase rejected ({label}) | " +
                $"Cost: {cost:0.00}€ | " +
                $"Shared Balance: {sharedBalance.Value:0.00}€",
                this);

            PurchaseRejected?.Invoke(cost, sharedBalance.Value, label);
            return false;
        }

        sharedBalance.Value = RoundCurrency(sharedBalance.Value - cost);
        CheckBankruptcy();

        Debug.Log(
            $"[Economy] Payment approved ({label}) | " +
            $"Cost: -{cost:0.00}€ | " +
            $"Shared Balance: {sharedBalance.Value:0.00}€",
            this);

        PurchaseSucceeded?.Invoke(cost, sharedBalance.Value, label);
        return true;
    }

    // Mandatory charge (bills, fines, rent) that can push balance below 0 and trigger bankruptcy
    public bool ServerApplyExpense(float amount, string reason = null)
    {
        if (!IsServer || !IsSpawned)
            return false;

        if (float.IsNaN(amount) || float.IsInfinity(amount) || amount <= 0f)
            return false;

        float cost = RoundCurrency(amount);
        if (cost <= 0f)
            return false;

        sharedBalance.Value = RoundCurrency(sharedBalance.Value - cost);

        string label = string.IsNullOrWhiteSpace(reason) ? "Expense" : reason;
        Debug.Log(
            $"[Economy] Expense applied ({label}) | " +
            $"Cost: -{cost:0.00}€ | " +
            $"Shared Balance: {sharedBalance.Value:0.00}€",
            this);

        ExpenseApplied?.Invoke(cost, sharedBalance.Value, label);
        CheckBankruptcy();
        return true;
    }

    public bool ServerTryPurchaseProduct(ProductDefinition product, int quantity = 1)
    {
        if (!IsServer || !IsSpawned || product == null || quantity <= 0)
            return false;

        float totalCost = RoundCurrency(product.PurchasePrice * quantity);
        string productName = !string.IsNullOrWhiteSpace(product.DisplayName)
            ? product.DisplayName
            : product.ProductId;

        return ServerTrySpend(totalCost, $"{quantity}x {productName}");
    }

    /// <summary>
    /// Modifies the shared bar balance on the server (supports positive income and negative expenses).
    /// </summary>
    public bool ServerModifyBalance(float delta)
    {
        if (!IsServer || !IsSpawned)
            return false;

        if (float.IsNaN(delta) || float.IsInfinity(delta))
            return false;

        float roundedDelta = RoundCurrency(delta);
        if (Mathf.Approximately(roundedDelta, 0f))
            return false;

        return roundedDelta > 0f
            ? ServerAddMoney(roundedDelta)
            : ServerApplyExpense(-roundedDelta);
    }

    private void CheckBankruptcy()
    {
        if (!IsServer || isBankrupt.Value)
            return;

        if (sharedBalance.Value < minMoneyAmount - 0.0001f)
            isBankrupt.Value = true;
    }

    /// <summary>
    /// Settles a completed order on the server, crediting its recipe payout at most once.
    /// </summary>
    public bool TrySettleCompletedOrder(DrinkOrder order)
    {
        if (!IsServer || !IsSpawned || order == null)
            return false;

        if (order.Status != OrderStatus.Completed || order.Recipe == null)
            return false;

        // Guarantee a single payout per order even if triggered more than once.
        if (!settledOrderIds.Add(order.OrderId))
            return false;

        float payout = CalculateOrderAmount(order);

        if (payout > 0f)
        {
            sharedBalance.Value = RoundCurrency(sharedBalance.Value + payout);
        }

        Debug.Log(
            $"[Economy] Order {order.OrderId} ({order.Recipe.DisplayName}) settled | " +
            $"Payout: +{payout:0.00}€ | " +
            $"Shared Balance: {sharedBalance.Value:0.00}€",
            this);

        OrderPaid?.Invoke(order.OrderId, order.Recipe, payout, sharedBalance.Value);
        return true;
    }

    private void HandleOrderStatusChanged(int orderId, OrderStatus previousStatus, OrderStatus newStatus)
    {
        if (!IsServer || !IsSpawned || orderManager == null)
            return;

        if (previousStatus != OrderStatus.InPreparation || newStatus != OrderStatus.Completed)
            return;

        if (!orderManager.TryGetOrder(orderId, out DrinkOrder order))
        {
            Debug.LogWarning($"[Economy] Completed order {orderId} could not be found in DrinkOrderManager.", this);
            return;
        }

        TrySettleCompletedOrder(order);
    }

    private void HandleBalanceChanged(float previousBalance, float newBalance)
    {
        float delta = RoundCurrency(newBalance - previousBalance);
        string sign = delta >= 0f ? "+" : "";

        Debug.Log(
            $"[Economy] Balance synced | " +
            $"Previous: {previousBalance:0.00}€ | " +
            $"Change: {sign}{delta:0.00}€ | " +
            $"Current: {newBalance:0.00}€",
            this);

        BalanceChanged?.Invoke(previousBalance, newBalance);
    }

    private void HandleBankruptChanged(bool previous, bool current)
    {
        if (!previous && current)
        {
            Debug.LogWarning(
                $"[Economy] BANKRUPT (Game Over) | " +
                $"Balance: {sharedBalance.Value:0.00}€ | " +
                $"Minimum: {minMoneyAmount:0.00}€",
                this);

            BankruptTriggered?.Invoke(sharedBalance.Value);
        }
    }

    private void HandleRecipePricesChanged(NetworkListEvent<RecipePriceOverride> changeEvent)
    {
        RecipePricesChanged?.Invoke();
    }

    private static bool TryCreateRecipeKey(string recipeId, out FixedString64Bytes key)
    {
        key = default;

        if (string.IsNullOrWhiteSpace(recipeId))
            return false;

        string trimmed = recipeId.Trim();

        if (Encoding.UTF8.GetByteCount(trimmed) > FixedString64Bytes.UTF8MaxLengthInBytes)
            return false;

        key = new FixedString64Bytes(trimmed);
        return true;
    }

    private static float SanitizePrice(float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value) || value < 0f)
            return 0f;

        return RoundCurrency(value);
    }

    private static float RoundCurrency(float value)
    {
        return Mathf.Round(value * 100f) / 100f;
    }

    // Editor Testing

#if UNITY_EDITOR
    [ContextMenu("Test: Receive 10€")]
    private void EditorTestReceive10()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        ServerAddMoney(10f, "Editor Test");
    }

    [ContextMenu("Test: Spend 5€")]
    private void EditorTestSpend5()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        ServerTrySpend(5f, "Editor Test");
    }

    [ContextMenu("Test: Spend 50€")]
    private void EditorTestSpend50()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        ServerTrySpend(50f, "Editor Test");
    }

    [ContextMenu("Test: Apply Expense 600€")]
    private void EditorTestExpense600()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        ServerApplyExpense(600f, "Editor Test");
    }
#endif
}
