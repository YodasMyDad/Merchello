namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// HAL link object returned by the Mollie API.
/// </summary>
internal sealed class MollieLink
{
    public string? Href { get; set; }

    public string? Type { get; set; }
}
