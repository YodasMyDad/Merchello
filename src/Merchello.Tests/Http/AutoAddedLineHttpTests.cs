using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Products.Models;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The basket tells the shopper which of their products brought an item along that they did not choose themselves.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class AutoAddedLineHttpTests(MerchelloHttpFixture site)
{
    /// <summary>A camera on a subscription also still says what a renewal costs in delivery.</summary>
    [Theory]
    [InlineData("/api/merchello/checkout/basket", "lineItems", false)]
    [InlineData("/api/merchello/storefront/basket", "items", false)]
    [InlineData("/api/merchello/checkout/basket", "lineItems", true)]
    [InlineData("/api/merchello/storefront/basket", "items", true)]
    public async Task AutoAddedLine_NamesTheProductThatBroughtIt(string url, string itemsName, bool isSubscription)
    {
        Product mug = null!, camera = null!, card = null!;
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse();
            data.AddServiceRegion(warehouse, "GB");
            var taxGroup = data.CreateTaxGroup($"Tax {Guid.NewGuid():N}", 0m);
            mug = Create("Mug", 8m);
            camera = Create("Camera", 100m);
            card = Create("Memory card", 5m);

            Product Create(string name, decimal price)
            {
                var root = data.CreateProductRoot(name, taxGroup);
                var product = data.CreateProduct(name, root, price);
                data.AddWarehouseToProductRoot(root, warehouse);
                data.CreateProductWarehouse(product, warehouse);
                return product;
            }
        });
        var ruleId = await CreateRuleAsync(camera.ProductRootId, card.ProductRootId);
        try
        {
            var planId = isSubscription ? await CreateMonthlyPlanAsync(camera.ProductRootId) : (Guid?)null;
            using var shopper = site.CreateStorefrontClient();
            foreach (var product in new[] { mug, camera })
            {
                using var response = await shopper.PostAsJsonAsync(
                    "/api/merchello/storefront/basket/add", new
                    {
                        productId = product.Id,
                        quantity = 1,
                        sellingPlanId = product == camera ? planId : null
                    });
                response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            }

            var lines = (await shopper.GetFromJsonAsync<JsonElement>(url)).GetProperty(itemsName).EnumerateArray()
                .ToDictionary(l => l.GetProperty("productRootName").GetString()!);

            lines["Memory card"].GetProperty("isAutoAdded").GetBoolean().ShouldBeTrue();
            lines["Memory card"].GetProperty("autoAddedForProductName").GetString().ShouldBe("Camera");
            lines["Camera"].GetProperty("autoAddedForProductName").ValueKind.ShouldBe(JsonValueKind.Null);
            lines["Camera"].GetProperty("isSubscription").GetBoolean().ShouldBe(isSubscription);
            lines["Camera"].GetProperty("renewalShipping").GetString().ShouldBe(isSubscription ? "Free" : null);
            lines["Memory card"].GetProperty("renewalShipping").ValueKind.ShouldBe(JsonValueKind.Null);
            if (isSubscription && itemsName == "lineItems")
            {
                lines["Camera"].GetProperty("renewalTotal").GetDecimal().ShouldBe(100m);
            }
        }
        finally
        {
            await using var scope = site.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IUpsellService>().DeactivateAsync(ruleId);
        }
    }

    private async Task<Guid> CreateMonthlyPlanAsync(Guid productRootId)
    {
        await using var scope = site.Services.CreateAsyncScope();
        var plans = scope.ServiceProvider.GetRequiredService<ISellingPlanService>();
        var group = (await plans.CreateGroupAsync(new CreateSellingPlanGroupDto
        {
            Name = $"Plans {Guid.NewGuid():N}",
            SellingPlans = [new() { Name = "Monthly", FreeRenewalShipping = true }]
        })).ResultObject!;
        (await plans.SetProductSellingPlanGroupsAsync(productRootId, [group.Id])).Success.ShouldBeTrue();
        return group.SellingPlans.ShouldHaveSingleItem().Id;
    }

    private async Task<Guid> CreateRuleAsync(Guid triggerRootId, Guid recommendedRootId)
    {
        await using var scope = site.Services.CreateAsyncScope();
        var upsells = scope.ServiceProvider.GetRequiredService<IUpsellService>();
        var rule = await upsells.CreateAsync(new CreateUpsellParameters
        {
            Name = $"Card for a camera {Guid.NewGuid():N}",
            Heading = "You need this",
            AutoAddToBasket = true,
            MaxProducts = 1,
            TriggerRules = [new() { TriggerType = UpsellTriggerType.SpecificProducts, TriggerIds = [triggerRootId] }],
            RecommendationRules =
            [
                new() { RecommendationType = UpsellRecommendationType.SpecificProducts, RecommendationIds = [recommendedRootId] }
            ]
        });
        (await upsells.ActivateAsync(rule.ResultObject!.Id)).Success.ShouldBeTrue();
        return rule.ResultObject.Id;
    }
}
