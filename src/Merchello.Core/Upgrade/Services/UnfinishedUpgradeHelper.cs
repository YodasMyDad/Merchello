namespace Merchello.Core.Upgrade.Services;

/// <summary>
/// Recognises a database whose migrations stopped before the end of Merchello 2.0.0, for example because of a time limit or
/// a server that was switched off.
/// </summary>
internal static class UnfinishedUpgradeHelper
{
    /// <summary>The last migration of Merchello 2.0.0. Its date differs between SQLite and SQL Server.</summary>
    private const string LastBaselineMigrationName = "_AddUcpProtocolSessionsAndIdempotency";

    /// <summary>
    /// True when 2.0 migrations were started but not finished. No released version has such a database, so the site has never
    /// run on v2 and nothing that works can be paused again.
    /// </summary>
    public static bool HasUnfinishedV2Baseline(IReadOnlyList<string> appliedMigrations) =>
        appliedMigrations.Any(UpgradeDetectionHelper.IsV1Migration) &&
        appliedMigrations.Any(UpgradeDetectionHelper.IsV2BaselineMigration) &&
        !appliedMigrations.Any(x => x.EndsWith(LastBaselineMigrationName, StringComparison.OrdinalIgnoreCase));
}
