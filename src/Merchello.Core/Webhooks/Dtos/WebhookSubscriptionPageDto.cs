using Merchello.Core.Shared.Models;

namespace Merchello.Core.Webhooks.Dtos;

/// <summary>
/// Paginated result of webhook subscriptions.
/// Concrete subtype avoids generic OpenAPI schema ID collisions for <see cref="PaginatedList{T}"/>.
/// </summary>
public class WebhookSubscriptionPageDto : PaginatedList<WebhookSubscriptionDto>
{
    public WebhookSubscriptionPageDto()
    {
    }

    public WebhookSubscriptionPageDto(IEnumerable<WebhookSubscriptionDto> items, int count, int pageIndex, int pageSize)
        : base(items, count, pageIndex, pageSize)
    {
    }
}
