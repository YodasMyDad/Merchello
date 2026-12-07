using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Customers.Services.Interfaces;

/// <summary>
/// Previews and executes atomic merges between duplicate customer records (e.g., guest and member accounts).
/// </summary>
public interface ICustomerMergeService
{
    /// <summary>
    /// Produces a read-only dry-run preview of all records to transfer, deduplicate, re-sign,
    /// and any profile conflicts requiring resolution.
    /// </summary>
    Task<CrudResult<CustomerMergePreviewDto>> PreviewMergeAsync(
        Guid sourceCustomerId,
        Guid targetCustomerId,
        CancellationToken ct = default);

    /// <summary>
    /// Atomically merges <see cref="MergeCustomersParameters.SourceCustomerId"/> into
    /// <see cref="MergeCustomersParameters.TargetCustomerId"/> and deletes the absorbed source customer.
    /// </summary>
    Task<CrudResult<CustomerMergeResultDto>> MergeAsync(
        MergeCustomersParameters parameters,
        CancellationToken ct = default);
}
