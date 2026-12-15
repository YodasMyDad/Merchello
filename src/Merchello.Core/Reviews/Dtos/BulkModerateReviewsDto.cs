using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Reviews.Dtos;

public class BulkModerateReviewsDto
{
    public List<Guid> ReviewIds { get; set; } = [];

    public ReviewStatus Status { get; set; }
}
