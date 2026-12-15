namespace Merchello.Core.Reviews.Services.Parameters;

public class SaveMerchantReplyParameters
{
    public Guid ReviewId { get; init; }

    public string? Reply { get; init; }

    public string? AuthorName { get; init; }
}
