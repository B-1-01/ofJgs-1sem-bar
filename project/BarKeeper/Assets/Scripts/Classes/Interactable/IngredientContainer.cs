using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

public class IngredientContainer : PickupItem, IProductItem
{
    private const float Epsilon = 0.0001f;
    private static readonly HashSet<IngredientContainer> ActiveContainers = new();

    public static IReadOnlyCollection<IngredientContainer> AllActiveContainers => ActiveContainers;

    [Header("Main Settings")]
    [SerializeField] private ProductDefinition productDefinition;
    [SerializeField] private bool useProductDefaults = true;
    
    [Header("Override Product (Optional)")]
    [SerializeField] private IngredientType ingredientType = IngredientType.None;
    [SerializeField] private IngredientUnit contentUnit = IngredientUnit.Milliliters;
    [Min(0f)] [SerializeField] private float configuredMaxAmount = 0f;
    [Min(0f)] [SerializeField] private float configuredStartingAmount = 0f;

    [Header("Live Readouts (Inspector Debug)")]
    [SerializeField] private float debugMaxAmount;
    [SerializeField] private float debugRemainingAmount;

    private readonly NetworkVariable<float> maxAmount = new(
        0f,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<float> remainingAmount = new(
        0f,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    public override string ObjectName =>
        productDefinition != null && !string.IsNullOrWhiteSpace(productDefinition.DisplayName)
            ? productDefinition.DisplayName
            : base.ObjectName;

    public override float Weight => 
        productDefinition != null && useProductDefaults
            ? productDefinition.Weight
            : base.Weight;


    public ProductDefinition ProductDefinition => productDefinition;
    public IngredientType IngredientType =>
        useProductDefaults && productDefinition != null
            ? productDefinition.IngredientType
            : ingredientType;

    public IngredientUnit ContentUnit =>
        useProductDefaults && productDefinition != null
            ? productDefinition.ContentUnit
            : contentUnit;

    public float MaxAmount => maxAmount.Value;
    public float RemainingAmount => remainingAmount.Value;
    public float FillRatio =>
        maxAmount.Value > 0f ? Mathf.Clamp01(remainingAmount.Value / maxAmount.Value) : 0f;

    public bool IsEmpty => remainingAmount.Value <= Epsilon;

    public bool IsFull =>
        maxAmount.Value > 0f && remainingAmount.Value >= maxAmount.Value - Epsilon;

    public event Action<IngredientContainer, float, float> AmountChanged;
    public event Action<IngredientContainer> Emptied;

    public bool IsPartiallyUsed => MaxAmount > Epsilon && !IsFull;

    public bool HasEnough(float amount)
    {
        if (float.IsNaN(amount) || float.IsInfinity(amount) || amount < 0f)
            return false;

        return remainingAmount.Value + Epsilon >= amount;
    }

    private void OnValidate()
    {
        if (useProductDefaults && productDefinition != null)
        {
            ingredientType = productDefinition.IngredientType;
            contentUnit = productDefinition.ContentUnit;
            configuredMaxAmount = SanitizeNonNegative(productDefinition.InitialContentAmount);
            configuredStartingAmount = configuredMaxAmount;
        }
        else
        {
            configuredMaxAmount = SanitizeNonNegative(configuredMaxAmount);
            configuredStartingAmount = Mathf.Clamp(
                SanitizeNonNegative(configuredStartingAmount),
                0f,
                configuredMaxAmount);
        }
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        ActiveContainers.Add(this);

        if (IsServer)
        {
            ResolveInitialAmounts(out float max, out float starting);
            maxAmount.Value = max;
            remainingAmount.Value = starting;
        }

        maxAmount.OnValueChanged += HandleMaxAmountChanged;
        remainingAmount.OnValueChanged += HandleRemainingAmountChanged;

        UpdateDebugReadouts();
    }

    public override void OnNetworkDespawn()
    {
        ActiveContainers.Remove(this);

        maxAmount.OnValueChanged -= HandleMaxAmountChanged;
        remainingAmount.OnValueChanged -= HandleRemainingAmountChanged;

        base.OnNetworkDespawn();
    }

    /// <summary>
    /// Consumes up to the requested amount on the server.
    /// Returns the actual amount consumed.
    /// </summary>
    public float ServerConsume(float requestedAmount)
    {
        if (!IsServer || !IsSpawned)
            return 0f;

        if (float.IsNaN(requestedAmount) || float.IsInfinity(requestedAmount) || requestedAmount <= 0f)
            return 0f;

        float current = remainingAmount.Value;
        if (current <= Epsilon)
            return 0f;

        float actualConsumed = Mathf.Min(requestedAmount, current);
        float nextRemaining = current - actualConsumed;

        if (nextRemaining <= Epsilon)
            nextRemaining = 0f;

        remainingAmount.Value = Mathf.Clamp(nextRemaining, 0f, maxAmount.Value);

        HandleEmptyDestroyIfNeeded();
        return actualConsumed;
    }

    /// <summary>
    /// Consumes the exact amount only if enough ingredient is available.
    /// </summary>
    public bool ServerTryConsumeExact(float requiredAmount)
    {
        if (!IsServer || !IsSpawned)
            return false;

        if (float.IsNaN(requiredAmount) || float.IsInfinity(requiredAmount) || requiredAmount <= 0f)
            return false;

        if (!HasEnough(requiredAmount))
            return false;

        ServerConsume(requiredAmount);
        return true;
    }

    /// <summary>
    /// Adds up to the specified amount without exceeding MaxAmount.
    /// Returns the actual amount added.
    /// </summary>
    public float ServerAdd(float amount)
    {
        if (!IsServer || !IsSpawned)
            return 0f;

        if (float.IsNaN(amount) || float.IsInfinity(amount) || amount <= 0f)
            return 0f;

        float max = maxAmount.Value;
        float current = remainingAmount.Value;
        float spaceAvailable = Mathf.Max(0f, max - current);

        if (spaceAvailable <= Epsilon)
            return 0f;

        float actualAdded = Mathf.Min(amount, spaceAvailable);
        remainingAmount.Value = Mathf.Clamp(current + actualAdded, 0f, max);
        return actualAdded;
    }

    /// <summary>
    /// Sets the remaining amount directly on the server.
    /// </summary>
    public void ServerSetAmount(float amount)
    {
        if (!IsServer || !IsSpawned)
            return;

        float sanitized = SanitizeNonNegative(amount);
        if (sanitized <= Epsilon)
            sanitized = 0f;

        remainingAmount.Value = Mathf.Clamp(sanitized, 0f, maxAmount.Value);

        HandleEmptyDestroyIfNeeded();
    }

    private void ResolveInitialAmounts(out float max, out float starting)
    {
        if (useProductDefaults && productDefinition != null)
        {
            max = SanitizeNonNegative(productDefinition.InitialContentAmount);
            starting = max;
        }
        else
        {
            max = SanitizeNonNegative(configuredMaxAmount);
            starting = Mathf.Clamp(SanitizeNonNegative(configuredStartingAmount), 0f, max);
        }
    }

    private void HandleEmptyDestroyIfNeeded()
    {
        if (!IsServer || !IsSpawned)
            return;

        if (IsEmpty && productDefinition != null && productDefinition.DestroyIfEmpty)
        {
            if (NetworkObject.InScenePlaced)
            {
                HideDepletedSceneContainerRpc();
                NetworkObject.Despawn(false);
            }
            else
            {
                NetworkObject.Despawn(true);
            }
        }
    }

    [Rpc(SendTo.Everyone)]
    private void HideDepletedSceneContainerRpc()
    {
        gameObject.SetActive(false);
    }

    private void HandleMaxAmountChanged(float previousValue, float newValue)
    {
        UpdateDebugReadouts();
    }

    private void HandleRemainingAmountChanged(float previousValue, float newValue)
    {
        UpdateDebugReadouts();

        AmountChanged?.Invoke(this, previousValue, newValue);

        if (previousValue > Epsilon && newValue <= Epsilon)
        {
            Emptied?.Invoke(this);
        }
    }

    private void UpdateDebugReadouts()
    {
        debugMaxAmount = maxAmount.Value;
        debugRemainingAmount = remainingAmount.Value;
    }

    private static float SanitizeNonNegative(float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value) || value < 0f)
            return 0f;

        return value;
    }

    [ContextMenu("Test Consume 10 (Server Only)")]
    private void DebugConsume10()
    {
        if (!IsServer || !IsSpawned)
            return;

        float consumed = ServerConsume(10f);
        Debug.Log($"[IngredientContainer] {ObjectName} consumed {consumed:0.##} | Remaining: {RemainingAmount:0.##}/{MaxAmount:0.##}", this);
    }

    [ContextMenu("Test Consume Over Max (Server Only)")]
    private void DebugConsumeOverMax()
    {
        if (!IsServer || !IsSpawned)
            return;

        float consumed = ServerConsume(MaxAmount + 999f);
        Debug.Log($"[IngredientContainer] {ObjectName} over-consumed {consumed:0.##} | Remaining: {RemainingAmount:0.##}/{MaxAmount:0.##}", this);
    }

    [ContextMenu("Test Refill Full (Server Only)")]
    private void DebugRefillFull()
    {
        if (!IsServer || !IsSpawned)
            return;

        float added = ServerAdd(MaxAmount);
        Debug.Log($"[IngredientContainer] {ObjectName} refilled +{added:0.##} | Remaining: {RemainingAmount:0.##}/{MaxAmount:0.##}", this);
    }
}
