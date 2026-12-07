using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Customers.Services.Interfaces;

/// <summary>
/// GDPR / Privacy compliance service providing customer privacy impact summaries,
/// Right of Access (DSAR) data exports, and Right to Erasure / PII anonymization.
/// </summary>
public interface ICustomerPrivacyService
{
    /// <summary>
    /// Gets a summary of all customer-linked records, active blockers (subscriptions/open orders),
    /// vaulted payment methods, linked Umbraco Member status, and hard-delete vs erasure eligibility.
    /// </summary>
    Task<CrudResult<CustomerPrivacySummaryDto>> GetPrivacySummaryAsync(
        Guid customerId,
        CancellationToken ct = default);

    /// <summary>
    /// Assembles a portable, schema-versioned GDPR Art. 15 / Art. 20 DSAR JSON export package
    /// containing all personal data held for the customer without exposing vault secrets or internal fraud remarks.
    /// </summary>
    Task<CrudResult<CustomerDsarExportDto>> ExportCustomerDataAsync(
        ExportCustomerDataParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Atomically scrubs and anonymizes customer PII across all Merchello tables, revokes vaulted
    /// payment tokens, removes email attachments on disk, optionally deletes the linked Umbraco Member,
    /// and preserves tax-law financial ledger totals and reporting accuracy.
    /// </summary>
    Task<CrudResult<CustomerErasureResultDto>> EraseCustomerAsync(
        EraseCustomerParameters parameters,
        CancellationToken ct = default);
}
