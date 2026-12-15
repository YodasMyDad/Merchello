namespace Merchello.Core.Reviews.Services.Parameters;

public class VoteReviewParameters
{
    public Guid ReviewId { get; init; }

    public string VoterIdentifier { get; init; } = string.Empty;

    public bool IsHelpful { get; init; }
}
