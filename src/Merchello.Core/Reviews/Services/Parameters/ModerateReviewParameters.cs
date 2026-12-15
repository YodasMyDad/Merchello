using Merchello.Core.Reviews.Models;

namespace Merchello.Core.Reviews.Services.Parameters;

public class ModerateReviewParameters
{
    public Guid ReviewId { get; init; }

    public ReviewStatus Status { get; init; }
}
