using Merchello.Core.Shared.Models;
using Merchello.Core.Upgrade.Dtos;

namespace Merchello.Core.Upgrade.Services.Interfaces;

/// <summary>
/// Orchestrates site-specific v1-to-v2 upgrade auditing and 1-click remediation actions.
/// </summary>
public interface IUpgradeAssistantService
{
    Task<UpgradeStatusDto> GetStatusAsync(CancellationToken ct = default);

    Task<UpgradeAuditReportDto> RunAuditAsync(CancellationToken ct = default);

    Task<UpgradeUserGroupsResponseDto> GetUserGroupsAsync(CancellationToken ct = default);

    Task<CrudResult<GrantUserGroupsAccessResultDto>> GrantUserGroupsAccessAsync(
        GrantUserGroupsAccessDto request,
        CancellationToken ct = default);

    Task<CrudResult<ImportAppSettingsResultDto>> ImportAppSettingsAsync(
        ImportAppSettingsDto request,
        CancellationToken ct = default);

    Task<CrudResult<EncryptLegacySecretsResultDto>> EncryptLegacySecretsAsync(
        CancellationToken ct = default);

    Task<CrudResult<HandleLegacyUnpaidInvoicesResultDto>> HandleLegacyUnpaidInvoicesAsync(
        HandleLegacyUnpaidInvoicesDto request,
        CancellationToken ct = default);

    Task<CrudResult<bool>> FixWorldPayWebhookSecretAsync(
        FixWorldPayWebhookSecretDto request,
        CancellationToken ct = default);

    Task<CrudResult<ProbeSftpFingerprintResultDto>> ProbeSupplierSftpFingerprintAsync(
        ProbeSftpFingerprintDto request,
        CancellationToken ct = default);

    Task<CrudResult<bool>> FixSupplierSftpHostFingerprintAsync(
        FixSupplierSftpHostKeyDto request,
        CancellationToken ct = default);

    GenerateDownloadSecretResultDto GenerateDownloadTokenSecret();

    Task<CrudResult<UpgradeStatusDto>> CompleteUpgradeAsync(CancellationToken ct = default);

    Task<CrudResult<UpgradeStatusDto>> SetDismissedAsync(
        DismissUpgradeDto request,
        CancellationToken ct = default);
}
