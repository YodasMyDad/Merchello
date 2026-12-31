using Merchello.Core.Accounting.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Returns.Extensions;

/// <summary>
/// Display labels, badge CSS classes, and domain helpers for Return enums and entities.
/// </summary>
public static class ReturnStatusExtensions
{
    public static int GetRequestedItemCount(this Return ret) =>
        ret.LineItems?.Sum(li => li.QuantityRequested) ?? 0;

    public static int GetReceivedItemCount(this Return ret) =>
        ret.LineItems?.Sum(li => li.QuantityReceived) ?? 0;

    public static int GetRestockedItemCount(this Return ret) =>
        ret.LineItems?.Sum(li => li.QuantityRestocked) ?? 0;

    public static decimal GetItemsRefundTotal(this Return ret) =>
        ret.LineItems?.Sum(li => li.RefundAmount) ?? 0m;

    public static decimal GetRemainingRefundableAmount(this Payment payment, ICurrencyService currencyService)
    {
        var refunded = currencyService.Round(
            payment.Refunds?.Where(r => r.PaymentSuccess).Sum(r => Math.Abs(r.Amount)) ?? 0m,
            payment.CurrencyCode);
        return currencyService.Round(payment.Amount - refunded, payment.CurrencyCode);
    }

    public static string GetStatusLabel(this ReturnRefundPartStatus status) => status switch
    {
        ReturnRefundPartStatus.Refunded => "Refunded",
        ReturnRefundPartStatus.Failed => "Failed",
        ReturnRefundPartStatus.AwaitingManualPayment => "To pay by hand",
        _ => "Not confirmed"
    };

    public static string GetStatusCssClass(this ReturnRefundPartStatus status) => status switch
    {
        ReturnRefundPartStatus.Refunded => "positive",
        ReturnRefundPartStatus.Failed => "danger",
        _ => "warning"
    };

    public static string GetStatusLabel(this ReturnStatus status) => status switch
    {
        ReturnStatus.Requested => "Requested",
        ReturnStatus.Pending => "Pending",
        ReturnStatus.Approved => "Approved",
        ReturnStatus.Rejected => "Rejected",
        ReturnStatus.InTransit => "In Transit",
        ReturnStatus.Received => "Received",
        ReturnStatus.Processing => "Processing",
        ReturnStatus.Completed => "Completed",
        ReturnStatus.Cancelled => "Cancelled",
        _ => status.ToString()
    };

    public static string GetStatusCssClass(this ReturnStatus status) => status switch
    {
        ReturnStatus.Requested => "info",
        ReturnStatus.Pending => "warning",
        ReturnStatus.Approved => "info",
        ReturnStatus.Rejected => "danger",
        ReturnStatus.InTransit => "info",
        ReturnStatus.Received => "warning",
        ReturnStatus.Processing => "warning",
        ReturnStatus.Completed => "positive",
        ReturnStatus.Cancelled => "cancelled",
        _ => "default"
    };

    public static string GetReturnTypeLabel(this ReturnType returnType) => returnType switch
    {
        ReturnType.Refund => "Refund",
        ReturnType.Exchange => "Exchange",
        ReturnType.StoreCredit => "Store Credit",
        _ => returnType.ToString()
    };

    public static string GetConditionLabel(this ReturnLineItemCondition condition) => condition switch
    {
        ReturnLineItemCondition.Unknown => "Not Inspected",
        ReturnLineItemCondition.New => "New (Unopened)",
        ReturnLineItemCondition.LikeNew => "Like New",
        ReturnLineItemCondition.Used => "Used",
        ReturnLineItemCondition.Damaged => "Damaged",
        ReturnLineItemCondition.Defective => "Defective",
        _ => condition.ToString()
    };

    /// <summary>
    /// Returns true when the inspected item condition is eligible to be returned to sellable stock.
    /// Damaged, defective, and uninspected items cannot be restocked.
    /// </summary>
    public static bool IsResellable(this ReturnLineItemCondition condition) =>
        condition is ReturnLineItemCondition.New
            or ReturnLineItemCondition.LikeNew
            or ReturnLineItemCondition.Used;
}
