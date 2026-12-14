using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Central catalog of ProductDefinitions so networked objects (Packages, Delivery Dock, Stock queries)
/// can resolve any productId back to its ScriptableObject definition on both Host and Clients.
/// </summary>
[CreateAssetMenu(
    fileName = "ProductCatalog",
    menuName = "Barkeeper/Products/Product Catalog")]
public class ProductCatalog : ScriptableObject
{
    [SerializeField] private Sprite placeholderIcon;
    [SerializeField] private List<ProductDefinition> products = new();

    public Sprite PlaceholderIcon => placeholderIcon;
    public IReadOnlyList<ProductDefinition> Products => products;

    /// <summary>
    /// Returns the product's Icon if set, otherwise the shared catalog PlaceholderIcon.
    /// </summary>
    public Sprite GetIconOrPlaceholder(ProductDefinition product)
    {
        if (product != null && product.Icon != null)
            return product.Icon;

        return placeholderIcon;
    }

    /// <summary>
    /// Looks up a ProductDefinition by its unique ProductId.
    /// </summary>
    public ProductDefinition FindById(string productId)
    {
        if (string.IsNullOrWhiteSpace(productId))
            return null;

        string trimmed = productId.Trim();

        for (int i = 0; i < products.Count; i++)
        {
            ProductDefinition product = products[i];
            if (product != null &&
                !string.IsNullOrWhiteSpace(product.ProductId) &&
                product.ProductId.Trim() == trimmed)
            {
                return product;
            }
        }

        return null;
    }

    /// <summary>
    /// Fallback lookup scanning loaded ProductDefinition assets if no catalog reference was assigned.
    /// </summary>
    public static ProductDefinition FindByIdFallback(string productId)
    {
        if (string.IsNullOrWhiteSpace(productId))
            return null;

        string trimmed = productId.Trim();
        ProductDefinition[] allLoaded = Resources.FindObjectsOfTypeAll<ProductDefinition>();

        for (int i = 0; i < allLoaded.Length; i++)
        {
            ProductDefinition product = allLoaded[i];
            if (product != null &&
                !string.IsNullOrWhiteSpace(product.ProductId) &&
                product.ProductId.Trim() == trimmed)
            {
                return product;
            }
        }

        return null;
    }
}
