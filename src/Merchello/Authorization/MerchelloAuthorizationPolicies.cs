using Microsoft.AspNetCore.Authorization;
using OpenIddict.Validation.AspNetCore;

namespace Merchello.Authorization;

/// <summary>
/// Authorization policy names and registration for Merchello backoffice endpoints.
/// Mirrors Umbraco CMS and Umbraco.AI section authorization conventions.
/// </summary>
public static class MerchelloAuthorizationPolicies
{
    /// <summary>
    /// Requires an authenticated backoffice user with access to <c>Merchello.Section</c>.
    /// </summary>
    public const string SectionAccessMerchello = nameof(SectionAccessMerchello);

    internal static void Register(AuthorizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.AddPolicy(SectionAccessMerchello, policy =>
        {
            policy.AuthenticationSchemes.Add(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
            policy.Requirements.Add(new MerchelloSectionRequirement());
        });
    }
}
