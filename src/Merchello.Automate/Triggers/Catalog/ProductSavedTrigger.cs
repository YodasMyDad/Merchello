using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Core.Authorization;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Catalog;

[Trigger(
    MerchelloAutomateConstants.TriggerAliases.ProductSaved,
    "Product Updated",
    Description = "Fires when a Merchello product is updated and saved.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-barcode",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Catalog.Read)]
public sealed class ProductSavedTrigger(TriggerInfrastructure infrastructure)
    : MerchelloNotificationTriggerBase<
        ProductSavedTriggerSettings,
        ProductSavedTriggerOutput,
        MerchelloAutomateProductSavedNotification>(infrastructure)
{
    public override IEnumerable<TriggerEvent> MapEvent(MerchelloAutomateProductSavedNotification notification)
    {
        var output = new ProductSavedTriggerOutput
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

        yield return CreateTriggerEvent(notification, output, notification.ProductRootId, notification.OccurredAtUtc, notification.StoreId);
    }

    protected override bool CanHandle(ProductSavedTriggerOutput output, ProductSavedTriggerSettings? settings) =>
        settings is null || MatchesOptionalTriStateBool(settings.IsDigitalProduct, output.IsDigitalProduct);
}
