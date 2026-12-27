using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using Unity.Netcode.Components;

[Serializable]
public struct PouredIngredient : INetworkSerializable, IEquatable<PouredIngredient>
{
    public IngredientType Ingredient;
    public float AmountMl;

    public PouredIngredient(IngredientType ingredient, float amountMl)
    {
        Ingredient = ingredient;
        AmountMl = amountMl;
    }

    public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
    {
        serializer.SerializeValue(ref Ingredient);
        serializer.SerializeValue(ref AmountMl);
    }

    public bool Equals(PouredIngredient other)
    {
        return Ingredient == other.Ingredient && Mathf.Approximately(AmountMl, other.AmountMl);
    }
}

public abstract class DrinkContainer : PickupItem
{
    [Header("Container Specs")]
    [Tooltip("Maximum liquid capacity")]
    [HideInInspector]
    [SerializeField] protected float maxCapacityMl = 330f;

    [HideInInspector]
    [SerializeField] protected GlassType glassType = GlassType.None;

    [HideInInspector]
    [SerializeField] private Transform emptySpawnPoint;

    private Vector3 initialPosition;
    private Quaternion initialRotation;

    [Header("Cleanliness Visuals")]
    [SerializeField] private Renderer containerRenderer;
    [SerializeField] private Material cleanMaterial;
    [SerializeField] private Material dirtyMaterial;

    // List of all ingredients
    private readonly NetworkList<PouredIngredient> ingredients = new();

    private readonly NetworkVariable<float> foamAmount = new(
        0f,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private readonly NetworkVariable<bool> isMixed = new(
        false,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    // Stores whether the container is dirty.
    private readonly NetworkVariable<bool> isDirty = new(
        false,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    // Stores whether the container is reserved by a customer.
    private readonly NetworkVariable<bool> isBeingConsumed = new(
        false,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private float localMixPreview;

    public float LiquidAmount => CalculateTotalLiquid();
    public float FoamAmount => foamAmount.Value;
    public float TotalVolume => LiquidAmount + FoamAmount;
    public float MaxCapacityMl => maxCapacityMl;

    public GlassType GlassType => glassType;

    public bool IsEmpty => TotalVolume <= 0.01f;
    public bool IsFull => TotalVolume >= maxCapacityMl;
    public bool IsOverflowed => TotalVolume > maxCapacityMl;

    public NetworkList<PouredIngredient> Ingredients => ingredients;
    public bool IsMixed => isMixed.Value;
    public float EffectiveMixFactor => isMixed.Value ? 1f : Mathf.Clamp01(localMixPreview);

    public bool IsDirty => isDirty.Value;
    public bool IsBeingConsumed => isBeingConsumed.Value;

    public bool CanPrepare => IsSpawned && !IsDirty && !IsBeingConsumed;

    protected override bool CanBePickedUp => !IsBeingConsumed;

    protected override bool PredictPickupLocally => false;

    protected virtual void Update() {}

    public void SetLocalMixPreview(float previewFactor)
    {
        localMixPreview = Mathf.Clamp01(previewFactor);
    }

    /// <summary>
    /// Initializes the container state and stores its original position.
    /// </summary>
    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        isDirty.OnValueChanged += OnCleanlinessChanged;
        isBeingConsumed.OnValueChanged += OnConsumptionChanged;

        UpdateCleanlinessVisual();
        UpdatePhysicalState();

        if (!IsServer)
            return;

        initialPosition = transform.position;
        initialRotation = transform.rotation;
    }

    /// <summary>
    /// Removes network state subscriptions when the container despawns.
    /// </summary>
    public override void OnNetworkDespawn()
    {
        isDirty.OnValueChanged -= OnCleanlinessChanged;
        isBeingConsumed.OnValueChanged -= OnConsumptionChanged;

        base.OnNetworkDespawn();
    }

    /// <summary>
    /// Empties the container and returns it to its original spawn point.
    /// The server handles the reset and synchronizes it with all clients.
    /// </summary>
    public void ServerReturnToEmptySpawn()
    {
        if (!IsServer || !IsSpawned)
            return;

        // Release the container from its current holder.
        ServerPlaceAt(null);

        // Remove all ingredients and foam.
        ServerEmpty();

        // Use the configured spawn point or the original position.
        Vector3 targetPosition = emptySpawnPoint != null
            ? emptySpawnPoint.position
            : initialPosition;

        Quaternion targetRotation = emptySpawnPoint != null
            ? emptySpawnPoint.rotation
            : initialRotation;

        // Teleport the container on all connected instances.
        GetComponent<NetworkTransform>().Teleport(
            targetPosition,
            targetRotation,
            transform.localScale
        );
    }

    public float GetIngredientAmount(IngredientType ingredient)
    {
        for (int i = 0; i < ingredients.Count; i++)
        {
            if (ingredients[i].Ingredient == ingredient)
                return ingredients[i].AmountMl;
        }
        return 0f;
    }

    private float CalculateTotalLiquid()
    {
        float total = 0f;
        for (int i = 0; i < ingredients.Count; i++)
        {
            total += ingredients[i].AmountMl;
        }
        return total;
    }

    public virtual void ServerAddIngredient(IngredientType ingredient, float amountMl, float extraFoamMl = 0f)
    {
        if (!IsServer || !CanPrepare || (amountMl <= 0f && extraFoamMl <= 0f))
            return;

        // Liquid can replace foam, but cannot exceed the container capacity.
        amountMl = Mathf.Clamp(amountMl, 0f, maxCapacityMl - LiquidAmount);

        if (amountMl > 0f)
        {
            bool found = false;
            for (int i = 0; i < ingredients.Count; i++)
            {
                if (ingredients[i].Ingredient == ingredient)
                {
                    PouredIngredient existing = ingredients[i];
                    existing.AmountMl += amountMl;
                    ingredients[i] = existing;
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                ingredients.Add(new PouredIngredient(ingredient, amountMl));
                // Adding a new distinct ingredient unmixes the drink so layers appear
            }
            isMixed.Value = false;
        }

        // Remove excess foam when liquid or new foam exceeds the capacity.
        float maxFoamMl = Mathf.Max(0f, maxCapacityMl - LiquidAmount);

        foamAmount.Value = Mathf.Clamp(
            foamAmount.Value + extraFoamMl,
            0f,
            maxFoamMl
        );
    }

    public virtual void ServerSetFoam(float foamMl)
    {
        if (!IsServer || !CanPrepare)
            return;
        // Foam cannot occupy more than the remaining container capacity.
        float maxFoamMl = Mathf.Max(0f, maxCapacityMl - LiquidAmount);
        foamAmount.Value = Mathf.Clamp(foamMl, 0f, maxFoamMl);
    }

    public void ServerSetMixed(bool mixed)
    {
        if (!IsServer || !CanPrepare)
            return;
        isMixed.Value = mixed;
    }

    public void ServerEmpty()
    {
        if (!IsServer) return;
        ingredients.Clear();
        foamAmount.Value = 0f;
        isMixed.Value = false;
        localMixPreview = 0f;
    }

    /// <summary>
    /// Updates the visual appearance when the cleanliness state changes.
    /// </summary>
    private void OnCleanlinessChanged(bool previous, bool current)
    {
        UpdateCleanlinessVisual();
    }

    /// <summary>
    /// Applies the material corresponding to the current cleanliness state.
    /// </summary>
    private void UpdateCleanlinessVisual()
    {
        if (containerRenderer == null)
            return;

        Material targetMaterial;

        if (IsDirty)
            targetMaterial = dirtyMaterial;
        else
            targetMaterial = cleanMaterial;

        if (targetMaterial == null)
            return;

        Material[] materials = containerRenderer.sharedMaterials;

        if (materials.Length == 0)
            return;

        materials[0] = targetMaterial;

        containerRenderer.sharedMaterials = materials;
    }

    /// <summary>
    /// Updates the physical state when a customer reserves or releases
    /// the container.
    /// </summary>
    private void OnConsumptionChanged(bool previous, bool current)
    {
        UpdatePhysicalState();
    }

    /// <summary>
    /// Marks the container as dirty on the server.
    /// </summary>
    public void ServerMarkDirty()
    {
        if (!IsServer || !IsSpawned)
            return;

        isDirty.Value = true;
    }

    /// <summary>
    /// Marks the container as clean on the server.
    /// </summary>
    public void ServerClean()
    {
        if (!IsServer || !IsSpawned || IsBeingConsumed)
            return;

        isDirty.Value = false;
    }

    /// <summary>
    /// Discards the current contents and leaves the container dirty.
    /// </summary>
    public void ServerDiscardContents()
    {
        if (!IsServer || !CanPrepare || IsEmpty)
            return;

        ServerEmpty();
        ServerMarkDirty();
    }

    /// <summary>
    /// Reserves the container while a customer consumes the order.
    /// Temporarily returns it to its original spawn point.
    /// </summary>
    public void ServerBeginConsumption()
    {
        if (!IsServer || !CanPrepare)
            return;

        isBeingConsumed.Value = true;

        ServerReturnToEmptySpawn();
    }

    /// <summary>
    /// Releases the container after consumption, leaving it empty and dirty.
    /// </summary>
    public void ServerFinishConsumption()
    {
        if (!IsServer || !IsSpawned || !IsBeingConsumed)
            return;

        ServerEmpty();
        ServerMarkDirty();

        isBeingConsumed.Value = false;
    }

    /// <summary>
    /// Prevents dirty containers from being placed in preparation stations.
    /// </summary>
    protected override void ServerPlaceAtRpc(
        Vector3 position,
        Quaternion rotation)
    {
        if (IsDirty)
        {
            Station[] stations = FindObjectsByType<Station>(
                FindObjectsSortMode.None
            );

            foreach (Station station in stations)
            {
                if (station.IsSpawned &&
                    station.BlocksDirtyContainerPlacement(position))
                {
                    return;
                }
            }
        }

        base.ServerPlaceAtRpc(position, rotation);
    }

    /// <summary>
    /// Allows developers to test the synchronized cleanliness state.
    /// </summary>
    [Rpc(SendTo.Server)]
    public void RequestDebugSetDirtyRpc(
        bool dirty,
        RpcParams rpcParams = default)
    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD

        if (!IsHeldBy(rpcParams.Receive.SenderClientId) ||
            IsBeingConsumed)
            return;

        if (dirty)
        {
            ServerEmpty();
            ServerMarkDirty();
        }
        else
        {
            ServerClean();
        }

#endif
    }
}