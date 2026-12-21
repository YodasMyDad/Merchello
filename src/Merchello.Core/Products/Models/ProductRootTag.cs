namespace Merchello.Core.Products.Models;

/// <summary>
/// Join entity linking a <see cref="ProductRoot"/> to a normalized <see cref="ProductTag"/>.
/// </summary>
public class ProductRootTag
{
    public Guid ProductRootId { get; set; }

    public virtual ProductRoot ProductRoot { get; set; } = null!;

    public Guid ProductTagId { get; set; }

    public virtual ProductTag ProductTag { get; set; } = null!;
}
