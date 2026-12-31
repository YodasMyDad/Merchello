using Merchello.Core.GiftCards.Models;

namespace Merchello.Core.GiftCards.Services.Parameters;

public class GiftCardQueryParameters
{
    public GiftCardStatus? Status { get; set; }
    public GiftCardType? CardType { get; set; }

    /// <summary>
    /// Finds a card by its whole code or the last four characters of it, or by part of a recipient or batch number.
    /// </summary>
    public string? Search { get; set; }
    public string? BatchNumber { get; set; }
    public Guid? CustomerId { get; set; }
    public Guid? SourceInvoiceId { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;

    /// <summary>
    /// When true, restricts <see cref="Search"/> so it never matches raw gift card codes
    /// or recipient emails (preventing substring brute-force oracles on masked fields).
    /// </summary>
    public bool ExcludeSensitiveCodeSearch { get; init; }

    /// <summary>
    /// When false, restricts <see cref="Search"/> so it never matches recipient email or recipient name
    /// (preventing PII search oracles for callers without customer-read permission).
    /// Defaults to true for backoffice callers.
    /// </summary>
    public bool CanSearchCustomerEmail { get; init; } = true;
}
