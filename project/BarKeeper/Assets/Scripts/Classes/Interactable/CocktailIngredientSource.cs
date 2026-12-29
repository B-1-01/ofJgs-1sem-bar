using UnityEngine;

[RequireComponent(typeof(Collider))]
public class CocktailIngredientSource : MonoBehaviour
{
    private const float Epsilon = 0.0001f;

    [Header("Ingredient Settings")]
    [SerializeField] private IngredientType ingredient = IngredientType.Rum;
    [SerializeField] private bool continuousPour = true;
    [Min(0.01f)]
    [SerializeField] private float pourRatePerSecond = 5f;
    [Min(0.01f)]
    [SerializeField] private float amountPerClick = 1f;

    [Header("Restock Slot")]
    [SerializeField] private StationIngredientSlot ingredientSlot;

    [Header("Visual Feedback (Optional Fallback)")]
    [SerializeField] private Outline fallbackOutline;

    private IngredientContainer highlightedContainer;

    public IngredientType Ingredient =>
        ingredientSlot != null && ingredientSlot.RequiredIngredient != IngredientType.None
            ? ingredientSlot.RequiredIngredient
            : ingredient;

    public bool ContinuousPour => continuousPour;
    public float PourRatePerSecond => pourRatePerSecond;
    public float AmountPerClick => amountPerClick;
    public float RequestedAmount => continuousPour ? pourRatePerSecond : amountPerClick;

    public StationIngredientSlot IngredientSlot => ingredientSlot;
    public IngredientContainer InstalledContainer => ingredientSlot != null ? ingredientSlot.InstalledContainer : null;
    public bool HasInstalledContainer => ingredientSlot != null && ingredientSlot.HasInstalledContainer;
    public bool HasAvailableIngredient => ingredientSlot != null && ingredientSlot.HasAvailableIngredient;
    public bool NeedsReplacement => ingredientSlot != null && ingredientSlot.NeedsReplacement;

    private void Awake()
    {
        if (fallbackOutline == null)
            fallbackOutline = GetComponent<Outline>();

        ResolveSlot();
    }

    private void Start()
    {
        if (fallbackOutline != null)
            fallbackOutline.enabled = false;
    }

    private void OnValidate()
    {
        pourRatePerSecond = Mathf.Max(0.01f, pourRatePerSecond);
        amountPerClick = Mathf.Max(0.01f, amountPerClick);

        if (ingredientSlot != null && ingredientSlot.RequiredIngredient != IngredientType.None)
            ingredient = ingredientSlot.RequiredIngredient;
    }

    public void ResolveSlot(StationIngredientSlot fallbackSlot = null)
    {
        if (ingredientSlot == null)
            ingredientSlot = GetComponent<StationIngredientSlot>();

        if (ingredientSlot == null)
            ingredientSlot = GetComponentInParent<StationIngredientSlot>();

        if (ingredientSlot == null && fallbackSlot != null)
            ingredientSlot = fallbackSlot;
    }

    public bool CanPourNow()
    {
        if (!HasAvailableIngredient)
            return false;

        IngredientContainer container = InstalledContainer;
        if (container == null || !container.IsSpawned)
            return false;

        if (!continuousPour && container.ContentUnit == IngredientUnit.Units)
            return container.HasEnough(amountPerClick);

        return container.RemainingAmount > Epsilon;
    }

    // Server-only authoritative consumption clamped to both glass space and container stock
    public bool ServerTryConsumeForGlass(float maxAddableToGlass, out float consumedAmount)
    {
        consumedAmount = 0f;

        if (ingredientSlot == null || !ingredientSlot.IsServer || !ingredientSlot.IsSpawned)
            return false;

        IngredientType expectedIngredient = Ingredient;
        if (expectedIngredient == IngredientType.None || maxAddableToGlass <= Epsilon)
            return false;

        IngredientContainer container = ingredientSlot.InstalledContainer;
        if (container == null || !container.IsSpawned || container.IsEmpty)
            return false;

        if (container.IngredientType != expectedIngredient)
            return false;

        float desiredAmount = RequestedAmount;
        if (desiredAmount <= Epsilon)
            return false;

        // Whole-unit ingredients (e.g. lime, ice) require a full unit in both container and glass
        if (!continuousPour && container.ContentUnit == IngredientUnit.Units)
        {
            if (maxAddableToGlass + Epsilon < desiredAmount)
                return false;

            if (!container.ServerTryConsumeExact(desiredAmount))
                return false;

            consumedAmount = desiredAmount;
            return true;
        }

        float requested = Mathf.Min(desiredAmount, maxAddableToGlass);
        consumedAmount = container.ServerConsume(requested);
        return consumedAmount > Epsilon;
    }

    public void SetHighlighted(bool highlighted)
    {
        if (!highlighted)
        {
            if (highlightedContainer != null)
            {
                highlightedContainer.OnFocusExit();
                highlightedContainer = null;
            }

            if (fallbackOutline != null)
                fallbackOutline.enabled = false;

            return;
        }

        IngredientContainer container = InstalledContainer;
        if (container != null)
        {
            if (highlightedContainer != null && highlightedContainer != container)
                highlightedContainer.OnFocusExit();

            highlightedContainer = container;
            highlightedContainer.OnFocusEnter();

            if (fallbackOutline != null)
                fallbackOutline.enabled = false;
            return;
        }

        if (fallbackOutline != null)
            fallbackOutline.enabled = false;
    }
}