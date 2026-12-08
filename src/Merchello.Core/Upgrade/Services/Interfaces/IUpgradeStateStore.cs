using Merchello.Core.Upgrade.Models;

namespace Merchello.Core.Upgrade.Services.Interfaces;

/// <summary>
/// Stores and reads Merchello upgrade lifecycle flags in Umbraco's key-value store.
/// </summary>
public interface IUpgradeStateStore
{
    UpgradeStateSnapshot GetState();

    void RecordV1UpgradeDetected(IReadOnlyList<string> sourceMigrations);

    void RecordFreshV2Install();

    void MarkLegacyUnpaidInvoicesAcknowledged();

    void MarkUpgradeCompleted();

    void SetUpgradeDismissed(bool dismissed);

    bool IsLegacyUnpaidInvoiceExpirationPaused();
}
