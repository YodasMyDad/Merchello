using System.Globalization;
using Merchello.Core.Upgrade.Models;
using Merchello.Core.Upgrade.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Upgrade.Services;

/// <summary>
/// Persists Merchello upgrade assistant flags in Umbraco's key-value table so
/// no additional EF Core schema migration is required and flags survive restarts.
/// </summary>
public sealed class UpgradeStateStore(
    IKeyValueService keyValueService,
    ILogger<UpgradeStateStore> logger) : IUpgradeStateStore
{
    internal const string DetectedKey = "Merchello.Upgrade.V1ToV2.Detected";
    internal const string FreshV2InstallKey = "Merchello.Upgrade.V1ToV2.FreshV2Install";
    internal const string DetectedUtcKey = "Merchello.Upgrade.V1ToV2.DetectedUtc";
    internal const string SourceMigrationsKey = "Merchello.Upgrade.V1ToV2.SourceMigrations";
    internal const string CompletedKey = "Merchello.Upgrade.V1ToV2.Completed";
    internal const string CompletedUtcKey = "Merchello.Upgrade.V1ToV2.CompletedUtc";
    internal const string DismissedKey = "Merchello.Upgrade.V1ToV2.Dismissed";
    internal const string LegacyUnpaidInvoicesAcknowledgedKey = "Merchello.Upgrade.V1ToV2.LegacyUnpaidInvoicesAcknowledged";

    public UpgradeStateSnapshot GetState()
    {
        try
        {
            var detected = IsTrue(keyValueService.GetValue(DetectedKey));
            var freshV2Install = !detected && IsTrue(keyValueService.GetValue(FreshV2InstallKey));
            var completed = IsTrue(keyValueService.GetValue(CompletedKey));
            var dismissed = IsTrue(keyValueService.GetValue(DismissedKey));
            var unpaidAcknowledged = IsTrue(keyValueService.GetValue(LegacyUnpaidInvoicesAcknowledgedKey));
            var rawMigrations = keyValueService.GetValue(SourceMigrationsKey);
            var sourceMigrations = string.IsNullOrWhiteSpace(rawMigrations)
                ? []
                : rawMigrations
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();

            return new UpgradeStateSnapshot
            {
                IsV1UpgradeDetected = detected,
                IsFreshV2Install = freshV2Install,
                DetectedUtc = ParseUtc(keyValueService.GetValue(DetectedUtcKey)),
                SourceMigrations = sourceMigrations,
                SourceVersionLabel = detected
                    ? UpgradeDetectionHelper.GetDetectedSourceVersionLabel(sourceMigrations)
                    : null,
                UpgradeCompleted = completed,
                CompletedUtc = ParseUtc(keyValueService.GetValue(CompletedUtcKey)),
                UpgradeDismissed = dismissed,
                LegacyUnpaidInvoicesAcknowledged = unpaidAcknowledged,
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read Merchello upgrade state from Umbraco key-value store.");
            return new UpgradeStateSnapshot();
        }
    }

    public void RecordV1UpgradeDetected(IReadOnlyList<string> sourceMigrations)
    {
        try
        {
            if (IsTrue(keyValueService.GetValue(DetectedKey)))
            {
                return;
            }

            keyValueService.SetValue(DetectedUtcKey, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            keyValueService.SetValue(SourceMigrationsKey, string.Join(",", sourceMigrations));

            if (string.IsNullOrWhiteSpace(keyValueService.GetValue(LegacyUnpaidInvoicesAcknowledgedKey)))
            {
                keyValueService.SetValue(LegacyUnpaidInvoicesAcknowledgedKey, "false");
            }

            // Last, so that a write that fails halfway is done again from the start on the next try.
            keyValueService.SetValue(DetectedKey, "true");
        }
        catch (Exception ex)
        {
            // The caller must know: without this flag nothing pauses the job that cancels old unpaid invoices.
            logger.LogError(ex, "Could not save in Umbraco's key-value store that this site is being upgraded from Merchello v1.");
            throw;
        }
    }

    public void RecordFreshV2Install()
    {
        try
        {
            if (IsTrue(keyValueService.GetValue(DetectedKey)) ||
                IsTrue(keyValueService.GetValue(FreshV2InstallKey)))
            {
                return;
            }

            keyValueService.SetValue(FreshV2InstallKey, "true");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not persist fresh v2 install flag in Umbraco key-value store.");
        }
    }

    public void MarkLegacyUnpaidInvoicesAcknowledged()
    {
        try
        {
            keyValueService.SetValue(LegacyUnpaidInvoicesAcknowledgedKey, "true");
        }
        catch (Exception ex)
        {
            // The job stays paused, so staff must not be told that it runs again.
            logger.LogError(ex, "Could not save the decision about legacy unpaid invoices in Umbraco's key-value store. Automatic expiration of unpaid invoices stays paused.");
            throw;
        }
    }

    public void MarkUpgradeCompleted()
    {
        try
        {
            keyValueService.SetValue(CompletedKey, "true");
            keyValueService.SetValue(CompletedUtcKey, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            keyValueService.SetValue(DismissedKey, "false");
            keyValueService.SetValue(LegacyUnpaidInvoicesAcknowledgedKey, "true");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not save in Umbraco's key-value store that the v1-to-v2 upgrade is completed.");
            throw;
        }
    }

    public void SetUpgradeDismissed(bool dismissed)
    {
        try
        {
            keyValueService.SetValue(DismissedKey, dismissed ? "true" : "false");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not update upgrade assistant dismissed state in Umbraco key-value store.");
        }
    }

    public bool IsLegacyUnpaidInvoiceExpirationPaused()
    {
        try
        {
            return IsTrue(keyValueService.GetValue(DetectedKey)) &&
                   !IsTrue(keyValueService.GetValue(CompletedKey)) &&
                   !IsTrue(keyValueService.GetValue(LegacyUnpaidInvoicesAcknowledgedKey));
        }
        catch (Exception ex)
        {
            // An invoice that was cancelled by mistake does not come back, and a pause does no harm. The job asks again every
            // minute, so it goes on by itself as soon as the flags can be read.
            logger.LogWarning(ex, "Could not read from Umbraco's key-value store whether automatic expiration of unpaid invoices is paused after a v1-to-v2 upgrade. Treating it as paused until the flags can be read; no action is needed.");
            return true;
        }
    }

    private static bool IsTrue(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static DateTime? ParseUtc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : null;
    }
}
