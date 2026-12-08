using Merchello.Core.HealthChecks.Interfaces;
using Merchello.Core.Upgrade.Services.Interfaces;

namespace Merchello.Core.HealthChecks.BuiltIn;

/// <summary>
/// Surfaces pending Merchello v1-to-v2 upgrade readiness issues directly inside the
/// Backoffice Health Checks workspace so administrators can re-audit anytime.
/// </summary>
public sealed class V1UpgradeReadinessHealthCheck(
    IUpgradeAssistantService upgradeAssistantService) : IHealthCheck
{
    public HealthCheckMetadata Metadata => new()
    {
        Alias = "v1-upgrade-readiness",
        Name = "v1 to v2 Upgrade Readiness",
        Description = "Audits v2 breaking changes including section permissions, plaintext secrets, SFTP host keys, custom checkout views, and unpaid invoice expiration.",
        Icon = "icon-wrench",
        SortOrder = 60,
    };

    public async Task<HealthCheckResult> ExecuteAsync(CancellationToken ct = default)
    {
        var audit = await upgradeAssistantService.RunAuditAsync(ct);
        if (IsNotApplicableFreshV2Install(audit.Status))
        {
            return new HealthCheckResult
            {
                Status = HealthCheckStatus.Success,
                Summary = "Fresh Merchello v2+ installation — no v1-to-v2 upgrade actions required.",
            };
        }

        var activeIssues = audit.Checks
            .Where(c => c.Severity is "blocker" or "warning")
            .ToList();

        if (activeIssues.Count == 0)
        {
            return new HealthCheckResult
            {
                Status = HealthCheckStatus.Success,
                Summary = "All v2 upgrade readiness checks passed.",
            };
        }

        var hasBlocker = activeIssues.Any(c => c.Severity == "blocker");
        return new HealthCheckResult
        {
            Status = hasBlocker ? HealthCheckStatus.Error : HealthCheckStatus.Warning,
            Summary = $"{audit.Status.BlockerCount} blocker(s) and {audit.Status.WarningCount} warning(s) found. Open the Upgrade Assistant from the Merchello Overview dashboard to resolve them.",
            AffectedCount = activeIssues.Count,
        };
    }

    public async Task<HealthCheckDetailPage> GetDetailPageAsync(int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var audit = await upgradeAssistantService.RunAuditAsync(ct);
        if (IsNotApplicableFreshV2Install(audit.Status))
        {
            return new HealthCheckDetailPage
            {
                Items = [],
                Page = page,
                PageSize = pageSize,
                TotalItems = 0,
                TotalPages = 0,
            };
        }

        var activeIssues = audit.Checks
            .Where(c => c.Severity is "blocker" or "warning")
            .OrderByDescending(c => c.Severity == "blocker")
            .ToList();

        var items = activeIssues
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(c => new HealthCheckDetailItem
            {
                Id = c.Key,
                Name = c.Title,
                Description = c.Description,
                EditPath = "section/merchello/dashboard/overview",
            })
            .ToList();

        return new HealthCheckDetailPage
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalItems = activeIssues.Count,
            TotalPages = activeIssues.Count == 0 ? 0 : (int)Math.Ceiling((double)activeIssues.Count / pageSize),
        };
    }

    private static bool IsNotApplicableFreshV2Install(Upgrade.Dtos.UpgradeStatusDto status) =>
        !status.IsV1UpgradeDetected &&
        (status.IsFreshV2Install || (!status.ShouldShowUpgradeBanner && !status.ShouldShowUpgradeWizard && status.SourceVersionLabel == null));
}
