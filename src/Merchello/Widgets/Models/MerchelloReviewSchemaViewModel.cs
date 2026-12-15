namespace Merchello.Widgets.Models;

public class MerchelloReviewSchemaViewModel
{
    public string? JsonLd { get; set; }

    public bool HasData => !string.IsNullOrWhiteSpace(JsonLd);
}
