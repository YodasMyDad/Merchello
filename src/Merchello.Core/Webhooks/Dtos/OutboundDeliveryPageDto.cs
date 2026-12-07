using Merchello.Core.Shared.Models;

namespace Merchello.Core.Webhooks.Dtos;

/// <summary>
/// Paginated result of outbound webhook deliveries.
/// Concrete subtype avoids generic OpenAPI schema ID collisions for <see cref="PaginatedList{T}"/>.
/// </summary>
public class OutboundDeliveryPageDto : PaginatedList<OutboundDeliveryDto>
{
    public OutboundDeliveryPageDto()
    {
    }

    public OutboundDeliveryPageDto(IEnumerable<OutboundDeliveryDto> items, int count, int pageIndex, int pageSize)
        : base(items, count, pageIndex, pageSize)
    {
    }
}
