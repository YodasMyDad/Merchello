using Microsoft.AspNetCore.Authorization;

namespace Merchello.Authorization;

/// <summary>
/// Authorization requirement verifying access to the Merchello backoffice section.
/// </summary>
public sealed class MerchelloSectionRequirement : IAuthorizationRequirement
{
}
