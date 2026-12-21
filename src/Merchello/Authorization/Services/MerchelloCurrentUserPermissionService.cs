using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Authorization.Dtos;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Authorization.Services;

/// <summary>
/// Resolves effective Merchello permissions for the currently authenticated backoffice user.
/// </summary>
public sealed class MerchelloCurrentUserPermissionService(
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
    IMerchelloPermissionEvaluator permissionEvaluator,
    IMerchelloStoreSettingsService storeSettingsService,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> merchelloSettings,
    IOptionsMonitor<MerchelloAuthorizationOptions> authorizationOptions,
    ILogger<MerchelloCurrentUserPermissionService> logger,
    IHttpContextAccessor? httpContextAccessor = null,
    IAuthorizationHelper? authorizationHelper = null) : IMerchelloCurrentUserPermissionService
{
    public IUser? GetCurrentUser()
    {
        var principal = httpContextAccessor?.HttpContext?.User;
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(principal))
        {
            return null;
        }

        if (backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser is { } currentUser)
        {
            return currentUser;
        }

        if (authorizationHelper != null &&
            principal?.Identity?.IsAuthenticated == true &&
            authorizationHelper.TryGetUmbracoUser(principal, out var authUser))
        {
            return authUser;
        }

        return null;
    }

    public bool HasPermission(string permission)
    {
        var principal = httpContextAccessor?.HttpContext?.User;
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(principal))
        {
            return CommerceApiKeyPrincipalHelper.HasPermission(principal, permission);
        }

        var user = GetCurrentUser();
        if (!permissionEvaluator.HasSectionAccess(user))
        {
            return false;
        }

        var options = authorizationOptions.CurrentValue;
        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.LegacySectionOnly)
        {
            return true;
        }

        if (permissionEvaluator.HasExplicitPermission(user, permission))
        {
            return true;
        }

        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
        {
            logger.LogWarning(
                "[AuditOnly] User {UserKey} ({UserName}) lacks '{Permission}'; allowing dynamic check in AuditOnly mode.",
                user!.Key,
                user.Username,
                permission);
            return true;
        }

        return false;
    }

    public bool HasAnyPermission(params string[] permissions)
    {
        var principal = httpContextAccessor?.HttpContext?.User;
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(principal))
        {
            if (permissions.Length == 0)
            {
                return true;
            }

            var granted = CommerceApiKeyPrincipalHelper.GetPermissions(principal);
            return permissions.Any(granted.Contains);
        }

        var user = GetCurrentUser();
        if (!permissionEvaluator.HasSectionAccess(user))
        {
            return false;
        }

        if (permissions.Length == 0)
        {
            return true;
        }

        var options = authorizationOptions.CurrentValue;
        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.LegacySectionOnly)
        {
            return true;
        }

        if (permissions.Any(p => permissionEvaluator.HasExplicitPermission(user, p)))
        {
            return true;
        }

        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
        {
            logger.LogWarning(
                "[AuditOnly] User {UserKey} ({UserName}) lacks any of [{Permissions}]; allowing dynamic check in AuditOnly mode.",
                user!.Key,
                user.Username,
                string.Join(", ", permissions));
            return true;
        }

        return false;
    }

    public bool HasAllPermissions(params string[] permissions)
    {
        var principal = httpContextAccessor?.HttpContext?.User;
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(principal))
        {
            if (permissions.Length == 0)
            {
                return true;
            }

            var granted = CommerceApiKeyPrincipalHelper.GetPermissions(principal);
            return permissions.All(granted.Contains);
        }

        var user = GetCurrentUser();
        if (!permissionEvaluator.HasSectionAccess(user))
        {
            return false;
        }

        if (permissions.Length == 0)
        {
            return true;
        }

        var options = authorizationOptions.CurrentValue;
        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.LegacySectionOnly)
        {
            return true;
        }

        if (permissions.All(p => permissionEvaluator.HasExplicitPermission(user, p)))
        {
            return true;
        }

        if (options.EnforcementMode == MerchelloAuthorizationEnforcementMode.AuditOnly)
        {
            logger.LogWarning(
                "[AuditOnly] User {UserKey} ({UserName}) lacks all of [{Permissions}]; allowing dynamic check in AuditOnly mode.",
                user!.Key,
                user.Username,
                string.Join(", ", permissions));
            return true;
        }

        return false;
    }

    public EffectiveRefundCap GetEffectiveRefundCap() =>
        permissionEvaluator.GetEffectiveRefundCap(GetCurrentUser());

    public async Task<CurrentUserPermissionsDto> GetCurrentUserPermissionsAsync(CancellationToken ct = default)
    {
        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var storeCurrencyCode = !string.IsNullOrWhiteSpace(runtimeSettings.Merchello.StoreCurrencyCode)
            ? runtimeSettings.Merchello.StoreCurrencyCode
            : merchelloSettings.Value.StoreCurrencyCode;
        var storeCurrencySymbol = currencyService.GetCurrency(storeCurrencyCode).Symbol;

        var principal = httpContextAccessor?.HttpContext?.User;
        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(principal))
        {
            var granted = CommerceApiKeyPrincipalHelper.GetPermissions(principal);
            return new CurrentUserPermissionsDto
            {
                HasSectionAccess = true,
                IsAdmin = false,
                EnforcementMode = MerchelloAuthorizationEnforcementMode.Enforce.ToString(),
                Permissions = granted.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
                CanRefund = false,
                IsRefundUnlimited = false,
                MaxRefundAmount = null,
                EnforceRefundCapPerInvoice = true,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = storeCurrencySymbol
            };
        }

        var user = GetCurrentUser();
        var hasSectionAccess = permissionEvaluator.HasSectionAccess(user);
        var effectivePermissions = permissionEvaluator.GetEffectivePermissions(user);
        var refundCap = permissionEvaluator.GetEffectiveRefundCap(user);

        return new CurrentUserPermissionsDto
        {
            HasSectionAccess = hasSectionAccess,
            IsAdmin = permissionEvaluator.IsAdministrator(user),
            EnforcementMode = authorizationOptions.CurrentValue.EnforcementMode.ToString(),
            Permissions = effectivePermissions.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            CanRefund = refundCap.CanRefund,
            IsRefundUnlimited = refundCap.IsUnlimited,
            MaxRefundAmount = refundCap.MaxRefundAmount,
            EnforceRefundCapPerInvoice = refundCap.EnforcePerInvoiceCumulative,
            StoreCurrencyCode = storeCurrencyCode,
            StoreCurrencySymbol = storeCurrencySymbol
        };
    }
}
