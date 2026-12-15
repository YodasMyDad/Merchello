namespace Merchello.Widgets.Models;

public class MerchelloStarRatingViewModel
{
    public Guid ProductRootId { get; set; }

    public string ApiBase { get; set; } = "/api/merchello/storefront/reviews";

    public bool HideIfEmpty { get; set; }

    public bool Compact { get; set; }

    public string? ScrollTo { get; set; }

    public string? StoreKey { get; set; }

    public string? Culture { get; set; }

    public bool IncludeScript { get; set; }

    public string? CssClass { get; set; }
}
