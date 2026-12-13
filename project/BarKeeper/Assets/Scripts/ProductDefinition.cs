using UnityEngine;

public enum ProductCategory
{
    Bottle,
    Barrel,
    Fruit,
    Ice,
    Snack,
    Glassware,
    Container
}

[CreateAssetMenu(
    fileName = "Product_",
    menuName = "Barkeeper/Products/Product Definition")]
public class ProductDefinition : ScriptableObject
{
    
    [Header("Identification")]
    [SerializeField] private string productId;
    [SerializeField] private string displayName;
    [SerializeField] private Sprite icon; // Para o PC
    [SerializeField] private ProductCategory category;

    [Header("Prefabs")]
    [SerializeField] private GameObject itemPrefab;
    [SerializeField] private GameObject boxPrefab;

    [Header("Purchasing & Packaging")]
    [Min(0f)][SerializeField] private float purchasePrice;
    [Min(1)][SerializeField] private int quantityPerPackage = 1;
    [Min(0f)][SerializeField] private float weight = 0f;
    [Min(0)] [SerializeField] private int maxShelfQuantity = 1;

    [Header("Initial Content")]
    [SerializeField] private IngredientType ingredientType;
    [SerializeField] private IngredientUnit contentUnit;
    [Min(0f)]
    [SerializeField] private float initialContentAmount;
    [SerializeField] private bool destroyIfEmpty;

    [Header("Glassware")]
    [SerializeField] private GlassType glassType;


    // Public Getters
    public string ProductId => productId;
    public string DisplayName => displayName;
    public Sprite Icon => icon;
    public ProductCategory Category => category;
    public GameObject ItemPrefab => itemPrefab;
    public GameObject BoxPrefab => boxPrefab;
    public float PurchasePrice => purchasePrice;
    public int QuantityPerPackage => quantityPerPackage;
    public float Weight => weight;
    public IngredientType IngredientType => ingredientType;
    public IngredientUnit ContentUnit => contentUnit;
    public float InitialContentAmount => initialContentAmount;
    public bool DestroyIfEmpty => destroyIfEmpty;
    public GlassType GlassType => glassType;
    public bool HasIngredientContent => ingredientType != IngredientType.None &&    initialContentAmount > 0f;
    public int MaxShelfQuantity => maxShelfQuantity;
    public bool AllowOnShelf => maxShelfQuantity > 0;

    
    // Validate
    private void OnValidate()
    {
        if (float.IsNaN(purchasePrice) || float.IsInfinity(purchasePrice))
            purchasePrice = 0f;
        purchasePrice = Mathf.Max(0f, Mathf.Round(purchasePrice * 100f) / 100f);

        quantityPerPackage = Mathf.Max(1, quantityPerPackage);
        maxShelfQuantity = Mathf.Max(0, maxShelfQuantity);

        if (float.IsNaN(initialContentAmount) || float.IsInfinity(initialContentAmount))
            initialContentAmount = 0f;
        initialContentAmount = ingredientType == IngredientType.None
            ? 0f
            : Mathf.Max(0f, initialContentAmount);

        if (category != ProductCategory.Glassware) glassType = GlassType.None;
    }
}