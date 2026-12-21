using Merchello.Core.Shared.Models;

namespace Merchello.Core.Returns.Dtos;

/// <summary>
/// Concrete paginated list type for OpenAPI schema compatibility.
/// </summary>
public class ReturnPageDto(List<ReturnListItemDto> items, int totalItems, int pageIndex, int pageSize)
    : PaginatedList<ReturnListItemDto>(items, totalItems, pageIndex, pageSize);
