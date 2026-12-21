namespace Merchello.Widgets.Models;

public class MerchelloReviewsCarouselViewModel
{
    public string ApiBase { get; set; } = "/api/merchello/storefront/reviews";

    public int Count { get; set; } = 6;

    public int MinRating { get; set; } = 4;

    public string? Heading { get; set; }

    public string? StoreKey { get; set; }

    public string? Culture { get; set; }

    public bool IncludeScript { get; set; }

    public string? CssClass { get; set; }
}
