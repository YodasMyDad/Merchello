namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Error response returned by the Mollie Payments API v2.
/// </summary>
internal sealed class MollieErrorResponse
{
    public int? Status { get; set; }

    public string? Title { get; set; }

    public string? Detail { get; set; }

    public string? Field { get; set; }
}
