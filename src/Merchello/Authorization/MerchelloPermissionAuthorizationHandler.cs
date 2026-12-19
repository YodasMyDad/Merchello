using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Api.Management.Security.Authorization;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Authorization;

/// <summary>
/// Evaluates <see cref="MerchelloPermissionRequirement"/> against the authenticated Umbraco backoffice user's
/// section access and Merchello granular permission verbs.
/// </summary>
public sealed class MerchelloPermissionAuthorizationHandler(
    IAuthorizationHelper authorizationHelper,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IOptionsMonitor<MerchelloAuthorizationOptions> optionsMonitor,
    ILogger<MerchelloPermissionAuthorizationHandler> logger)
    : MustSatisfyRequirementAuthorizationHandler<MerchelloPermissionRequirement>
{
    protected override Task<bool> IsAuthorized(
        AuthorizationHandlerContext context,
        MerchelloPermissionRequirement requirement)
    {
        // M2M Admin API keys always enforce exact granted permission scopes strictly (never LegacySectionOnly/AuditOnly)
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(context.User))
        {
            var grantedPermissions = CommerceApiKeyPrincipalHelper.GetPermissions(context.User);
            var hasApiKeyPermission = requirement.RequireAll
                ? requirement.RequiredPermissions.All(grantedPermissions.Contains)
                : requirement.RequiredPermissions.Any(grantedPermissions.Contains);
            return Task.FromResult(hasApiKeyPermission);
        }

        if (!authorizationHelper.TryGetUmbracoUser(context.User, out IUser? user) || user == null)
        {
            return Task.FromResult(false);
        }

        if (!permissionEvaluator.HasSectionAccess(user))
        {
            return Task.FromResult(false);
        }

        var options = optionsMonitor.CurrentValue;
        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.LegacySectionOnly)
        {
            return Task.FromResult(true);
        }

        var hasExplicit = requirement.RequireAll
            ? requirement.RequiredPermissions.All(p => permissionEvaluator.HasExplicitPermission(user, p))
            : requirement.RequiredPermissions.Any(p => permissionEvaluator.HasExplicitPermission(user, p));

        if (hasExplicit)
        {
            return Task.FromResult(true);
        }

        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
        {
            var modeLabel = requirement.RequireAll ? "all of" : "any of";
            logger.LogWarning(
                "[AuditOnly] User {UserKey} ({UserName}) lacks {Mode} [{Permissions}]; allowing request because Merchello:Authorization:EnforcementMode is AuditOnly.",
                user.Key,
                user.Username,
                modeLabel,
                string.Join(", ", requirement.RequiredPermissions));

            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }
}
