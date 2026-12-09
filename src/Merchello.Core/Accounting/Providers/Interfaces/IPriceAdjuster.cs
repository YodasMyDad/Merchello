using Merchello.Core.Accounting.Providers.Models;

namespace Merchello.Core.Accounting.Providers.Interfaces;

/// <summary>
/// Developer-extensible pre-tax price adjuster (line or order subtotal adjustments with audit metadata).
/// Discovered via ExtensionManager.
/// </summary>
public interface IPriceAdjuster
{
    string Alias { get; }
    int SortOrder => 1000;
    Task ApplyPriceAdjustmentsAsync(PriceAdjusterContext context, CancellationToken cancellationToken = default);
}
