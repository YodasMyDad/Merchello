using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// API endpoints for initial store setup and Getting Started checklist management.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class SetupApiController(
    IStoreSetupService storeSetupService) : MerchelloApiControllerBase
{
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
    public async Task<IActionResult> CompleteSetup(
        [FromBody] CompleteStoreSetupDto request,
        CancellationToken ct)
    {
        var result = await storeSetupService.CompleteSetupAsync(request, ct);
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
    /// </summary>
    [HttpPost("setup/install-starter-kit")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<InstallStarterKitResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> InstallStarterKit(CancellationToken ct)
    {
        var result = await storeSetupService.InstallStarterKitAsync(ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }
}
