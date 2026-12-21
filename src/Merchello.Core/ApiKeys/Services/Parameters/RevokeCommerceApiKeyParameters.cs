using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.ApiKeys.Services.Parameters;

public class RevokeCommerceApiKeyParameters
{
    public required Guid Id { get; init; }
    public required IUser AuthorizingUser { get; init; }
}
