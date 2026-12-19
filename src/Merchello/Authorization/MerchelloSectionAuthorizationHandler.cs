using Merchello.Core.ApiKeys.Security;
using Microsoft.AspNetCore.Authorization;
using Umbraco.Cms.Api.Management.Security.Authorization;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Authorization;

/// <summary>
/// Evaluates <see cref="MerchelloSectionRequirement"/> against the authenticated Umbraco backoffice user's allowed sections.
/// </summary>
public sealed class MerchelloSectionAuthorizationHandler(IAuthorizationHelper authorizationHelper)
    : MustSatisfyRequirementAuthorizationHandler<MerchelloSectionRequirement>
{
    protected override Task<bool> IsAuthorized(
        AuthorizationHandlerContext context,
        MerchelloSectionRequirement requirement)
    {
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(context.User))
        {
            return Task.FromResult(true);
        }

        var allowed = authorizationHelper.TryGetUmbracoUser(context.User, out IUser? user)
                      && user.AllowedSections.Contains(Core.Constants.Sections.Merchello, StringComparer.OrdinalIgnoreCase);

        return Task.FromResult(allowed);
    }
}
