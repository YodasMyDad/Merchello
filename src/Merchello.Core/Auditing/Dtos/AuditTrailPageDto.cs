using Merchello.Core.Shared.Models;

namespace Merchello.Core.Auditing.Dtos;

/// <summary>
/// Concrete paginated list DTO for OpenAPI schema stability.
/// </summary>
public class AuditTrailPageDto : PaginatedList<AuditTrailEntryListItemDto>
{
    public AuditTrailPageDto()
    {
    }

    public AuditTrailPageDto(
        IEnumerable<AuditTrailEntryListItemDto> items,
        int totalItems,
        int pageIndex,
        int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
