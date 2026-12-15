namespace Merchello.Models;

public class ReviewUnsubscribeViewModel
{
    public string? Token { get; init; }

    public bool IsProcessed { get; init; }

    public bool IsSuccess { get; init; }

    public string Message { get; init; } = string.Empty;

    public string StoreName { get; init; } = string.Empty;

    public string StoreHomeUrl { get; init; } = "/";
}
