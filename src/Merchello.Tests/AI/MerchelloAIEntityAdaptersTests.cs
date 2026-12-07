using System.Text.Json;
using Merchello.AI.EntityAdapters;
using Merchello.Core;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.AI.Core.EntityAdapter;
using Xunit;

namespace Merchello.Tests.AI;

public class MerchelloAIEntityAdaptersTests
{
    [Fact]
    public async Task ProductEntityAdapter_ReturnsSortedSubTypesAndFormatsFullProduct()
    {
        var productTypeService = new Mock<IProductTypeService>();
        productTypeService.Setup(s => s.GetProductTypes(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ProductType { Id = Guid.NewGuid(), Name = "Furniture", Alias = "furniture" },
                new ProductType { Id = Guid.NewGuid(), Name = "Apparel", Alias = "apparel" },
                new ProductType { Id = Guid.NewGuid(), Name = "Invalid", Alias = "" }
            ]);

        var services = new ServiceCollection();
        services.AddScoped(_ => productTypeService.Object);
        services.AddSingleton<MerchelloProductEntityAdapter>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
        var adapter = provider.GetRequiredService<MerchelloProductEntityAdapter>();

        adapter.EntityType.ShouldBe(Constants.EntityTypes.Products);
        adapter.HasSubTypes.ShouldBeTrue();
        adapter.Icon.ShouldBe("icon-box");

        var subTypes = (await adapter.GetEntitySubTypesAsync()).ToList();
        subTypes.Count.ShouldBe(2);
        subTypes[0].Alias.ShouldBe("apparel");
        subTypes[1].Alias.ShouldBe("furniture");

        var entity = new AISerializedEntity
        {
            EntityType = Constants.EntityTypes.Products,
            Unique = "prod-1",
            Name = "Mesh Office Chair",
            Data = JsonSerializer.SerializeToElement(new
            {
                productType = "Furniture",
                isDigitalProduct = false,
                properties = new object[]
                {
                    new { alias = "rootName", label = "Product Name", value = "Mesh Office Chair" },
                    new { alias = "metaDescription", label = "Meta Description", value = "Ergonomic lumbar support chair." }
                },
                options = new object[]
                {
                    new
                    {
                        name = "Color",
                        isVariant = true,
                        values = new object[] { new { name = "Black" }, new { name = "Grey" } }
                    },
                    new
                    {
                        name = "Extended Warranty",
                        isVariant = false,
                        values = new object[] { new { name = "3 Years" } }
                    }
                },
                variants = new object[]
                {
                    new { name = "Black", sku = "CHR-BLK", price = 299.99m, totalStock = 14, stockStatus = "InStock", @default = true }
                }
            })
        };

        var formatted = adapter.FormatForLlm(entity);

        formatted.ShouldContain("## Merchello Product: Mesh Office Chair");
        formatted.ShouldContain("Ergonomic lumbar support chair.");
        formatted.ShouldContain("### Product Options");
        formatted.ShouldContain("**Color** (Variant option): Black, Grey");
        formatted.ShouldContain("**Extended Warranty** (Add-on option): 3 Years");
        formatted.ShouldContain("### Variants");
        formatted.ShouldContain("`CHR-BLK`");
    }

    [Fact]
    public void OrderEntityAdapter_FormatsTotalsOrdersAndLineItems()
    {
        var adapter = new MerchelloOrderEntityAdapter();

        adapter.EntityType.ShouldBe(Constants.EntityTypes.Orders);
        adapter.HasSubTypes.ShouldBeFalse();

        var entity = new AISerializedEntity
        {
            EntityType = Constants.EntityTypes.Orders,
            Unique = "inv-1",
            Name = "INV-1001",
            Data = JsonSerializer.SerializeToElement(new
            {
                invoiceNumber = "INV-1001",
                currencyCode = "GBP",
                paymentStatusDisplay = "Paid",
                total = 125.50m,
                orders = new object[]
                {
                    new
                    {
                        statusLabel = "Shipped",
                        deliveryMethod = "Next Day Courier",
                        shippingCost = 5.50m,
                        lineItems = new object[]
                        {
                            new { name = "Mesh Office Chair", sku = "CHR-BLK", quantity = 1, calculatedTotal = 120.00m }
                        }
                    }
                }
            })
        };

        var formatted = adapter.FormatForLlm(entity);

        formatted.ShouldContain("## Merchello Order: INV-1001");
        formatted.ShouldContain("**Payment Status Display**: Paid");
        formatted.ShouldContain("### Fulfillment Orders & Line Items");
        formatted.ShouldContain("1x Mesh Office Chair (`CHR-BLK`)");
    }

    [Fact]
    public void CustomerDiscountEmailUpsellAdapters_ExposeEntityTypesAndFormatFields()
    {
        var adapters = new (IAIEntityAdapter Adapter, string ExpectedEntityType)[]
        {
            (new MerchelloCustomerEntityAdapter(), Constants.EntityTypes.Customers),
            (new MerchelloDiscountEntityAdapter(), Constants.EntityTypes.Discounts),
            (new MerchelloEmailEntityAdapter(), Constants.EntityTypes.Emails),
            (new MerchelloUpsellEntityAdapter(), Constants.EntityTypes.Upsells)
        };

        foreach (var (adapter, expectedEntityType) in adapters)
        {
            adapter.EntityType.ShouldBe(expectedEntityType);
            adapter.HasSubTypes.ShouldBeFalse();

            var entity = new AISerializedEntity
            {
                EntityType = expectedEntityType,
                Unique = "id-1",
                Name = "Test Entity",
                Data = JsonSerializer.SerializeToElement(new
                {
                    status = "Active",
                    properties = new object[]
                    {
                        new { alias = "name", label = "Name", value = "Summer Campaign" }
                    }
                })
            };

            var markdown = adapter.FormatForLlm(entity);
            markdown.ShouldContain("Test Entity");
            markdown.ShouldContain("Summer Campaign");
        }
    }
}
