using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

public enum StockZone
{
    Shelf,
    Station,
    World,
    Package
}

[Serializable]
public struct ProductStockSnapshot
{
    public string ProductId;
    public string DisplayName;
    public ProductCategory Category;
    public IngredientType IngredientType;
    public IngredientUnit ContentUnit;

    // Physical non-empty stock stored on shelves
    public int ShelfItemCount;
    public float ShelfContentAmount;

    // Physical non-empty stock installed in stations (slots, racks, and peanut machine hopper)
    public int StationContainerCount;
    public float StationContentAmount;
    public float StationHopperAmount;

    // Physical non-empty stock dropped in the world (e.g. delivery zone) or held by players
    public int WorldItemCount;
    public float WorldContentAmount;

    // Stock still sealed/unpacked inside Packages
    public int PackageCount;
    public int InPackagesItemCount;
    public float InPackagesContentAmount;

    // Pre-formatted summaries for Inspector / quick UI display (e.g. "550 L", "1.25 kg", "12 units")
    public string FormattedAvailableAmount;
    public string FormattedTotalAmount;

    // Derived totals distinguishing available (Shelf + Station + World) vs boxed (Package)
    public int AvailableItemCount => ShelfItemCount + StationContainerCount + WorldItemCount;
    public float AvailableContentAmount => ShelfContentAmount + StationContentAmount + WorldContentAmount;
    public int TotalItemCount => AvailableItemCount + InPackagesItemCount;
    public float TotalContentAmount => AvailableContentAmount + InPackagesContentAmount;

    public float AvailableLiters => ContentUnit == IngredientUnit.Milliliters ? AvailableContentAmount / 1000f : 0f;
    public float TotalLiters => ContentUnit == IngredientUnit.Milliliters ? TotalContentAmount / 1000f : 0f;
    public float AvailableKilograms => ContentUnit == IngredientUnit.Grams ? AvailableContentAmount / 1000f : 0f;
    public float TotalKilograms => ContentUnit == IngredientUnit.Grams ? TotalContentAmount / 1000f : 0f;
}

[Serializable]
public struct IngredientStockSnapshot
{
    public IngredientType Ingredient;
    public IngredientUnit Unit;
    public float ShelfAmount;
    public float StationAmount;
    public float WorldAmount;
    public float InPackagesAmount;

    public string FormattedAvailableAmount;
    public string FormattedTotalAmount;

    public float AvailableAmount => ShelfAmount + StationAmount + WorldAmount;
    public float TotalAmount => AvailableAmount + InPackagesAmount;

    public float AvailableLiters => Unit == IngredientUnit.Milliliters ? AvailableAmount / 1000f : 0f;
    public float TotalLiters => Unit == IngredientUnit.Milliliters ? TotalAmount / 1000f : 0f;
    public float AvailableKilograms => Unit == IngredientUnit.Grams ? AvailableAmount / 1000f : 0f;
    public float TotalKilograms => Unit == IngredientUnit.Grams ? TotalAmount / 1000f : 0f;
}

[Serializable]
public struct ContainerStockEntry
{
    public ulong NetworkObjectId;
    public string ProductId;
    public string DisplayName;
    public IngredientType Ingredient;
    public IngredientUnit Unit;
    public StockZone Zone;
    public string LocationName;
    public float RemainingAmount;
    public float MaxAmount;
    public string FormattedRemaining;
    public bool IsEmpty;
    public bool IsPartiallyUsed;
}

[Serializable]
public struct PackageStockEntry
{
    public ulong NetworkObjectId;
    public string ProductId;
    public string DisplayName;
    public int RemainingQuantity;
    public int MaxQuantity;
    public float TotalContentAmount;
    public string FormattedContent;
    public bool IsEmpty;
}

// Optional interface for custom multi-slot station holders (e.g. CocktailIngredientRack)
public interface IStationStockProvider
{
    bool IsStockProviderActive { get; }
    string StockLocationName { get; }
    void GetInstalledContainers(List<IngredientContainer> results);
}

// Read-only physical stock query service across Shelves, Stations (incl. Peanut hopper),
// World (dropped/held items), and Packages. Empty containers are excluded from counts.
public class StockManager : MonoBehaviour
{
    private static readonly HashSet<IStationStockProvider> ActiveStationProviders = new();

    public static StockManager Instance { get; private set; }

    public static void RegisterStationProvider(IStationStockProvider provider)
    {
        if (provider != null)
            ActiveStationProviders.Add(provider);
    }

    public static void UnregisterStationProvider(IStationStockProvider provider)
    {
        if (provider != null)
            ActiveStationProviders.Remove(provider);
    }

    public static string FormatContentAmount(float amount, IngredientUnit unit)
    {
        float safe = Mathf.Max(0f, amount);

        return unit switch
        {
            IngredientUnit.Milliliters => safe >= 1000f
                ? $"{safe / 1000f:0.##} L"
                : $"{safe:0.##} mL",
            IngredientUnit.Grams => safe >= 1000f
                ? $"{safe / 1000f:0.##} kg"
                : $"{safe:0.##} g",
            IngredientUnit.Units => $"{safe:0.##} units",
            _ => $"{safe:0.##}"
        };
    }

    [Header("Catalog")]
    [SerializeField] private ProductCatalog productCatalog;

    [Header("Live Readouts (Inspector Debug)")]
    [SerializeField] private bool liveInspectorRefresh = true;
    [Min(0.1f)]
    [SerializeField] private float inspectorRefreshInterval = 0.5f;
    [SerializeField] private List<ProductStockSnapshot> debugProductStocks = new();
    [SerializeField] private List<IngredientStockSnapshot> debugIngredientStocks = new();

    private readonly List<PickupItem> shelfItemBuffer = new();
    private readonly List<IngredientContainer> providerContainerBuffer = new();
    private float nextInspectorRefreshTime;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Debug.LogWarning("[StockManager] Multiple StockManager instances detected in scene.", this);
            return;
        }

        Instance = this;
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
    }

    private void Update()
    {
        if (!liveInspectorRefresh || Time.time < nextInspectorRefreshTime)
            return;

        nextInspectorRefreshTime = Time.time + inspectorRefreshInterval;
        RefreshDebugReadouts();
    }

    // Product Queries

    public ProductStockSnapshot GetProductStock(ProductDefinition product)
    {
        if (product == null)
            return default;

        return GetProductStock(product.ProductId, product);
    }

    public ProductStockSnapshot GetProductStock(string productId)
    {
        if (string.IsNullOrWhiteSpace(productId))
            return default;

        ProductDefinition def = ResolveProduct(productId);
        return GetProductStock(productId.Trim(), def);
    }

    public List<ProductStockSnapshot> GetAllProductStocks(bool includeZeroStockCatalogProducts = true)
    {
        Dictionary<string, ProductStockSnapshot> map = BuildProductStockMap(includeZeroStockCatalogProducts);
        List<ProductStockSnapshot> results = new(map.Count);

        foreach (KeyValuePair<string, ProductStockSnapshot> pair in map)
            results.Add(FinalizeProductSnapshot(pair.Value));

        results.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        return results;
    }

    public List<ProductStockSnapshot> GetZoneStock(StockZone zone)
    {
        Dictionary<string, ProductStockSnapshot> map = BuildProductStockMap(includeZeroStockCatalogProducts: false);
        List<ProductStockSnapshot> results = new();

        foreach (KeyValuePair<string, ProductStockSnapshot> pair in map)
        {
            ProductStockSnapshot snap = FinalizeProductSnapshot(pair.Value);
            bool hasInZone = zone switch
            {
                StockZone.Shelf   => snap.ShelfItemCount > 0 || snap.ShelfContentAmount > 0.001f,
                StockZone.Station => snap.StationContainerCount > 0 || snap.StationContentAmount > 0.001f,
                StockZone.World   => snap.WorldItemCount > 0 || snap.WorldContentAmount > 0.001f,
                StockZone.Package => snap.InPackagesItemCount > 0 || snap.PackageCount > 0,
                _                 => false
            };

            if (hasInZone)
                results.Add(snap);
        }

        results.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        return results;
    }

    public int GetAvailableItemCount(ProductDefinition product) => GetProductStock(product).AvailableItemCount;
    public int GetBoxedItemCount(ProductDefinition product) => GetProductStock(product).InPackagesItemCount;
    public float GetAvailableProductContent(ProductDefinition product) => GetProductStock(product).AvailableContentAmount;

    // Ingredient Queries

    public IngredientStockSnapshot GetIngredientStock(IngredientType ingredient)
    {
        if (ingredient == IngredientType.None)
            return default;

        Dictionary<IngredientType, IngredientStockSnapshot> map = BuildIngredientStockMap();
        if (map.TryGetValue(ingredient, out IngredientStockSnapshot snap))
            return FinalizeIngredientSnapshot(snap);

        return FinalizeIngredientSnapshot(new IngredientStockSnapshot { Ingredient = ingredient });
    }

    public List<IngredientStockSnapshot> GetAllIngredientStocks(bool includeZeroStock = false)
    {
        Dictionary<IngredientType, IngredientStockSnapshot> map = BuildIngredientStockMap();
        List<IngredientStockSnapshot> results = new();

        if (includeZeroStock)
        {
            foreach (IngredientType type in Enum.GetValues(typeof(IngredientType)))
            {
                if (type == IngredientType.None || type == IngredientType.BeerFoam)
                    continue;

                IngredientStockSnapshot snap = map.TryGetValue(type, out IngredientStockSnapshot found)
                    ? found
                    : new IngredientStockSnapshot { Ingredient = type };
                results.Add(FinalizeIngredientSnapshot(snap));
            }
        }
        else
        {
            foreach (KeyValuePair<IngredientType, IngredientStockSnapshot> pair in map)
                results.Add(FinalizeIngredientSnapshot(pair.Value));
        }

        results.Sort((a, b) => a.Ingredient.CompareTo(b.Ingredient));
        return results;
    }

    public float GetAvailableIngredientAmount(IngredientType ingredient) => GetIngredientStock(ingredient).AvailableAmount;

    // Per-Container & Per-Package Queries

    public List<ContainerStockEntry> GetContainerEntries(
        ProductDefinition filterProduct = null,
        StockZone? filterZone = null,
        bool includeEmpty = false)
    {
        List<ContainerStockEntry> results = new();
        HashSet<ulong> seenIds = new();

        // Collect shelf & station IDs first so World pass never double-counts them
        foreach (ShelfSection shelf in ShelfSection.AllActiveSections)
        {
            if (shelf == null || !shelf.IsSpawned)
                continue;

            shelfItemBuffer.Clear();
            shelf.GetStoredItems(shelfItemBuffer);

            for (int i = 0; i < shelfItemBuffer.Count; i++)
            {
                if (shelfItemBuffer[i] is not IngredientContainer container)
                    continue;

                if (!seenIds.Add(container.NetworkObjectId))
                    continue;

                if (!filterZone.HasValue || filterZone.Value == StockZone.Shelf)
                    TryAddContainerEntry(results, container, StockZone.Shelf, shelf.name, filterProduct, includeEmpty);
            }
        }

        foreach (StationIngredientSlot slot in StationIngredientSlot.AllActiveSlots)
        {
            if (slot == null || !slot.IsSpawned)
                continue;

            IngredientContainer container = slot.InstalledContainer;
            if (container == null || !container.IsSpawned || !seenIds.Add(container.NetworkObjectId))
                continue;

            if (!filterZone.HasValue || filterZone.Value == StockZone.Station)
                TryAddContainerEntry(results, container, StockZone.Station, slot.name, filterProduct, includeEmpty);
        }

        foreach (IStationStockProvider provider in ActiveStationProviders)
        {
            if (provider == null || !provider.IsStockProviderActive)
                continue;

            providerContainerBuffer.Clear();
            provider.GetInstalledContainers(providerContainerBuffer);

            for (int i = 0; i < providerContainerBuffer.Count; i++)
            {
                IngredientContainer container = providerContainerBuffer[i];
                if (container == null || !container.IsSpawned || !seenIds.Add(container.NetworkObjectId))
                    continue;

                if (!filterZone.HasValue || filterZone.Value == StockZone.Station)
                    TryAddContainerEntry(results, container, StockZone.Station, provider.StockLocationName, filterProduct, includeEmpty);
            }
        }

        if (!filterZone.HasValue || filterZone.Value == StockZone.World)
        {
            foreach (IngredientContainer container in IngredientContainer.AllActiveContainers)
            {
                if (container == null || !container.IsSpawned || !seenIds.Add(container.NetworkObjectId))
                    continue;

                string location = container.IsHeld ? "Held" : "Dropped";
                TryAddContainerEntry(results, container, StockZone.World, location, filterProduct, includeEmpty);
            }
        }

        return results;
    }

    public List<PackageStockEntry> GetPackageEntries(ProductDefinition filterProduct = null, bool includeEmpty = false)
    {
        List<PackageStockEntry> results = new();

        foreach (Package pkg in Package.AllActivePackages)
        {
            if (pkg == null || !pkg.IsSpawned)
                continue;

            if (!includeEmpty && pkg.IsEmpty)
                continue;

            ProductDefinition def = pkg.ProductDefinition;
            if (filterProduct != null && def != filterProduct)
                continue;

            float unitContent = def != null && def.HasIngredientContent ? def.InitialContentAmount : 0f;
            float totalContent = pkg.RemainingQuantity * unitContent;
            IngredientUnit unit = def != null ? def.ContentUnit : IngredientUnit.Units;

            results.Add(new PackageStockEntry
            {
                NetworkObjectId = pkg.NetworkObjectId,
                ProductId = pkg.ProductId,
                DisplayName = def != null && !string.IsNullOrWhiteSpace(def.DisplayName) ? def.DisplayName : pkg.ProductId,
                RemainingQuantity = pkg.RemainingQuantity,
                MaxQuantity = pkg.MaxQuantity,
                TotalContentAmount = totalContent,
                FormattedContent = FormatContentAmount(totalContent, unit),
                IsEmpty = pkg.IsEmpty
            });
        }

        return results;
    }

    // Aggregation Internals

    private ProductStockSnapshot GetProductStock(string productId, ProductDefinition productDef)
    {
        Dictionary<string, ProductStockSnapshot> map = BuildProductStockMap(includeZeroStockCatalogProducts: false);
        string key = NormalizeKey(productId);

        if (!string.IsNullOrEmpty(key) && map.TryGetValue(key, out ProductStockSnapshot found))
            return FinalizeProductSnapshot(found);

        ProductStockSnapshot empty = productDef != null
            ? CreateEmptyProductSnapshot(productDef)
            : new ProductStockSnapshot { ProductId = key, DisplayName = key };

        return FinalizeProductSnapshot(empty);
    }

    private Dictionary<string, ProductStockSnapshot> BuildProductStockMap(bool includeZeroStockCatalogProducts)
    {
        Dictionary<string, ProductStockSnapshot> map = new(StringComparer.OrdinalIgnoreCase);
        HashSet<ulong> seenItemIds = new();

        if (includeZeroStockCatalogProducts && productCatalog != null)
        {
            IReadOnlyList<ProductDefinition> allProducts = productCatalog.Products;
            for (int i = 0; i < allProducts.Count; i++)
            {
                ProductDefinition def = allProducts[i];
                if (def == null)
                    continue;

                string key = GetProductKey(def);
                if (!string.IsNullOrEmpty(key) && !map.ContainsKey(key))
                    map.Add(key, CreateEmptyProductSnapshot(def));
            }
        }

        // Shelves
        foreach (ShelfSection shelf in ShelfSection.AllActiveSections)
        {
            if (shelf == null || !shelf.IsSpawned)
                continue;

            shelfItemBuffer.Clear();
            shelf.GetStoredItems(shelfItemBuffer);

            for (int i = 0; i < shelfItemBuffer.Count; i++)
            {
                PickupItem item = shelfItemBuffer[i];
                if (item == null || !item.IsSpawned || !seenItemIds.Add(item.NetworkObjectId))
                    continue;

                if (item is not IProductItem productItem || productItem.ProductDefinition == null)
                    continue;

                ProductDefinition def = productItem.ProductDefinition;
                if (item is IngredientContainer container)
                {
                    if (container.IsEmpty)
                        continue;

                    ProductStockSnapshot snap = GetOrCreateSnapshot(map, def);
                    snap.ShelfItemCount++;
                    snap.ShelfContentAmount += container.RemainingAmount;
                    map[snap.ProductId] = snap;
                }
                else
                {
                    ProductStockSnapshot snap = GetOrCreateSnapshot(map, def);
                    snap.ShelfItemCount++;
                    if (def.HasIngredientContent)
                        snap.ShelfContentAmount += def.InitialContentAmount;
                    map[snap.ProductId] = snap;
                }
            }
        }

        // Stations (individual slots, multi-slot providers, and peanut machine internal hoppers)
        foreach (StationIngredientSlot slot in StationIngredientSlot.AllActiveSlots)
        {
            if (slot == null || !slot.IsSpawned)
                continue;

            AddStationContainer(map, seenItemIds, slot.InstalledContainer);
        }

        foreach (IStationStockProvider provider in ActiveStationProviders)
        {
            if (provider == null || !provider.IsStockProviderActive)
                continue;

            providerContainerBuffer.Clear();
            provider.GetInstalledContainers(providerContainerBuffer);

            for (int i = 0; i < providerContainerBuffer.Count; i++)
                AddStationContainer(map, seenItemIds, providerContainerBuffer[i]);
        }

        foreach (PeanutsStation station in PeanutsStation.AllActiveStations)
        {
            if (station == null || !station.IsSpawned || station.StoredPeanutsGrams <= 0.001f)
                continue;

            ProductDefinition peanutDef = station.PeanutSackProduct ?? FindProductForIngredient(IngredientType.Peanuts);
            if (peanutDef == null)
                continue;

            ProductStockSnapshot snap = GetOrCreateSnapshot(map, peanutDef);
            snap.StationHopperAmount += station.StoredPeanutsGrams;
            snap.StationContentAmount += station.StoredPeanutsGrams;
            map[snap.ProductId] = snap;
        }

        // World (dropped or held non-empty IngredientContainers not on any shelf or station)
        foreach (IngredientContainer container in IngredientContainer.AllActiveContainers)
        {
            if (container == null || !container.IsSpawned || !seenItemIds.Add(container.NetworkObjectId))
                continue;

            if (container.IsEmpty || container.ProductDefinition == null)
                continue;

            ProductStockSnapshot snap = GetOrCreateSnapshot(map, container.ProductDefinition);
            snap.WorldItemCount++;
            snap.WorldContentAmount += container.RemainingAmount;
            map[snap.ProductId] = snap;
        }

        // Packages (boxed stock)
        foreach (Package pkg in Package.AllActivePackages)
        {
            if (pkg == null || !pkg.IsSpawned || pkg.IsEmpty)
                continue;

            ProductDefinition def = pkg.ProductDefinition;
            if (def == null)
                continue;

            ProductStockSnapshot snap = GetOrCreateSnapshot(map, def);
            snap.PackageCount++;
            snap.InPackagesItemCount += pkg.RemainingQuantity;

            if (def.HasIngredientContent)
                snap.InPackagesContentAmount += pkg.RemainingQuantity * def.InitialContentAmount;

            map[snap.ProductId] = snap;
        }

        return map;
    }

    private void AddStationContainer(
        Dictionary<string, ProductStockSnapshot> map,
        HashSet<ulong> seenItemIds,
        IngredientContainer container)
    {
        if (container == null || !container.IsSpawned || !seenItemIds.Add(container.NetworkObjectId))
            return;

        if (container.IsEmpty)
            return;

        ProductDefinition def = container.ProductDefinition;
        if (def == null)
            return;

        ProductStockSnapshot snap = GetOrCreateSnapshot(map, def);
        snap.StationContainerCount++;
        snap.StationContentAmount += container.RemainingAmount;
        map[snap.ProductId] = snap;
    }

    private Dictionary<IngredientType, IngredientStockSnapshot> BuildIngredientStockMap()
    {
        Dictionary<IngredientType, IngredientStockSnapshot> map = new();
        HashSet<ulong> seenIds = new();

        // Shelves
        foreach (ShelfSection shelf in ShelfSection.AllActiveSections)
        {
            if (shelf == null || !shelf.IsSpawned)
                continue;

            shelfItemBuffer.Clear();
            shelf.GetStoredItems(shelfItemBuffer);

            for (int i = 0; i < shelfItemBuffer.Count; i++)
            {
                if (shelfItemBuffer[i] is not IngredientContainer container)
                    continue;

                if (!container.IsSpawned || !seenIds.Add(container.NetworkObjectId))
                    continue;

                if (container.IsEmpty || container.IngredientType == IngredientType.None)
                    continue;

                IngredientStockSnapshot snap = GetOrCreateIngredientSnapshot(map, container.IngredientType, container.ContentUnit);
                snap.ShelfAmount += container.RemainingAmount;
                map[container.IngredientType] = snap;
            }
        }

        // Station slots & multi-slot providers
        foreach (StationIngredientSlot slot in StationIngredientSlot.AllActiveSlots)
        {
            if (slot == null || !slot.IsSpawned)
                continue;

            AddStationIngredient(map, seenIds, slot.InstalledContainer);
        }

        foreach (IStationStockProvider provider in ActiveStationProviders)
        {
            if (provider == null || !provider.IsStockProviderActive)
                continue;

            providerContainerBuffer.Clear();
            provider.GetInstalledContainers(providerContainerBuffer);

            for (int i = 0; i < providerContainerBuffer.Count; i++)
                AddStationIngredient(map, seenIds, providerContainerBuffer[i]);
        }

        // Peanut machine internal hoppers
        foreach (PeanutsStation station in PeanutsStation.AllActiveStations)
        {
            if (station == null || !station.IsSpawned || station.StoredPeanutsGrams <= 0.001f)
                continue;

            IngredientStockSnapshot snap = GetOrCreateIngredientSnapshot(map, IngredientType.Peanuts, IngredientUnit.Grams);
            snap.StationAmount += station.StoredPeanutsGrams;
            map[IngredientType.Peanuts] = snap;
        }

        // World (dropped or held non-empty containers)
        foreach (IngredientContainer container in IngredientContainer.AllActiveContainers)
        {
            if (container == null || !container.IsSpawned || !seenIds.Add(container.NetworkObjectId))
                continue;

            if (container.IsEmpty || container.IngredientType == IngredientType.None)
                continue;

            IngredientStockSnapshot snap = GetOrCreateIngredientSnapshot(map, container.IngredientType, container.ContentUnit);
            snap.WorldAmount += container.RemainingAmount;
            map[container.IngredientType] = snap;
        }

        // Packages
        foreach (Package pkg in Package.AllActivePackages)
        {
            if (pkg == null || !pkg.IsSpawned || pkg.IsEmpty)
                continue;

            ProductDefinition def = pkg.ProductDefinition;
            if (def == null || !def.HasIngredientContent)
                continue;

            IngredientStockSnapshot snap = GetOrCreateIngredientSnapshot(map, def.IngredientType, def.ContentUnit);
            snap.InPackagesAmount += pkg.RemainingQuantity * def.InitialContentAmount;
            map[def.IngredientType] = snap;
        }

        return map;
    }

    private static void AddStationIngredient(
        Dictionary<IngredientType, IngredientStockSnapshot> map,
        HashSet<ulong> seenIds,
        IngredientContainer container)
    {
        if (container == null || !container.IsSpawned || !seenIds.Add(container.NetworkObjectId))
            return;

        if (container.IsEmpty || container.IngredientType == IngredientType.None)
            return;

        IngredientStockSnapshot snap = GetOrCreateIngredientSnapshot(map, container.IngredientType, container.ContentUnit);
        snap.StationAmount += container.RemainingAmount;
        map[container.IngredientType] = snap;
    }

    private static void TryAddContainerEntry(
        List<ContainerStockEntry> results,
        IngredientContainer container,
        StockZone zone,
        string locationName,
        ProductDefinition filterProduct,
        bool includeEmpty)
    {
        if (!includeEmpty && container.IsEmpty)
            return;

        if (filterProduct != null && container.ProductDefinition != filterProduct)
            return;

        results.Add(CreateContainerEntry(container, zone, locationName));
    }

    private ProductDefinition ResolveProduct(string productId)
    {
        ProductDefinition found = productCatalog != null ? productCatalog.FindById(productId) : null;
        return found != null ? found : ProductCatalog.FindByIdFallback(productId);
    }

    private ProductDefinition FindProductForIngredient(IngredientType ingredient)
    {
        if (productCatalog != null)
        {
            IReadOnlyList<ProductDefinition> all = productCatalog.Products;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null && all[i].IngredientType == ingredient)
                    return all[i];
            }
        }

        ProductDefinition[] loaded = Resources.FindObjectsOfTypeAll<ProductDefinition>();
        for (int i = 0; i < loaded.Length; i++)
        {
            if (loaded[i] != null && loaded[i].IngredientType == ingredient)
                return loaded[i];
        }

        return null;
    }

    private static ProductStockSnapshot GetOrCreateSnapshot(
        Dictionary<string, ProductStockSnapshot> map,
        ProductDefinition def)
    {
        string key = GetProductKey(def);
        if (map.TryGetValue(key, out ProductStockSnapshot existing))
            return existing;

        ProductStockSnapshot created = CreateEmptyProductSnapshot(def);
        map[key] = created;
        return created;
    }

    private static ProductStockSnapshot CreateEmptyProductSnapshot(ProductDefinition def)
    {
        return new ProductStockSnapshot
        {
            ProductId = GetProductKey(def),
            DisplayName = !string.IsNullOrWhiteSpace(def.DisplayName) ? def.DisplayName : def.name,
            Category = def.Category,
            IngredientType = def.IngredientType,
            ContentUnit = def.ContentUnit
        };
    }

    private static ProductStockSnapshot FinalizeProductSnapshot(ProductStockSnapshot snap)
    {
        snap.FormattedAvailableAmount = FormatContentAmount(snap.AvailableContentAmount, snap.ContentUnit);
        snap.FormattedTotalAmount = FormatContentAmount(snap.TotalContentAmount, snap.ContentUnit);
        return snap;
    }

    private static IngredientStockSnapshot GetOrCreateIngredientSnapshot(
        Dictionary<IngredientType, IngredientStockSnapshot> map,
        IngredientType ingredient,
        IngredientUnit unit)
    {
        if (map.TryGetValue(ingredient, out IngredientStockSnapshot existing))
            return existing;

        return new IngredientStockSnapshot
        {
            Ingredient = ingredient,
            Unit = unit
        };
    }

    private static IngredientStockSnapshot FinalizeIngredientSnapshot(IngredientStockSnapshot snap)
    {
        snap.FormattedAvailableAmount = FormatContentAmount(snap.AvailableAmount, snap.Unit);
        snap.FormattedTotalAmount = FormatContentAmount(snap.TotalAmount, snap.Unit);
        return snap;
    }

    private static ContainerStockEntry CreateContainerEntry(IngredientContainer container, StockZone zone, string locationName)
    {
        ProductDefinition def = container.ProductDefinition;
        return new ContainerStockEntry
        {
            NetworkObjectId = container.NetworkObjectId,
            ProductId = def != null ? GetProductKey(def) : string.Empty,
            DisplayName = container.ObjectName,
            Ingredient = container.IngredientType,
            Unit = container.ContentUnit,
            Zone = zone,
            LocationName = locationName,
            RemainingAmount = container.RemainingAmount,
            MaxAmount = container.MaxAmount,
            FormattedRemaining = FormatContentAmount(container.RemainingAmount, container.ContentUnit),
            IsEmpty = container.IsEmpty,
            IsPartiallyUsed = container.IsPartiallyUsed
        };
    }

    private static string GetProductKey(ProductDefinition def)
    {
        if (def == null)
            return string.Empty;

        return !string.IsNullOrWhiteSpace(def.ProductId)
            ? def.ProductId.Trim()
            : def.name;
    }

    private static string NormalizeKey(string id)
    {
        return string.IsNullOrWhiteSpace(id) ? string.Empty : id.Trim();
    }

    private void RefreshDebugReadouts()
    {
        debugProductStocks = GetAllProductStocks(includeZeroStockCatalogProducts: true);
        debugIngredientStocks = GetAllIngredientStocks(includeZeroStock: false);
    }

    // Editor Debug

    [ContextMenu("Log Full Stock Report")]
    private void LogFullStockReport()
    {
        List<ProductStockSnapshot> products = GetAllProductStocks(includeZeroStockCatalogProducts: true);
        List<IngredientStockSnapshot> ingredients = GetAllIngredientStocks(includeZeroStock: false);

        StringBuilder sb = new();
        sb.AppendLine("[StockManager] === Stock Report ===");

        for (int i = 0; i < products.Count; i++)
        {
            ProductStockSnapshot p = products[i];
            sb.AppendLine(
                $"  {p.AvailableItemCount}x '{p.DisplayName}' ({p.FormattedAvailableAmount}) " +
                $"[Shelf: {p.ShelfItemCount}, Station: {p.StationContainerCount}, World/Held: {p.WorldItemCount}] | " +
                $"In Packages: {p.InPackagesItemCount} across {p.PackageCount} box(es) ({FormatContentAmount(p.InPackagesContentAmount, p.ContentUnit)}) | " +
                $"Total: {p.TotalItemCount} ({p.FormattedTotalAmount})");
        }

        if (ingredients.Count > 0)
        {
            sb.AppendLine("  --- By Ingredient ---");
            for (int i = 0; i < ingredients.Count; i++)
            {
                IngredientStockSnapshot ing = ingredients[i];
                sb.AppendLine(
                    $"  {ing.Ingredient}: Available {ing.FormattedAvailableAmount} " +
                    $"(Shelf: {FormatContentAmount(ing.ShelfAmount, ing.Unit)}, " +
                    $"Station: {FormatContentAmount(ing.StationAmount, ing.Unit)}, " +
                    $"World/Held: {FormatContentAmount(ing.WorldAmount, ing.Unit)}) | " +
                    $"In Packages: {FormatContentAmount(ing.InPackagesAmount, ing.Unit)} | " +
                    $"Total: {ing.FormattedTotalAmount}");
            }
        }

        Debug.Log(sb.ToString(), this);
    }
}
