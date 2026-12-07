using Merchello.Core.Shared.Models;

namespace Merchello.Core.Email.Dtos;

/// <summary>
/// Paginated result of email configurations.
/// Concrete subtype avoids generic OpenAPI schema ID collisions for <see cref="PaginatedList{T}"/>.
/// </summary>
public class EmailConfigurationPageDto : PaginatedList<EmailConfigurationDto>
{
    public EmailConfigurationPageDto()
    {
    }

    public EmailConfigurationPageDto(IEnumerable<EmailConfigurationDto> items, int count, int pageIndex, int pageSize)
        : base(items, count, pageIndex, pageSize)
    {
    }
}
