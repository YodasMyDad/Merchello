namespace Merchello.Core.Storefront.Dtos.Catalog;

public class CatalogSellingPlanGroupDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool AllowOneTimePurchase { get; set; } = true;
    public int SortOrder { get; set; }
    public List<CatalogSellingPlanDto> SellingPlans { get; set; } = [];
}
