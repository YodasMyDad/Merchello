using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// API endpoints for initial store setup and Getting Started checklist management.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class SetupApiController(
    IStoreSetupService storeSetupService,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IAuthorizationHelper? authorizationHelper = null,
    IStoreContext? storeContext = null) : MerchelloApiControllerBase
{
    private bool IsAdministrator() =>
        GlobalResourceAuthorizationHelper.IsAdministrator(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            authorizationHelper,
            User);

    private bool HasProvidersManagePermission()
    {
        if (permissionEvaluator == null)
        {
            return false;
        }

        if (CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(User))
        {
            return CommerceApiKeyPrincipalHelper.HasPermission(User, MerchelloPermissions.Providers.Manage);
        }

        var currentUser = GlobalResourceAuthorizationHelper.GetCurrentBackOfficeUser(
            backOfficeSecurityAccessor,
            authorizationHelper,
            User);
        return currentUser != null && permissionEvaluator.HasPermission(currentUser, MerchelloPermissions.Providers.Manage);
    }

    private Task<bool> CanMutateGlobalResourceAsync(CancellationToken ct) =>
        GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            ct);

    /// <summary>
    /// Gets the current store onboarding status, defaults, and Getting Started checklist items.
    /// </summary>
    [HttpGet("setup/status")]
    [ProducesResponseType<StoreSetupStatusDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStatus(CancellationToken ct)
    {
        var status = await storeSetupService.GetSetupStatusAsync(ct);
        return Ok(status);
    }

    /// <summary>
    /// Completes initial store setup (store identity, mode, currency, tax, location/shipping, optional sample data).
    /// </summary>
    [HttpPost("setup/complete")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<CompleteStoreSetupResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CompleteSetup(
        [FromBody] CompleteStoreSetupDto request,
        CancellationToken ct)
    {
        if (storeContext is { IsAllStoresScope: true })
        {
            return Conflict(new
            {
                errors = new[]
                {
                    "Cannot complete store setup while 'All Stores' is selected. Select a specific store first."
                }
            });
        }

        // Installing the starter storefront kit imports site-wide Umbraco document types, templates, and content.
        if (request?.InstallStarterKit == true && !IsAdministrator())
        {
            return Forbid();
        }

        // Configuring tax provider settings / creating global tax groups requires Providers.Manage
        // and global mutation rights whenever the target tax provider row is global (StoreId == null) in multi-store mode.
        if (request?.ConfigureTax == true)
        {
            if (!HasProvidersManagePermission())
            {
                return Forbid();
            }

            if (ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext) == null &&
                !await CanMutateGlobalResourceAsync(ct))
            {
                return Forbid();
            }
        }

        var result = await storeSetupService.CompleteSetupAsync(request!, ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Skips the initial setup wizard while keeping the Getting Started checklist available on the dashboard.
    /// </summary>
    [HttpPost("setup/skip")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<StoreSettingsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SkipSetup(CancellationToken ct)
    {
        var result = await storeSetupService.SkipSetupAsync(ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Dismisses or restores the Getting Started checklist card on the Overview dashboard.
    /// </summary>
    [HttpPost("setup/getting-started")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<bool>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SetGettingStartedDismissed(
        [FromBody] DismissGettingStartedDto request,
        CancellationToken ct)
    {
        var result = await storeSetupService.SetGettingStartedDismissedAsync(request?.Dismissed ?? true, ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Installs a detected starter storefront kit on demand (for example from the Getting Started checklist).
    /// Requires an authenticated human Umbraco Administrator session (rejects non-admins and all M2M API keys).
    /// </summary>
    [HttpPost("setup/install-starter-kit")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<InstallStarterKitResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> InstallStarterKit(CancellationToken ct)
    {
        if (!IsAdministrator())
        {
            return Forbid();
        }

        var result = await storeSetupService.InstallStarterKitAsync(ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }
}
