namespace Merchello.Core.Reviews.Dtos;

public class ReviewVoteResultDto
{
    public Guid ReviewId { get; set; }

    public int HelpfulYesCount { get; set; }

    public int HelpfulNoCount { get; set; }

    public bool UserVoteIsHelpful { get; set; }
}
