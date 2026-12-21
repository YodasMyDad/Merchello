namespace Merchello.Widgets.Models;

public class MerchelloProductReviewsViewModel
{
    public Guid ProductRootId { get; set; }

    public Guid? ProductId { get; set; }

    public string ApiBase { get; set; } = "/api/merchello/storefront/reviews";

    public int PageSize { get; set; } = 10;

    public string? Sort { get; set; }

    public string? StoreKey { get; set; }

    public string? Culture { get; set; }

    public bool IncludeScript { get; set; }

    public string? CssClass { get; set; }
}
