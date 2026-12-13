public interface IProductItem
{
    ProductDefinition ProductDefinition { get; }
    bool IsBox { get; }
    bool IsPartiallyUsed { get; }
}