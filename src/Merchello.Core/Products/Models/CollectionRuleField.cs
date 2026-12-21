using System.Text.Json.Serialization;

namespace Merchello.Core.Products.Models;

/// <summary>
/// Product attribute evaluated by an automated collection rule.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CollectionRuleField
{
    Price = 0,
    CompareAtPrice = 10,
    OnSale = 20,
    InStock = 30,
    Tag = 40,
    Vendor = 50,
    ProductType = 60,
    Title = 70,
    DateCreated = 80
}
