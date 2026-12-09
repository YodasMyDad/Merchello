using Merchello.Core.Accounting.Providers.Models;

namespace Merchello.Core.Accounting.Providers.Interfaces;

/// <summary>
/// Developer-extensible post-tax tender/amount adjuster (final payable total adjustments with audit metadata).
/// Discovered via ExtensionManager.
/// </summary>
public interface IAmountAdjuster
{
    string Alias { get; }
    int SortOrder => 1000;
    Task ApplyAmountAdjustmentsAsync(PriceAdjusterContext context, CancellationToken cancellationToken = default);
}
