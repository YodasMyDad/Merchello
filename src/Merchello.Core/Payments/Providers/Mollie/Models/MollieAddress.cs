namespace Merchello.Core.Payments.Providers.Mollie.Models;

/// <summary>
/// Billing or shipping address object for Mollie Payments API v2 (required for Klarna).
/// </summary>
internal sealed class MollieAddress
{
    public string? GivenName { get; set; }

    public string? FamilyName { get; set; }

    public string? Email { get; set; }

    public string? Phone { get; set; }

    public string? StreetAndNumber { get; set; }

    public string? StreetAdditional { get; set; }

    public string? PostalCode { get; set; }

    public string? City { get; set; }

    public string? Region { get; set; }

    public string? Country { get; set; }
}
