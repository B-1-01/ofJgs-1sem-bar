using UnityEngine;

[RequireComponent(typeof(Collider))]
[RequireComponent(typeof(Outline))]
public class CocktailIngredientSource : MonoBehaviour
{
    [Header("Ingredient Settings")]
    [SerializeField] private IngredientType ingredient = IngredientType.Rum;
    [SerializeField] private bool continuousPour = true;
    [SerializeField] private float pourRatePerSecond = 5f;
    [SerializeField] private float amountPerClick = 1f;

    [Header("Restock Slot")]
    [SerializeField] private StationIngredientSlot ingredientSlot;

    [Header("Visual Feedback")]
    [SerializeField] private Outline outline;

    public IngredientType Ingredient => ingredientSlot != null && ingredientSlot.RequiredIngredient != IngredientType.None
        ? ingredientSlot.RequiredIngredient
        : ingredient;
    public bool ContinuousPour => continuousPour;
    public float PourRatePerSecond => pourRatePerSecond;
    public float AmountPerClick => amountPerClick;

    public StationIngredientSlot IngredientSlot => ingredientSlot;
    public IngredientContainer InstalledContainer => ingredientSlot != null ? ingredientSlot.InstalledContainer : null;
    public bool HasInstalledContainer => ingredientSlot != null && ingredientSlot.HasInstalledContainer;
    public bool HasAvailableIngredient => ingredientSlot != null && ingredientSlot.HasAvailableIngredient;
    public bool NeedsReplacement => ingredientSlot != null && ingredientSlot.NeedsReplacement;

    private void Awake()
    {
        if (outline == null)
            outline = GetComponent<Outline>();

        if (ingredientSlot == null)
            ingredientSlot = GetComponentInParent<StationIngredientSlot>();
    }

    private void Start()
    {
        if (outline != null) outline.enabled = false;
    }

    public void SetHighlighted(bool highlighted)
    {
        if (outline != null)
            outline.enabled = highlighted;
    }
}