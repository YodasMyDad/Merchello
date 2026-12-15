using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Catalog;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.ProductCreated,
    "Product Created",
    Description = "Fires when a new Merchello product is created in the catalog.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-barcode",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Catalog.Read)]
public sealed class ProductCreatedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        ProductCreatedTriggerSettings,
        ProductCreatedTriggerOutput,
        MerchelloAutomateProductCreatedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateProductCreatedNotification notification)
    {
        var output = new ProductCreatedTriggerOutput
        {
            ProductRootId = notification.ProductRootId,
            RootName = notification.RootName,
            RootUrl = notification.RootUrl,
            IsDigitalProduct = notification.IsDigitalProduct,
            AllowExternalCarrierShipping = notification.AllowExternalCarrierShipping,
            VariantCount = notification.VariantCount,
            PrimarySku = notification.PrimarySku,
            MinPrice = notification.MinPrice,
            MaxPrice = notification.MaxPrice,
            OccurredAtUtc = notification.OccurredAtUtc
        };

        yield return CreateTriggerEvent(notification, output, notification.ProductRootId, notification.StoreId);
    }

    protected override bool CanHandle(ProductCreatedTriggerOutput output, ProductCreatedTriggerSettings? settings) =>
        settings is null || MatchesOptionalTriStateBool(settings.IsDigitalProduct, output.IsDigitalProduct);
}
