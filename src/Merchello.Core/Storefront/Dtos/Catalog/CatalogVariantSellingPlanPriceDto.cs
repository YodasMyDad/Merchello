namespace Merchello.Core.Storefront.Dtos.Catalog;

public class CatalogVariantSellingPlanPriceDto
{
    public Guid SellingPlanId { get; set; }
    public decimal UpfrontUnitPrice { get; set; }
    public string FormattedUpfrontUnitPrice { get; set; } = string.Empty;
    public decimal RecurringUnitPrice { get; set; }
    public string FormattedRecurringUnitPrice { get; set; } = string.Empty;
    public decimal SavingsPercentage { get; set; }
    public bool IsZeroUpfrontTrial { get; set; }
}
