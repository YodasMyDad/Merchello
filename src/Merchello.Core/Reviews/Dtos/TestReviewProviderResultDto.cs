namespace Merchello.Core.Reviews.Dtos;

public class TestReviewProviderResultDto
{
    public bool IsSuccessful { get; set; }

    public string? ErrorMessage { get; set; }

    public Dictionary<string, string> Details { get; set; } = [];
}
