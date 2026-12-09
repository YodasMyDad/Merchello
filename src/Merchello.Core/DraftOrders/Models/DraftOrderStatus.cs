using System.Text.Json.Serialization;

namespace Merchello.Core.DraftOrders.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DraftOrderStatus
{
    Open = 0,
    LinkSent = 10,
    Completed = 20,
    Expired = 30,
    Cancelled = 40
}
