using Merchello.Controllers;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Events;

namespace Merchello.Site.Shared.Services;

/// <summary>
/// Keeps <see cref="StarterProductLedger"/> up to date. A starter product is a product made by the request that
/// installs the sample data: nothing else makes products in such a request, and a merchant's own product comes from
/// another request, an import or a job. As soon as anyone else saves the product, it is the merchant's.
/// </summary>
public class StarterProductTracker(
    StarterProductLedger ledger,
    IHttpContextAccessor httpContextAccessor,
    ILogger<StarterProductTracker> logger)
    : INotificationAsyncHandler<ProductCreatedNotification>,
      INotificationAsyncHandler<ProductSavedNotification>
{
    public Task HandleAsync(ProductCreatedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (IsSampleDataRequest())
            {
                ledger.Add(notification.Product.Id, GetDefaultVariantId(notification.Product));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Product {ProductRootId} will not get its starter photos.", notification.Product.Id);
        }

        return Task.CompletedTask;
    }

    public Task HandleAsync(ProductSavedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            if (IsSampleDataRequest())
            {
                // The sample data saves its own products a few times while it builds them
                ledger.Update(notification.Product.Id, GetDefaultVariantId(notification.Product));
            }
            else
            {
                ledger.Close(notification.Product.Id);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not note that product {ProductRootId} was changed.", notification.Product.Id);
        }

        return Task.CompletedTask;
    }

    public static Guid? GetDefaultVariantId(ProductRoot product) => product.Products.FirstOrDefault(p => p.Default)?.Id;

    private bool IsSampleDataRequest()
    {
        var controller = httpContextAccessor.HttpContext?
            .GetEndpoint()?
            .Metadata.GetMetadata<ControllerActionDescriptor>()?
            .ControllerTypeInfo.AsType();
        return controller == typeof(SeedDataApiController) || controller == typeof(SetupApiController);
    }
}
