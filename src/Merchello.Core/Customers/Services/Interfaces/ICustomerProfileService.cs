using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Customers.Services.Interfaces;

/// <summary>
/// Companion service providing unified Customer Detail profile aggregation, Customers list filter/bulk operations,
/// Segment criteria lookup options, and formula-safe streaming CSV exports for Customers and Segments.
/// </summary>
public interface ICustomerProfileService
{
    /// <summary>
    /// Gets the unified Customer Detail profile for the Backoffice Customer Detail workspace.
    /// </summary>
    Task<CustomerDetailDto?> GetCustomerDetailAsync(Guid customerId, CancellationToken ct = default);

    /// <summary>
    /// Gets dynamic filter dropdown options for the Customers list (tags, countries, active segments).
    /// </summary>
    Task<CustomerFilterOptionsDto> GetCustomerFilterOptionsAsync(CancellationToken ct = default);

    /// <summary>
    /// Gets lookup options for the Segment Criteria Builder (countries, tags, collections, cultures, currencies, channels).
    /// </summary>
    Task<SegmentCriteriaOptionsDto> GetSegmentCriteriaOptionsAsync(CancellationToken ct = default);

    /// <summary>
    /// Bulk adds and/or removes tags on up to 200 customers.
    /// </summary>
    Task<CrudResult<BulkCustomerActionResultDto>> BulkUpdateTagsAsync(
        BulkUpdateCustomerTagsParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Bulk adds or removes up to 200 customers from a manual customer segment.
    /// </summary>
    Task<CrudResult<BulkCustomerActionResultDto>> BulkUpdateSegmentMembershipAsync(
        BulkUpdateCustomerSegmentsParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Revokes and deletes a vaulted saved payment method belonging to the specified customer.
    /// </summary>
    Task<CrudResult<bool>> RevokeSavedPaymentMethodAsync(
        Guid customerId,
        Guid savedPaymentMethodId,
        CancellationToken ct = default);

    /// <summary>
    /// Streams a formula-safe UTF-8 BOM CSV export of selected or filtered customers.
    /// </summary>
    Task WriteCustomersCsvExportAsync(
        CustomerExportParameters parameters,
        Stream outputStream,
        CancellationToken ct = default);

    /// <summary>
    /// Streams a formula-safe UTF-8 BOM CSV export of all matching customers in a segment (manual or automated).
    /// Returns false if the segment was not found.
    /// </summary>
    Task<(bool Found, string SafeFileName)> WriteSegmentCsvExportAsync(
        Guid segmentId,
        Stream outputStream,
        CancellationToken ct = default);

    /// <summary>
    /// Streams a formula-safe UTF-8 BOM CSV export of all matching customers for a pre-loaded segment,
    /// avoiding duplicate segment lookup queries when the caller has already verified existence.
    /// </summary>
    async Task WriteSegmentCsvExportAsync(
        CustomerSegment segment,
        Stream outputStream,
        CancellationToken ct = default)
    {
        await WriteSegmentCsvExportAsync(segment.Id, outputStream, ct);
    }
}
