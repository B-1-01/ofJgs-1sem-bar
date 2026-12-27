using System;
using Unity.Netcode;
using UnityEngine;

public class PeanutBowl : DrinkContainer
{
    [Header("Bowl Configuration")]
    [Min(1f)]
    [SerializeField] private float maxPeanutsGrams = 150f;

    [Header("Live Readouts (Inspector Debug)")]
    [SerializeField] private float debugPeanutAmountGrams;
    [SerializeField] private float debugMaxPeanutsGrams;
    [SerializeField] private float debugFillRatio;
    [SerializeField] private bool debugIsDirty;
    [SerializeField] private bool debugIsBeingConsumed;

    public float MaxPeanutsGrams => maxPeanutsGrams;
    public float PeanutAmountGrams => GetIngredientAmount(IngredientType.Peanuts);
    public float RemainingCapacityGrams => Mathf.Max(0f, maxPeanutsGrams - PeanutAmountGrams);
    public float FillRatio => maxPeanutsGrams > 0f ? Mathf.Clamp01(PeanutAmountGrams / maxPeanutsGrams) : 0f;
    public bool HasPeanuts => PeanutAmountGrams > 0.01f;

    public event Action<PeanutBowl, float> PeanutAmountChanged;

    // Lifecycle

    protected override void Awake()
    {
        base.Awake();
        SyncBowlSpecs();
    }

    private void OnValidate()
    {
        maxPeanutsGrams = Mathf.Max(1f, maxPeanutsGrams);
        SyncBowlSpecs();
        UpdateDebugReadouts();
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn();

        SyncBowlSpecs();
        Ingredients.OnListChanged += HandleIngredientsChanged;

        UpdateDebugReadouts();
    }

    public override void OnNetworkDespawn()
    {
        Ingredients.OnListChanged -= HandleIngredientsChanged;
        base.OnNetworkDespawn();
    }

    protected override void Update()
    {
        UpdateDebugReadouts();
    }

    // Bowl Contents (Server)

    public override void ServerAddIngredient(IngredientType ingredient, float amountMl, float extraFoamMl = 0f)
    {
        // Bowls only hold peanuts, never drinks or foam
        if (ingredient != IngredientType.Peanuts)
            return;

        base.ServerAddIngredient(IngredientType.Peanuts, amountMl, 0f);
    }

    public override void ServerSetFoam(float foamMl)
    {
        // Bowls do not support foam
    }

    // Returns the actual grams added so dispensing stations can deduct the same amount
    public float ServerAddPeanuts(float grams)
    {
        if (!IsServer || !CanPrepare || grams <= 0f)
            return 0f;

        float clampedGrams = Mathf.Clamp(grams, 0f, RemainingCapacityGrams);
        if (clampedGrams <= 0f)
            return 0f;

        base.ServerAddIngredient(IngredientType.Peanuts, clampedGrams, 0f);
        return clampedGrams;
    }

    public void ServerSetPeanuts(float grams)
    {
        if (!IsServer || !CanPrepare)
            return;

        float clampedGrams = Mathf.Clamp(grams, 0f, maxPeanutsGrams);

        // Clear first so 0g does not leave an invalid 0-amount entry in Ingredients
        ServerEmpty();

        if (clampedGrams > 0.001f)
            base.ServerAddIngredient(IngredientType.Peanuts, clampedGrams, 0f);
    }

    // Sync

    private void SyncBowlSpecs()
    {
        glassType = GlassType.Bowl;
        // Base DrinkContainer uses maxCapacityMl as the generic numeric cap (grams here)
        maxCapacityMl = maxPeanutsGrams;
    }

    private void HandleIngredientsChanged(NetworkListEvent<PouredIngredient> changeEvent)
    {
        UpdateDebugReadouts();
        PeanutAmountChanged?.Invoke(this, PeanutAmountGrams);
    }

    private void UpdateDebugReadouts()
    {
        debugPeanutAmountGrams = PeanutAmountGrams;
        debugMaxPeanutsGrams = maxPeanutsGrams;
        debugFillRatio = FillRatio;
        debugIsDirty = IsDirty;
        debugIsBeingConsumed = IsBeingConsumed;
    }

    // Editor Testing

#if UNITY_EDITOR
    [ContextMenu("Test: Add 50g Peanuts")]
    private void EditorTestAdd50g()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        ServerAddPeanuts(50f);
    }

    [ContextMenu("Test: Set 100g Peanuts (Recipe)")]
    private void EditorTestSet100g()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        ServerSetPeanuts(100f);
    }

    [ContextMenu("Test: Fill 150g Peanuts")]
    private void EditorTestFillMax()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        ServerSetPeanuts(maxPeanutsGrams);
    }

    [ContextMenu("Test: Empty Bowl")]
    private void EditorTestEmpty()
    {
        if (!Application.isPlaying || !IsServer)
            return;

        ServerEmpty();
    }
#endif
}
