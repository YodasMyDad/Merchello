using Merchello.Core.Notifications.Product;
using Merchello.Site.Shared.Services;
using Umbraco.Cms.Core.Composing;

namespace Merchello.Site.Shared.Composers;

public class StarterProductComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.Services.AddSingleton<StarterProductLedger>();
        builder.AddNotificationAsyncHandler<ProductCreatedNotification, StarterProductTracker>();
        builder.AddNotificationAsyncHandler<ProductSavedNotification, StarterProductTracker>();
    }
}
