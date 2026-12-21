using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Upgrade.Dtos;
using Merchello.Core.Upgrade.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API endpoints powering the interactive Merchello v1-to-v2 Upgrade Assistant.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class UpgradeApiController(
    IUpgradeAssistantService upgradeAssistantService,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IAuthorizationHelper? authorizationHelper = null) : MerchelloApiControllerBase
{
    private bool IsUpgradeAdministrator() =>
        GlobalResourceAuthorizationHelper.IsAdministrator(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            authorizationHelper,
            User);

    private Task<bool> CanReadGlobalUpgradeAsync(CancellationToken ct) =>
        GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            ct);

    /// <summary>
    /// Gets lightweight upgrade detection and readiness status for the Overview dashboard.
    /// </summary>
    [HttpGet("upgrade/status")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<UpgradeStatusDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetStatus(CancellationToken ct)
    {
        if (!await CanReadGlobalUpgradeAsync(ct))
        {
            return Forbid();
        }

        var status = await upgradeAssistantService.GetStatusAsync(ct);
        return Ok(status);
    }

    /// <summary>
    /// Runs a full site-specific v1-to-v2 upgrade audit across DB, config, providers, webhooks, and custom views.
    /// </summary>
    [HttpGet("upgrade/audit")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<UpgradeAuditReportDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> RunAudit(CancellationToken ct)
    {
        if (!await CanReadGlobalUpgradeAsync(ct))
        {
            return Forbid();
        }

        var audit = await upgradeAssistantService.RunAuditAsync(ct);
        return Ok(audit);
    }

    /// <summary>
    /// Lists Umbraco user groups with their current Content and Merchello section access.
    /// </summary>
    [HttpGet("upgrade/user-groups")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<UpgradeUserGroupsResponseDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetUserGroups(CancellationToken ct)
    {
        if (!await CanReadGlobalUpgradeAsync(ct))
        {
            return Forbid();
        }

        var groups = await upgradeAssistantService.GetUserGroupsAsync(ct);
        return Ok(groups);
    }

    /// <summary>
    /// Grants Merchello section access and a granular permission preset to selected Umbraco user groups (Admin-only).
    /// </summary>
    [HttpPost("upgrade/user-groups/grant")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<GrantUserGroupsAccessResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GrantUserGroupsAccess(
        [FromBody] GrantUserGroupsAccessDto request,
        CancellationToken ct)
    {
        if (!IsUpgradeAdministrator())
        {
            return Forbid();
        }

        var result = await upgradeAssistantService.GrantUserGroupsAccessAsync(request, ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Imports detected v1 appsettings.json merchant values into Backoffice Store Settings (MerchelloStore).
    /// </summary>
    [HttpPost("upgrade/settings/import")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ImportAppSettingsResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ImportAppSettings(
        [FromBody] ImportAppSettingsDto? request,
        CancellationToken ct)
    {
        if (!IsUpgradeAdministrator())
        {
            return Forbid();
        }

        var result = await upgradeAssistantService.ImportAppSettingsAsync(request ?? new ImportAppSettingsDto(), ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Encrypts all legacy plaintext provider, webhook, supplier FTP, and UCP secrets using ASP.NET Core Data Protection.
    /// </summary>
    [HttpPost("upgrade/secrets/encrypt")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<EncryptLegacySecretsResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> EncryptLegacySecrets(CancellationToken ct)
    {
        if (!IsUpgradeAdministrator())
        {
            return Forbid();
        }

        var result = await upgradeAssistantService.EncryptLegacySecretsAsync(ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Exempts legacy v1 unpaid checkout invoices or resumes automatic expiration for them.
    /// </summary>
    [HttpPost("upgrade/unpaid-invoices/handle")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<HandleLegacyUnpaidInvoicesResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> HandleLegacyUnpaidInvoices(
        [FromBody] HandleLegacyUnpaidInvoicesDto request,
        CancellationToken ct)
    {
        if (!IsUpgradeAdministrator())
        {
            return Forbid();
        }

        var result = await upgradeAssistantService.HandleLegacyUnpaidInvoicesAsync(request, ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Saves the WorldPay webhookSecret directly onto the existing WorldPay provider setting.
    /// </summary>
    [HttpPost("upgrade/providers/worldpay-webhook-secret")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<bool>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> FixWorldPayWebhookSecret(
        [FromBody] FixWorldPayWebhookSecretDto request,
        CancellationToken ct)
    {
        if (!IsUpgradeAdministrator())
        {
            return Forbid();
        }

        var result = await upgradeAssistantService.FixWorldPayWebhookSecretAsync(request, ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Probes the live SSH host key fingerprint for a saved Supplier Direct SFTP supplier without authenticating.
    /// </summary>
    [HttpPost("upgrade/providers/sftp-fingerprint/probe")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<ProbeSftpFingerprintResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ProbeSupplierSftpFingerprint(
        [FromBody] ProbeSftpFingerprintDto request,
        CancellationToken ct)
    {
        if (!IsUpgradeAdministrator())
        {
            return Forbid();
        }

        var result = await upgradeAssistantService.ProbeSupplierSftpFingerprintAsync(request, ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Pins a verified SHA-256 or MD5 SSH host key fingerprint onto a Supplier Direct SFTP supplier.
    /// </summary>
    [HttpPost("upgrade/providers/sftp-fingerprint/save")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.ProvidersManage)]
    [ProducesResponseType<bool>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> FixSupplierSftpHostFingerprint(
        [FromBody] FixSupplierSftpHostKeyDto request,
        CancellationToken ct)
    {
        if (!IsUpgradeAdministrator())
        {
            return Forbid();
        }

        var result = await upgradeAssistantService.FixSupplierSftpHostFingerprintAsync(request, ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Generates a cryptographically strong 64-character DownloadTokenSecret and copy-paste setup snippets.
    /// </summary>
    [HttpPost("upgrade/download-secret/generate")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<GenerateDownloadSecretResultDto>(StatusCodes.Status200OK)]
    public IActionResult GenerateDownloadTokenSecret()
    {
        if (!IsUpgradeAdministrator())
        {
            return Forbid();
        }

        var secret = upgradeAssistantService.GenerateDownloadTokenSecret();
        return Ok(secret);
    }

    /// <summary>
    /// Marks the v1-to-v2 upgrade review as completed and resumes any paused upgrade guards.
    /// </summary>
    [HttpPost("upgrade/complete")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<UpgradeStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CompleteUpgrade(CancellationToken ct)
    {
        if (!IsUpgradeAdministrator())
        {
            return Forbid();
        }

        var result = await upgradeAssistantService.CompleteUpgradeAsync(ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Dismisses or restores the Upgrade Assistant prompt on the Overview dashboard.
    /// </summary>
    [HttpPost("upgrade/dismiss")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<UpgradeStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SetDismissed(
        [FromBody] DismissUpgradeDto? request,
        CancellationToken ct)
    {
        if (!IsUpgradeAdministrator())
        {
            return Forbid();
        }

        var result = await upgradeAssistantService.SetDismissedAsync(request ?? new DismissUpgradeDto(), ct);
        if (CrudErrors(result) is { } error)
        {
            return error;
        }

        return Ok(result.ResultObject);
    }
}
