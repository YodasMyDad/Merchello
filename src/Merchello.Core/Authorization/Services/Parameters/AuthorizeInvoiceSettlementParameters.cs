using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Authorization.Services.Parameters;

/// <summary>
/// Parameters for evaluating an invoice-level refund or store credit settlement against a backoffice user's refund cap.
/// Unlike <see cref="AuthorizeRefundParameters"/>, this does not require a specific payment row and therefore
/// enforces refund caps even on store-credit settlements or gift-card-paid invoices.
/// </summary>
public class AuthorizeInvoiceSettlementParameters
{
    public required IUser User { get; set; }

    public required Guid InvoiceId { get; set; }

    /// <summary>
    /// Settlement amount in presentment currency (or <see cref="CurrencyCode"/> when provided).
    /// </summary>
    public required decimal RequestedAmount { get; set; }

    /// <summary>
    /// Optional explicit currency code; defaults to the invoice's currency code.
    /// </summary>
    public string? CurrencyCode { get; set; }
}
