using Merchello.Core.Customers.Dtos;

namespace Merchello.Core.Customers.Services.Interfaces;

/// <summary>
/// Boundary service implemented by the web/Umbraco host layer to inspect or delete
/// an Umbraco Member linked to a Merchello customer during GDPR DSAR / erasure operations.
/// </summary>
public interface ICustomerMemberPrivacyService
{
    /// <summary>
    /// Gets non-secret summary metadata for an Umbraco Member account, or <see langword="null"/> if not found.
    /// Must never expose password hashes or security stamps.
    /// </summary>
    Task<CustomerMemberAccountSummaryDto?> GetMemberSummaryAsync(Guid memberKey, CancellationToken ct = default);

    /// <summary>
    /// Permanently deletes the Umbraco Member account associated with <paramref name="memberKey"/>.
    /// Returns <see langword="true"/> if a member existed and was deleted.
    /// </summary>
    Task<bool> DeleteMemberAsync(Guid memberKey, CancellationToken ct = default);
}
