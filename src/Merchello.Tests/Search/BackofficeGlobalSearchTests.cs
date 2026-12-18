using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Search.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Search;

[Collection("Integration Tests")]
public class BackofficeGlobalSearchTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BackofficeGlobalSearchTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task SearchAsync_FindsProductsOrdersCustomersDiscountsAndDraftOrders()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Aurora Fleece Pullover");
        root.Vendor = "NordicTrail";
        var variant = data.CreateProduct("Aurora Fleece M", root, price: 85m);
        variant.Sku = "AUR-FLC-M";

        var customer = data.CreateCustomer("aurora.buyer@example.com", "Aurora", "Vance");
        customer.Phone = "+44 7700 900123";

        var invoice = data.CreateInvoice("aurora.buyer@example.com", 185m, customer);
        invoice.InvoiceNumber = "INV-AUR-500";
        invoice.BillingAddress.Name = "Aurora Vance";
        data.CreatePayment(invoice, 185m);

        var discount = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Aurora Launch Promo",
            Code = "AURORA20",
            Method = DiscountMethod.Code,
            Status = DiscountStatus.Active,
            ValueType = DiscountValueType.Percentage,
            Value = 20m
        };
        _fixture.DbContext.Discounts.Add(discount);

        var draft = new DraftOrder
        {
            Id = Guid.NewGuid(),
            DraftNumber = "DRF-AUR-99",
            Status = DraftOrderStatus.Open,
            CustomerEmail = "aurora.buyer@example.com",
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            StoreCurrencyCode = "USD",
            Total = 95m
        };
        draft.BillingAddress.Name = "Aurora Vance";
        _fixture.DbContext.DraftOrders.Add(draft);

        await data.SaveChangesAsync();

        var service = _fixture.GetService<IBackofficeGlobalSearchService>();

        var result = await service.SearchAsync(new BackofficeGlobalSearchParameters
        {
            Query = "aurora",
            CanSearchProducts = true,
            CanSearchOrders = true,
            CanSearchCustomers = true,
            CanSearchDiscounts = true,
            CanSearchDraftOrders = true
        });

        result.Total.ShouldBe(5);
        result.Items.Count.ShouldBe(5);

        var productItem = result.Items.Single(i => i.EntityType == BackofficeGlobalSearchEntityTypes.Product);
        productItem.Id.ShouldBe(root.Id);
        productItem.Name.ShouldBe("Aurora Fleece Pullover");
        productItem.Subtitle!.ShouldContain("AUR-FLC-M");
        productItem.StatusLabel.ShouldBe("Active");
        productItem.StatusCssClass.ShouldBe("positive");

        var orderItem = result.Items.Single(i => i.EntityType == BackofficeGlobalSearchEntityTypes.Order);
        orderItem.Id.ShouldBe(invoice.Id);
        orderItem.Name.ShouldBe("INV-AUR-500");
        orderItem.StatusLabel.ShouldBe("Paid");
        orderItem.StatusCssClass.ShouldBe("paid");

        var customerItem = result.Items.Single(i => i.EntityType == BackofficeGlobalSearchEntityTypes.Customer);
        customerItem.Id.ShouldBe(customer.Id);
        customerItem.Name.ShouldBe("Aurora Vance");
        customerItem.Subtitle!.ShouldContain("aurora.buyer@example.com");

        var discountItem = result.Items.Single(i => i.EntityType == BackofficeGlobalSearchEntityTypes.Discount);
        discountItem.Id.ShouldBe(discount.Id);
        discountItem.Subtitle!.ShouldContain("AURORA20");
        discountItem.StatusLabel.ShouldBe("Active");

        var draftItem = result.Items.Single(i => i.EntityType == BackofficeGlobalSearchEntityTypes.DraftOrder);
        draftItem.Id.ShouldBe(draft.Id);
        draftItem.Name.ShouldBe("DRF-AUR-99");
        draftItem.StatusLabel.ShouldBe("Open");
        draftItem.StatusCssClass.ShouldBe("info");

        // Exact SKU match finds product directly
        var skuResult = await service.SearchAsync(new BackofficeGlobalSearchParameters
        {
            Query = "AUR-FLC-M",
            CanSearchProducts = true
        });
        skuResult.Total.ShouldBe(1);
        skuResult.Items.Single().Id.ShouldBe(root.Id);

        // Exact GUID lookup finds entity directly
        var guidResult = await service.SearchAsync(new BackofficeGlobalSearchParameters
        {
            Query = invoice.Id.ToString(),
            CanSearchOrders = true
        });
        guidResult.Total.ShouldBe(1);
        guidResult.Items.Single().Id.ShouldBe(invoice.Id);
    }

    [Fact]
    public async Task SearchAsync_EnforcesPerDomainRbacAndExcludesAnonymizedAndDeleted()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Zephyr Tent");
        data.CreateProduct("Zephyr Tent 2P", root, price: 299m);

        var activeCustomer = data.CreateCustomer("zephyr.active@example.com", "Zephyr", "Active");
        var anonymizedCustomer = data.CreateCustomer("zephyr.erased@example.com", "Zephyr", "Erased");
        anonymizedCustomer.IsAnonymized = true;

        var liveInvoice = data.CreateInvoice("zephyr.active@example.com", 299m, activeCustomer);
        liveInvoice.InvoiceNumber = "INV-ZEPHYR-1";

        var deletedInvoice = data.CreateInvoice("zephyr.active@example.com", 199m, activeCustomer);
        deletedInvoice.InvoiceNumber = "INV-ZEPHYR-DEL";
        deletedInvoice.IsDeleted = true;

        _fixture.DbContext.Discounts.Add(new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Zephyr Discount",
            Code = "ZEPHYR10",
            Method = DiscountMethod.Code,
            Status = DiscountStatus.Active,
            ValueType = DiscountValueType.Percentage,
            Value = 10m
        });

        await data.SaveChangesAsync();

        var service = _fixture.GetService<IBackofficeGlobalSearchService>();

        // 1. User with ONLY Catalog.Read sees ONLY products
        var catalogOnly = await service.SearchAsync(new BackofficeGlobalSearchParameters
        {
            Query = "zephyr",
            CanSearchProducts = true,
            CanSearchOrders = false,
            CanSearchCustomers = false,
            CanSearchDiscounts = false,
            CanSearchDraftOrders = false
        });
        catalogOnly.Items.Select(i => i.EntityType).ShouldAllBe(t => t == BackofficeGlobalSearchEntityTypes.Product);
        catalogOnly.Total.ShouldBe(1);

        // 2. Full-permission user still never sees anonymized customers or soft-deleted invoices
        var fullAccess = await service.SearchAsync(new BackofficeGlobalSearchParameters
        {
            Query = "zephyr",
            CanSearchProducts = true,
            CanSearchOrders = true,
            CanSearchCustomers = true,
            CanSearchDiscounts = true,
            CanSearchDraftOrders = true
        });
        fullAccess.Items.ShouldNotContain(i => i.Id == anonymizedCustomer.Id);
        fullAccess.Items.ShouldNotContain(i => i.Id == deletedInvoice.Id);
        fullAccess.Items.ShouldContain(i => i.Id == activeCustomer.Id);
        fullAccess.Items.ShouldContain(i => i.Id == liveInvoice.Id);
    }

    [Fact]
    public async Task SearchAsync_EnforcesMultiStoreIsolation()
    {
        var data = _fixture.CreateDataBuilder();
        var prodA = data.CreateProductRoot("Apex Jacket Store A");
        data.CreateProduct("Apex Jacket A", prodA, price: 100m);

        var prodB = data.CreateProductRoot("Apex Jacket Store B");
        data.CreateProduct("Apex Jacket B", prodB, price: 120m);

        var customer = data.CreateCustomer("multi@example.com", "Multi", "Buyer");
        var invoiceA = data.CreateInvoice("multi@example.com", 100m, customer);
        invoiceA.InvoiceNumber = "INV-APEX-A";

        var discountA = new Discount
        {
            Id = Guid.NewGuid(),
            Name = "Apex Promo A",
            Code = "APEXA",
            Method = DiscountMethod.Code,
            Status = DiscountStatus.Active,
            ValueType = DiscountValueType.Percentage,
            Value = 10m
        };
        _fixture.DbContext.Discounts.Add(discountA);

        await data.SaveChangesAsync();

        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeBRes = await multiStore.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "apex-store-b",
            DisplayName = "Apex Store B"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;
        (await multiStore.SetStoreProductsAsync(storeB.Id, true, [prodB.Id])).Success.ShouldBeTrue();

        var invoiceB = data.CreateInvoice("multi@example.com", 120m, customer);
        invoiceB.InvoiceNumber = "INV-APEX-B";
        invoiceB.StoreId = storeB.Id;

        var discountB = new Discount
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            Name = "Apex Promo B",
            Code = "APEXB",
            Method = DiscountMethod.Code,
            Status = DiscountStatus.Active,
            ValueType = DiscountValueType.Percentage,
            Value = 10m
        };
        _fixture.DbContext.Discounts.Add(discountB);

        var draftA = new DraftOrder
        {
            Id = Guid.NewGuid(),
            DraftNumber = "DRF-APEX-A",
            Status = DraftOrderStatus.Open,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            StoreCurrencyCode = "USD"
        };
        var draftB = new DraftOrder
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            DraftNumber = "DRF-APEX-B",
            Status = DraftOrderStatus.Open,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            StoreCurrencyCode = "USD"
        };
        _fixture.DbContext.DraftOrders.AddRange(draftA, draftB);
        await data.SaveChangesAsync();

        var storeContext = _fixture.GetService<IStoreContext>();
        var service = _fixture.GetService<IBackofficeGlobalSearchService>();

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var result = await service.SearchAsync(new BackofficeGlobalSearchParameters
            {
                Query = "apex",
                CanSearchProducts = true,
                CanSearchOrders = true,
                CanSearchCustomers = false,
                CanSearchDiscounts = true,
                CanSearchDraftOrders = true
            });

            // Store B must ONLY see Store B's product, order, discount, and draft — ZERO Store A leakage!
            result.Items.Select(i => i.Id).ShouldBe(
                [prodB.Id, invoiceB.Id, discountB.Id, draftB.Id],
                ignoreOrder: true);
            result.Items.ShouldNotContain(i => i.Id == prodA.Id);
            result.Items.ShouldNotContain(i => i.Id == invoiceA.Id);
            result.Items.ShouldNotContain(i => i.Id == discountA.Id);
            result.Items.ShouldNotContain(i => i.Id == draftA.Id);
        }
    }

    [Fact]
    public async Task BackofficeSearchApiController_PassesExactUserPermissionsToService()
    {
        BackofficeGlobalSearchParameters? captured = null;
        var serviceMock = new Mock<IBackofficeGlobalSearchService>();
        serviceMock
            .Setup(s => s.SearchAsync(It.IsAny<BackofficeGlobalSearchParameters>(), It.IsAny<CancellationToken>()))
            .Callback<BackofficeGlobalSearchParameters, CancellationToken>((p, _) => captured = p)
            .ReturnsAsync(new BackofficeGlobalSearchResultDto { Total = 0, Items = [] });

        var permMock = new Mock<IMerchelloCurrentUserPermissionService>();
        permMock.Setup(p => p.HasPermission(MerchelloPermissions.Catalog.Read)).Returns(true);
        permMock.Setup(p => p.HasPermission(MerchelloPermissions.Orders.Read)).Returns(false);
        permMock.Setup(p => p.HasPermission(MerchelloPermissions.Customers.Read)).Returns(true);
        permMock.Setup(p => p.HasPermission(MerchelloPermissions.Discounts.Read)).Returns(false);

        var controller = new BackofficeSearchApiController(serviceMock.Object, permMock.Object);
        var response = await controller.SearchGlobal("hoodie", skip: 5, take: 15, entityTypes: ["merchello-product"]);

        var ok = response.ShouldBeOfType<OkObjectResult>();
        ok.Value.ShouldBeOfType<BackofficeGlobalSearchResultDto>();

        captured.ShouldNotBeNull();
        captured.Query.ShouldBe("hoodie");
        captured.Skip.ShouldBe(5);
        captured.Take.ShouldBe(15);
        captured.CanSearchProducts.ShouldBeTrue();
        captured.CanSearchOrders.ShouldBeFalse();
        captured.CanSearchDraftOrders.ShouldBeFalse();
        captured.CanSearchCustomers.ShouldBeTrue();
        captured.CanSearchDiscounts.ShouldBeFalse();
    }

    [Fact]
    public async Task SearchAsync_RanksExactSkuAndVariantIdentifiersFirstBeyondPerDomainCandidateLimit()
    {
        var data = _fixture.CreateDataBuilder();

        // Create 65 alphabetically earlier products whose names contain "bolt" so any unprioritized Take(60) would drop ZZZ exact SKU
        for (var i = 0; i < 65; i++)
        {
            var filler = data.CreateProductRoot($"AAA Bolt Filler {i:D3}");
            var fillerVar = data.CreateProduct($"AAA Bolt Filler {i:D3}", filler, price: 10m);
            fillerVar.Sku = $"FILL-BOLT-{i:D3}";
        }

        var exactRoot = data.CreateProductRoot("ZZZ Titanium Fastener");
        var exactVariant = data.CreateProduct("ZZZ Titanium Fastener M8", exactRoot, price: 25m);
        exactVariant.Sku = "BOLT";
        exactVariant.Gtin = "0012345678905";
        exactVariant.SupplierSku = "SUP-BOLT-99";
        await data.SaveChangesAsync();

        var service = _fixture.GetService<IBackofficeGlobalSearchService>();

        var skuExact = await service.SearchAsync(new BackofficeGlobalSearchParameters
        {
            Query = "BOLT",
            CanSearchProducts = true,
            Take = 5
        });
        skuExact.Items.First().Id.ShouldBe(exactRoot.Id);
        skuExact.Items.First().Score.ShouldBe(950);

        var gtinExact = await service.SearchAsync(new BackofficeGlobalSearchParameters
        {
            Query = "0012345678905",
            CanSearchProducts = true
        });
        gtinExact.Items.Single().Id.ShouldBe(exactRoot.Id);
        gtinExact.Items.Single().Score.ShouldBe(950);

        var variantGuid = await service.SearchAsync(new BackofficeGlobalSearchParameters
        {
            Query = exactVariant.Id.ToString(),
            CanSearchProducts = true
        });
        variantGuid.Items.Single().Id.ShouldBe(exactRoot.Id);
        variantGuid.Items.Single().Score.ShouldBe(1000);
    }
}
