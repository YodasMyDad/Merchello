using Merchello.Core.Shared.Models;

namespace Merchello.Core.Email.Dtos;

/// <summary>
/// Paginated result of email outbound deliveries.
/// Concrete subtype avoids generic OpenAPI schema ID collisions for <see cref="PaginatedList{T}"/>.
/// </summary>
public class EmailDeliveryPageDto : PaginatedList<EmailDeliveryDto>
{
    public EmailDeliveryPageDto()
    {
    }

    public EmailDeliveryPageDto(IEnumerable<EmailDeliveryDto> items, int count, int pageIndex, int pageSize)
        : base(items, count, pageIndex, pageSize)
    {
    }
}
