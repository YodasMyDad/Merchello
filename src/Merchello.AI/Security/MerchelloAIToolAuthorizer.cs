using Umbraco.Cms.Core.Security;
using MerchelloCoreConstants = Merchello.Core.Constants;

namespace Merchello.AI.Security;

/// <summary>
/// Default backoffice authorization check for Merchello AI tools.
/// Mirrors Umbraco.AI's read authorization pattern by requiring an authenticated backoffice user
/// with access to <see cref="MerchelloCoreConstants.Sections.Merchello"/>.
/// </summary>
public sealed class MerchelloAIToolAuthorizer(IBackOfficeSecurityAccessor backOfficeSecurityAccessor)
    : IMerchelloAIToolAuthorizer
{
    public bool CanAccessMerchello()
    {
        var user = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        if (user is null)
        {
            return false;
        }

        return user.AllowedSections.Contains(
            MerchelloCoreConstants.Sections.Merchello,
            StringComparer.OrdinalIgnoreCase);
    }
}
