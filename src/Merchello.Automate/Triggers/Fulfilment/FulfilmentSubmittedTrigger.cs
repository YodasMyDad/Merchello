using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Fulfilment;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.FulfilmentSubmitted,
    "Fulfilment Submitted",
    Description = "Fires when an order is successfully submitted to a fulfilment provider or 3PL.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-truck",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Orders.Read)]
public sealed class FulfilmentSubmittedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        FulfilmentSubmittedTriggerSettings,
        FulfilmentSubmittedTriggerOutput,
        MerchelloAutomateFulfilmentSubmittedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateFulfilmentSubmittedNotification notification)
    {
        var output = new FulfilmentSubmittedTriggerOutput
        {
            OrderId = notification.OrderId,
            InvoiceId = notification.InvoiceId,
            InvoiceNumber = notification.InvoiceNumber,
            WarehouseId = notification.WarehouseId,
            WarehouseName = notification.WarehouseName,
            ProviderKey = notification.ProviderKey,
            ProviderName = notification.ProviderName,
            ProviderReference = notification.ProviderReference,
            CustomerEmail = notification.CustomerEmail,
            TotalInStoreCurrency = notification.TotalInStoreCurrency,
            StoreCurrencyCode = notification.StoreCurrencyCode,
            SubmittedAtUtc = notification.SubmittedAtUtc
        };

        yield return CreateTriggerEvent(
            notification,
            output,
            notification.OrderId,
            notification.ProviderKey,
            notification.ProviderReference);
    }

    protected override bool CanHandle(FulfilmentSubmittedTriggerOutput output, FulfilmentSubmittedTriggerSettings? settings) =>
        settings is null
        || (MatchesOptionalString(settings.ProviderKey, output.ProviderKey)
            && MatchesOptionalGuid(settings.WarehouseId, output.WarehouseId));
}
