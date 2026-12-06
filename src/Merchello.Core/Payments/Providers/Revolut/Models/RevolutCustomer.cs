using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.Revolut.Models;

/// <summary>
/// Customer information sent when creating a Revolut order.
/// </summary>
internal sealed class RevolutCustomer
{
    [JsonPropertyName("email")]
    public string? Email { get; init; }
}
