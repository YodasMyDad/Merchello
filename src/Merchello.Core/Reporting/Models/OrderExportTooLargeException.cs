namespace Merchello.Core.Reporting.Models;

/// <summary>
/// Thrown when a date range holds more orders than one export can, so that no order is left out without a word.
/// </summary>
public class OrderExportTooLargeException(int maxOrders)
    : InvalidOperationException(FormattableString.Invariant(
        $"This date range has more than {maxOrders:N0} orders. Choose a shorter range and export the rest separately."))
{
    /// <summary>
    /// The largest number of orders in one export.
    /// </summary>
    public int MaxOrders { get; } = maxOrders;
}
