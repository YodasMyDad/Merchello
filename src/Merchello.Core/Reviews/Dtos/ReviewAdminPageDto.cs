using Merchello.Core.Shared.Models;

namespace Merchello.Core.Reviews.Dtos;

/// <summary>
/// Concrete paginated page of backoffice review moderation items.
/// </summary>
public class ReviewAdminPageDto : PaginatedList<ReviewAdminDto>
{
    public ReviewAdminPageDto() : base([], 0, 1, 25)
    {
    }

    public ReviewAdminPageDto(List<ReviewAdminDto> items, int totalItems, int pageIndex, int pageSize)
        : base(items, totalItems, pageIndex, pageSize)
    {
    }
}
