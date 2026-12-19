namespace Merchello.Core.Products.Models;

/// <summary>
/// Runtime status of a product variant's sale schedule.
/// </summary>
public enum ProductSaleScheduleStatus
{
    /// <summary>
    /// Product is not marked on sale.
    /// </summary>
    None = 0,

    /// <summary>
    /// Product is actively on sale right now (either unscheduled manual sale or within [SaleStartUtc, SaleEndUtc]).
    /// </summary>
    Active = 10,

    /// <summary>
    /// Sale is scheduled for a future SaleStartUtc and is currently charging the regular price.
    /// </summary>
    Scheduled = 20,

    /// <summary>
    /// Sale window has passed SaleEndUtc and has automatically reverted to the regular price.
    /// </summary>
    Ended = 30
}
