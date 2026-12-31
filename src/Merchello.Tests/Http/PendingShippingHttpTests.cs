using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Products.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The basket API says whether a delivery cost of 0 is free delivery or a cost that is not known yet.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class PendingShippingHttpTests(MerchelloHttpFixture site)
{
    private const string BasketUrl = "/api/merchello/storefront/basket";

    [Theory]
    [InlineData(null, false, true, 0)]
    [InlineData(0, false, false, 0)]
    [InlineData(4, false, false, 4)]
    [InlineData(null, true, false, 0)]
    public async Task Basket_SaysWhetherTheDeliveryCostIsKnown(int? deliveryCost, bool isDigital, bool isPending, int shipping)
    {
        Product product = null!;
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse();
            data.AddServiceRegion(warehouse, "US");
            data.AddServiceRegion(warehouse, "GB");
            if (deliveryCost.HasValue)
            {
                data.CreateShippingOption("Delivery", warehouse, fixedCost: deliveryCost.Value);
            }

            product = data.CreateProduct(price: 10m);
            product.ProductRoot!.IsDigitalProduct = isDigital;
            data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
            data.CreateProductWarehouse(product, warehouse, stock: 100);
        });
        using var shopper = site.CreateStorefrontClient();
        var requests = new QuoteShop(site);
        var flatRate = await requests.UseAsync<IShippingProviderManager, Guid>(async providers =>
            (await providers.SaveConfigurationAsync(new ShippingProviderConfiguration { ProviderKey = "flat-rate", DisplayName = "Flat rate", IsEnabled = true })).Id);
        try
        {
            // The second time the basket has a stored delivery cost
            for (var i = 0; i < 2; i++)
            {
                using var added = await shopper.PostAsJsonAsync($"{BasketUrl}/add", new { productId = product.Id, quantity = 1 });
                added.StatusCode.ShouldBe(HttpStatusCode.OK, await added.Content.ReadAsStringAsync());

                var basket = await shopper.GetFromJsonAsync<JsonElement>(BasketUrl);
                basket.GetProperty("itemCount").GetInt32().ShouldBe(i + 1);
                basket.GetProperty("shipping").GetDecimal().ShouldBe(shipping, basket.ToString());
                basket.GetProperty("isShippingPending").GetBoolean().ShouldBe(isPending);
            }
        }
        finally
        {
            await requests.UseAsync<IShippingProviderManager, bool>(providers => providers.DeleteConfigurationAsync(flatRate));
        }
    }
}
