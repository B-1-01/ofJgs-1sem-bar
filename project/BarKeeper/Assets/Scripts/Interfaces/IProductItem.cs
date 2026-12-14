public interface IProductItem
{
    ProductDefinition ProductDefinition { get; }
    bool IsPartiallyUsed { get; }
}