using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Returns;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.ReturnRefunded,
    "Return Settled / Refunded",
    Description = "Fires when a Merchello return has been settled via refund, store credit, or exchange.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-coin-dollar",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class ReturnRefundedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        ReturnRefundedTriggerSettings,
        ReturnRefundedTriggerOutput,
        MerchelloAutomateReturnRefundedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateReturnRefundedNotification notification)
    {
        var output = new ReturnRefundedTriggerOutput
        {
            ReturnId = notification.ReturnId,
            RmaNumber = notification.RmaNumber,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            ReturnType = notification.ReturnType,
            RefundAmount = notification.RefundAmount,
            RestockingFee = notification.RestockingFee,
            CurrencyCode = notification.CurrencyCode,
            RefundAmountInStoreCurrency = notification.RefundAmountInStoreCurrency,
            RefundPaymentId = notification.RefundPaymentId,
            GiftCardId = notification.GiftCardId,
            ExchangeInvoiceId = notification.ExchangeInvoiceId,
            DateCompletedUtc = notification.DateCompletedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.ReturnId, notification.DateCompletedUtc);
    }

    protected override bool CanHandle(ReturnRefundedTriggerOutput output, ReturnRefundedTriggerSettings? settings)
        => settings is null || MatchesOptionalString(settings.ReturnType, output.ReturnType);
}
