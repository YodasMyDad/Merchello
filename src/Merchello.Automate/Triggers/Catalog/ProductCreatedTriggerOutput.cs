using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Catalog;

public sealed class ProductCreatedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid ProductRootId { get; init; }
    public string? RootName { get; init; }
    public string? RootUrl { get; init; }
    public bool IsDigitalProduct { get; init; }
    public bool AllowExternalCarrierShipping { get; init; }
    public int VariantCount { get; init; }
    public string? PrimarySku { get; init; }
    public decimal? MinPrice { get; init; }
    public decimal? MaxPrice { get; init; }
    public DateTime OccurredAtUtc { get; init; }
}
