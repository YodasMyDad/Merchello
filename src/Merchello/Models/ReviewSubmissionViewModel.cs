using Merchello.Core.Reviews.Dtos;

namespace Merchello.Models;

public class ReviewSubmissionViewModel
{
    public string Token { get; init; } = string.Empty;

    public ReviewInvitationPageDto? Invitation { get; init; }

    public string StoreHomeUrl { get; init; } = "/";

    public string StoreKey { get; init; } = string.Empty;

    public string ApiBaseUrl { get; init; } = "/api/merchello/storefront/reviews";
}
