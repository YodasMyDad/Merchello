using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Orders;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.InvoiceCreated,
    "Invoice Created",
    Description = "Fires when a new Merchello invoice is created (checkout confirmation or manual order).",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-receipt-dollar",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class InvoiceCreatedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        InvoiceCreatedTriggerSettings,
        InvoiceCreatedTriggerOutput,
        MerchelloAutomateInvoiceCreatedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateInvoiceCreatedNotification notification)
    {
        var output = new InvoiceCreatedTriggerOutput
        {
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            CustomerId = notification.CustomerId,
            CustomerEmail = notification.CustomerEmail,
            MemberKey = notification.MemberKey,
            SourceType = notification.SourceType,
            Channel = notification.Channel,
            SubTotal = notification.SubTotal,
            Tax = notification.Tax,
            Discount = notification.Discount,
            Total = notification.Total,
            CurrencyCode = notification.CurrencyCode,
            TotalInStoreCurrency = notification.TotalInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            PricingExchangeRate = notification.PricingExchangeRate,
            OrderCount = notification.OrderCount,
            PurchaseOrder = notification.PurchaseOrder,
            DateCreatedUtc = notification.DateCreatedUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.InvoiceId);
    }

    protected override bool CanHandle(InvoiceCreatedTriggerOutput output, InvoiceCreatedTriggerSettings? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return MatchesOptionalString(settings.SourceType, output.SourceType)
            && MatchesOptionalString(settings.CurrencyCode, output.CurrencyCode)
            && MatchesOptionalMinDecimal(settings.MinTotalInStoreCurrency, output.TotalInStoreCurrency);
    }
}
