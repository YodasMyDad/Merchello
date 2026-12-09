using System.Text.Json.Serialization;

namespace Merchello.Core.Discounts.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DiscountRewardType
{
    Standard = 0,
    PaymentFee = 10
}
