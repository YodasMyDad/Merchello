namespace Merchello.Core.Accounting.Services;

/// <summary>
/// What an order still has to take from its warehouse, by product.
/// </summary>
/// <param name="Reserved">Items that count in the warehouse's reserved stock for this order.</param>
/// <param name="Unreserved">Items nothing is reserved for, because a late payment reopened the order.</param>
internal sealed record OrderStockNeeds(Dictionary<Guid, int> Reserved, Dictionary<Guid, int> Unreserved);
