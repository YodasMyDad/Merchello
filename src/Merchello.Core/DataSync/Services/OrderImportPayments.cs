namespace Merchello.Core.DataSync.Services;

/// <summary>
/// The payments that a row of an order file tells about.
/// </summary>
/// <param name="IsAmountUnknown">True when the file says that something was paid, but not how much.</param>
internal sealed record OrderImportPayments(decimal Paid, decimal Refunded, bool IsPartialRefund, bool IsAmountUnknown)
{
    public static readonly OrderImportPayments None = new(0m, 0m, false, false);
}
