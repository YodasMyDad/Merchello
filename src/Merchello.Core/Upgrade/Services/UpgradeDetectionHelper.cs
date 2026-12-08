namespace Merchello.Core.Upgrade.Services;

/// <summary>
/// Pure helper that inspects applied Merchello EF Core migrations prior to upgrading
/// to determine whether the database is transitioning from Merchello v1.x to v2.x+.
/// </summary>
public static class UpgradeDetectionHelper
{
    private static readonly HashSet<string> V1MigrationIds = new(StringComparer.OrdinalIgnoreCase)
    {
        // SQLite v1.0.0 / v1.0.1
        "20260220140323_Initial",
        "20260310073228_AddAutoDiscountConfigToProductFeed",
        // SQL Server v1.0.0 / v1.0.1
        "20260220140327_Initial",
        "20260310073231_AddAutoDiscountConfigToProductFeed",
    };

    private static readonly HashSet<string> V2BaselineMigrationIds = new(StringComparer.OrdinalIgnoreCase)
    {
        // SQLite v2.0.0+
        "20261205092420_AuditSchemaHardening",
        "20261205143426_AddStoreModeAndSetupSettings",
        "20261206102438_AddAbandonedCheckoutStoreCurrencyTotal",
        "20261206141950_AddUcpProtocolSessionsAndIdempotency",
        "20261207072809_UnifyStoreSettingsDefaults",
        // SQL Server v2.0.0+
        "20261205092423_AuditSchemaHardening",
        "20261205143430_AddStoreModeAndSetupSettings",
        "20261206102442_AddAbandonedCheckoutStoreCurrencyTotal",
        "20261206141954_AddUcpProtocolSessionsAndIdempotency",
        "20261207072812_UnifyStoreSettingsDefaults",
    };

    /// <summary>
    /// Returns true when the applied Merchello migrations contain at least one v1.x migration
    /// and zero v2.0+ migrations, indicating a fresh upgrade from v1.x.
    /// </summary>
    public static bool IsV1ToV2Upgrade(IEnumerable<string>? appliedMerchelloMigrations)
    {
        if (appliedMerchelloMigrations == null)
        {
            return false;
        }

        var applied = appliedMerchelloMigrations
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (applied.Count == 0)
        {
            return false;
        }

        var hasV1Migration = applied.Any(IsV1Migration);
        if (!hasV1Migration)
        {
            return false;
        }

        var hasV2OrLaterMigration = applied.Any(m => !IsV1Migration(m));
        return !hasV2OrLaterMigration;
    }

    /// <summary>
    /// Infers a friendly source version label from the v1 migrations present prior to upgrading.
    /// </summary>
    public static string GetDetectedSourceVersionLabel(IEnumerable<string>? sourceMigrations)
    {
        if (sourceMigrations == null)
        {
            return "v1.x";
        }

        var list = sourceMigrations.ToList();
        if (list.Any(m => m.Contains("AddAutoDiscountConfigToProductFeed", StringComparison.OrdinalIgnoreCase)))
        {
            return "v1.0.x";
        }

        if (list.Any(m => m.EndsWith("_Initial", StringComparison.OrdinalIgnoreCase)))
        {
            return "v1.0.0";
        }

        return "v1.x";
    }

    internal static bool IsV1Migration(string migrationId) =>
        V1MigrationIds.Contains(migrationId);

    internal static bool IsV2BaselineMigration(string migrationId) =>
        V2BaselineMigrationIds.Contains(migrationId);
}
