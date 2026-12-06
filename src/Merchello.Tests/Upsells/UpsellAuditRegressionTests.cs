using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Extensions;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Upsells;

/// <summary>
/// Regression tests verifying critical and high findings from the Upsells deep audit.
/// </summary>
[Collection("Integration Tests")]
public class UpsellAuditRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IUpsellService _upsellService;
    private readonly IUpsellEngine _upsellEngine;

    public UpsellAuditRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _upsellService = fixture.GetService<IUpsellService>();
        _upsellEngine = fixture.GetService<IUpsellEngine>();
    }

    [Fact]
    public async Task UpsellService_UpdateAsync_ClearsOptionalTextFieldsAndValidatesBounds()
    {
        var created = await _upsellService.CreateAsync(new CreateUpsellParameters
        {
            Name = "Clearable Rule",
            Description = "Internal note",
            Heading = "Recommended",
            Message = "Customer message",
            Timezone = "Europe/London",
            DisplayLocation = UpsellDisplayLocation.Checkout
        });
        created.Success.ShouldBeTrue();
        var rule = created.ResultObject!;

        // Empty string clears optional text fields to null
        var cleared = await _upsellService.UpdateAsync(rule.Id, new UpdateUpsellParameters
        {
            Description = "",
            Message = "",
            Timezone = ""
        });
        cleared.Success.ShouldBeTrue();
        cleared.ResultObject!.Description.ShouldBeNull();
        cleared.ResultObject.Message.ShouldBeNull();
        cleared.ResultObject.Timezone.ShouldBeNull();

        // CartValueBetween rejects Min > Max
        var invalidBounds = await _upsellService.UpdateAsync(rule.Id, new UpdateUpsellParameters
        {
            TriggerRules =
            [
                new CreateUpsellTriggerRuleParameters
                {
                    TriggerType = UpsellTriggerType.CartValueBetween,
                    Min = 100m,
                    Max = 50m
                }
            ]
        });
        invalidBounds.Success.ShouldBeFalse();

        // PostPurchase mode requires Confirmation display location
        var invalidPostPurchase = await _upsellService.UpdateAsync(rule.Id, new UpdateUpsellParameters
        {
            DisplayLocation = UpsellDisplayLocation.Checkout,
            CheckoutMode = CheckoutUpsellMode.PostPurchase
        });
        invalidPostPurchase.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task UpsellEngine_CheckoutModeFilter_NotStarvedByHigherPriorityInlineRules()
    {
        var triggerTypeId = Guid.NewGuid();

        // Create 5 higher-priority Inline rules (exceeding typical MaxSuggestionsPerLocation = 3)
        for (var i = 0; i < 5; i++)
        {
            var inline = await _upsellService.CreateAsync(new CreateUpsellParameters
            {
                Name = $"Inline {i}",
                Heading = $"Inline {i}",
                Message = "Inline message",
                Priority = 10 + i,
                DisplayLocation = UpsellDisplayLocation.Checkout | UpsellDisplayLocation.Confirmation,
                CheckoutMode = CheckoutUpsellMode.Inline,
                TriggerRules =
                [
                    new CreateUpsellTriggerRuleParameters
                    {
                        TriggerType = UpsellTriggerType.ProductTypes,
                        TriggerIds = [triggerTypeId]
                    }
                ]
            });
            inline.Success.ShouldBeTrue();
            await _upsellService.ActivateAsync(inline.ResultObject!.Id);
        }

        // Create a lower-priority PostPurchase rule
        var postPurchase = await _upsellService.CreateAsync(new CreateUpsellParameters
        {
            Name = "Post Purchase Offer",
            Heading = "One last thing",
            Message = "Add with one click",
            Priority = 500,
            DisplayLocation = UpsellDisplayLocation.Confirmation,
            CheckoutMode = CheckoutUpsellMode.PostPurchase,
            TriggerRules =
            [
                new CreateUpsellTriggerRuleParameters
                {
                    TriggerType = UpsellTriggerType.ProductTypes,
                    TriggerIds = [triggerTypeId]
                }
            ]
        });
        postPurchase.Success.ShouldBeTrue();
        await _upsellService.ActivateAsync(postPurchase.ResultObject!.Id);

        var context = new UpsellContext
        {
            Location = UpsellDisplayLocation.Confirmation,
            CheckoutModeFilter = CheckoutUpsellMode.PostPurchase,
            LineItems =
            [
                new UpsellContextLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    ProductId = Guid.NewGuid(),
                    ProductRootId = Guid.NewGuid(),
                    ProductTypeId = triggerTypeId,
                    Sku = "TRIG-1",
                    Quantity = 1,
                    UnitPrice = 50m
                }
            ]
        };

        var results = await _upsellEngine.GetSuggestionsForLocationAsync(context, UpsellDisplayLocation.Confirmation);
        results.ShouldContain(s => s.UpsellRuleId == postPurchase.ResultObject!.Id);

        // Regular Confirmation (no CheckoutModeFilter) must exclude PostPurchase rules
        var regularConfirmation = await _upsellEngine.GetSuggestionsForLocationAsync(
            new UpsellContext
            {
                Location = UpsellDisplayLocation.Confirmation,
                LineItems = context.LineItems
            },
            UpsellDisplayLocation.Confirmation);

        regularConfirmation.ShouldNotContain(s => s.UpsellRuleId == postPurchase.ResultObject!.Id);
    }

    [Fact]
    public async Task UpsellEngine_BestSellerSort_StillReturnsUnsoldMatchingProductsWhenOtherProductHasSales()
    {
        var db = _fixture.CreateDataBuilder();
        var warehouse = db.CreateWarehouse("Main Hub");
        db.AddServiceRegion(warehouse, "GB");

        var triggerType = db.CreateProductType("Shirts", "shirts");
        var recType = db.CreateProductType("Accessories", "accessories");

        var triggerRoot = db.CreateProductRoot("Trigger Shirt", productType: triggerType);
        db.AddWarehouseToProductRoot(triggerRoot, warehouse);
        var triggerProduct = db.CreateProduct("Trigger Shirt M", triggerRoot, price: 40m);
        db.CreateProductWarehouse(triggerProduct, warehouse, stock: 50, trackStock: false);

        var soldRoot = db.CreateProductRoot("Sold Belt", productType: recType);
        db.AddWarehouseToProductRoot(soldRoot, warehouse);
        var soldProduct = db.CreateProduct("Sold Belt", soldRoot, price: 25m);
        db.CreateProductWarehouse(soldProduct, warehouse, stock: 50, trackStock: false);

        var unsoldRoot = db.CreateProductRoot("Unsold Scarf", productType: recType);
        db.AddWarehouseToProductRoot(unsoldRoot, warehouse);
        var unsoldProduct = db.CreateProduct("Unsold Scarf", unsoldRoot, price: 15m);
        db.CreateProductWarehouse(unsoldProduct, warehouse, stock: 50, trackStock: false);

        // Record a completed order for soldProduct ONLY
        var invoice = db.CreateInvoice(total: 25m);
        var order = db.CreateOrder(invoice, warehouse, status: OrderStatus.Completed);
        db.CreateLineItem(order, soldProduct, quantity: 3, amount: 25m);

        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var created = await _upsellService.CreateAsync(new CreateUpsellParameters
        {
            Name = "BestSeller Accessories",
            Heading = "Complete your look",
            SortBy = UpsellSortBy.BestSeller,
            MaxProducts = 4,
            DisplayLocation = UpsellDisplayLocation.Checkout,
            TriggerRules =
            [
                new CreateUpsellTriggerRuleParameters
                {
                    TriggerType = UpsellTriggerType.ProductTypes,
                    TriggerIds = [triggerType.Id]
                }
            ],
            RecommendationRules =
            [
                new CreateUpsellRecommendationRuleParameters
                {
                    RecommendationType = UpsellRecommendationType.ProductTypes,
                    RecommendationIds = [recType.Id]
                }
            ]
        });
        created.Success.ShouldBeTrue();
        await _upsellService.ActivateAsync(created.ResultObject!.Id);

        var suggestions = await _upsellEngine.GetSuggestionsAsync(new UpsellContext
        {
            Location = UpsellDisplayLocation.Checkout,
            CountryCode = "GB",
            LineItems =
            [
                new UpsellContextLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    ProductId = triggerProduct.Id,
                    ProductRootId = triggerRoot.Id,
                    ProductTypeId = triggerType.Id,
                    Sku = triggerProduct.Sku ?? "TRIG",
                    Quantity = 1,
                    UnitPrice = 40m
                }
            ]
        });

        suggestions.Count.ShouldBe(1);
        var recIds = suggestions[0].Products.Select(p => p.ProductRootId).ToList();
        recIds.Count.ShouldBe(2);
        recIds[0].ShouldBe(soldRoot.Id); // Best seller ranked first
        recIds[1].ShouldBe(unsoldRoot.Id); // Unsold matching product still backfilled (not dropped!)
    }

    [Fact]
    public async Task UpsellRuleNameResolver_PreservesExactIdOrder()
    {
        var typeZId = Guid.NewGuid();
        var typeAId = Guid.NewGuid();

        var productTypeServiceMock = new Mock<IProductTypeService>();
        // Deliberately return in alphabetical order (Alpha before Zebra) while requested IDs are [typeZId, typeAId]
        productTypeServiceMock
            .Setup(s => s.GetProductTypes(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProductType { Id = typeAId, Name = "Alpha Type", Alias = "alpha" },
                new ProductType { Id = typeZId, Name = "Zebra Type", Alias = "zebra" }
            ]);

        var nameResolver = new UpsellRuleNameResolver(
            Mock.Of<IProductService>(),
            Mock.Of<IProductFilterService>(),
            productTypeServiceMock.Object,
            Mock.Of<IProductCollectionService>(),
            Mock.Of<ISupplierService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<ICustomerSegmentService>());

        var rules = new List<UpsellTriggerRuleDto>
        {
            new()
            {
                TriggerType = UpsellTriggerType.ProductTypes,
                TriggerIds = [typeZId, typeAId]
            }
        };

        await nameResolver.ResolveTriggerRuleNamesAsync(rules);
        rules.Count.ShouldBe(1);
        rules[0].TriggerIds.ShouldBe([typeZId, typeAId]);
        rules[0].TriggerNames.ShouldBe(["Zebra Type", "Alpha Type"]);
    }

    [Fact]
    public void UpsellDisplayStylesSanitizer_PreservesOrderBumpAndCssColor4Syntax()
    {
        var sanitized = UpsellDisplayStylesSanitizer.Sanitize(new UpsellDisplayStyles
        {
            OrderBump = new UpsellSurfaceStyle
            {
                Container = new UpsellElementStyle
                {
                    BackgroundColor = "rgb(255 240 200 / 80%)",
                    BorderColor = "hsl(210 60% 45% / 0.5)",
                    BorderStyle = "dashed",
                    BorderWidth = 2,
                    BorderRadius = 12
                }
            }
        });

        sanitized.ShouldNotBeNull();
        sanitized!.OrderBump.ShouldNotBeNull();
        sanitized.OrderBump!.Container.ShouldNotBeNull();
        sanitized.OrderBump.Container!.BackgroundColor.ShouldBe("rgb(255 240 200 / 80%)");
        sanitized.OrderBump.Container.BorderColor.ShouldBe("hsl(210 60% 45% / 0.5)");
    }
}
