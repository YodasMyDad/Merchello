using System.Text;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Phase3;

[Collection("Integration Tests")]
public class Phase3BackofficeAndPdfBrandingTests : IClassFixture<ServiceTestFixture>
{
    private static readonly byte[] ValidPngLogoBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");

    private readonly ServiceTestFixture _fixture;

    public Phase3BackofficeAndPdfBrandingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    private IMerchelloStoreSettingsService CreateRealStoreSettingsService()
    {
        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((
                string _,
                Func<CancellationToken, Task<MerchelloStore?>> factory,
                TimeSpan? _,
                IEnumerable<string>? _,
                CancellationToken ct) => factory(ct));

        var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<Guid?>())).Returns((Guid? _) => null);
        mediaUrlResolverMock.Setup(x => x.ResolveMediaUrl(It.IsAny<string?>())).Returns((string? _) => null);

        static IOptionsMonitor<T> MonitorOf<T>(T value) where T : class
        {
            var m = new Mock<IOptionsMonitor<T>>();
            m.Setup(x => x.CurrentValue).Returns(value);
            return m.Object;
        }

        return new MerchelloStoreSettingsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            cacheMock.Object,
            MonitorOf(new MerchelloSettings()),
            MonitorOf(new CheckoutSettings()),
            MonitorOf(new AbandonedCheckoutSettings()),
            MonitorOf(new InvoiceReminderSettings()),
            MonitorOf(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            mediaUrlResolverMock.Object,
            new Mock<ILogger<MerchelloStoreSettingsService>>().Object);
    }

    [Fact]
    public async Task StoreSettings_PersistsPdfBrandingFieldsAndEnforcesMaxLengths()
    {
        var settingsService = CreateRealStoreSettingsService();
        var logoKey = Guid.NewGuid();

        var current = await settingsService.GetStoreConfigurationAsync();
        current.Store.LogoMediaKey = logoKey;
        current.Store.TaxRegistrationNumber = "GB 987 6543 21";
        current.Store.DocumentFooterNotes = "Bank: Merchello Bank\nSort Code: 00-00-00";

        var saveResult = await settingsService.SaveStoreConfigurationAsync(current);
        saveResult.Success.ShouldBeTrue();
        saveResult.ResultObject.ShouldNotBeNull();
        saveResult.ResultObject!.Store.TaxRegistrationNumber.ShouldBe("GB 987 6543 21");
        saveResult.ResultObject.Store.DocumentFooterNotes.ShouldBe("Bank: Merchello Bank\nSort Code: 00-00-00");

        var runtime = await settingsService.GetRuntimeSettingsAsync();
        runtime.Merchello.Store.LogoMediaKey.ShouldBe(logoKey);
        runtime.Merchello.Store.TaxRegistrationNumber.ShouldBe("GB 987 6543 21");
        runtime.Merchello.Store.DocumentFooterNotes.ShouldBe("Bank: Merchello Bank\nSort Code: 00-00-00");

        // Validation rejects excessive lengths
        var tooLong = await settingsService.GetStoreConfigurationAsync();
        tooLong.Store.TaxRegistrationNumber = new string('X', 101);
        var tooLongVatResult = await settingsService.SaveStoreConfigurationAsync(tooLong);
        tooLongVatResult.Success.ShouldBeFalse();

        var tooLongNotes = await settingsService.GetStoreConfigurationAsync();
        tooLongNotes.Store.DocumentFooterNotes = new string('N', 1001);
        var tooLongNotesResult = await settingsService.SaveStoreConfigurationAsync(tooLongNotes);
        tooLongNotesResult.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task PdfOrderDocumentRenderer_RendersBrandedInvoicePackingSlipAndLegacyFallbackCleanly()
    {
        var settingsService = CreateRealStoreSettingsService();
        var paymentService = _fixture.GetService<IPaymentService>();
        var pdfService = _fixture.GetService<IPdfService>();
        var currencyService = _fixture.GetService<ICurrencyService>();
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var options = _fixture.GetService<IOptions<MerchelloSettings>>();

        var logoKey = Guid.NewGuid();
        var config = await settingsService.GetStoreConfigurationAsync();
        config.Store.Name = "Merchello Branded Co";
        config.Store.LogoMediaKey = logoKey;
        config.Store.TaxRegistrationNumber = "EU-VAT-424242";
        config.Store.DocumentFooterNotes = "Thank you for your business. Terms: Net 30.";
        (await settingsService.SaveStoreConfigurationAsync(config)).Success.ShouldBeTrue();

        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Express", warehouse, fixedCost: 10m);
        var customer = dataBuilder.CreateCustomer("pdfbuyer@example.com", "Alex", "Mercer");
        var invoice = dataBuilder.CreateInvoice("pdfbuyer@example.com", total: 110m, customer: customer);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        dataBuilder.CreateLineItem(order, name: "Branded Jacket", quantity: 1, amount: 100m);
        dataBuilder.CreatePayment(invoice, amount: 110m, currencyCode: invoice.CurrencyCode);
        await dataBuilder.SaveChangesAsync();

        var mediaResolverMock = new Mock<IMediaContentResolver>();
        mediaResolverMock
            .Setup(r => r.ReadMediaBytesAsync(logoKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ValidPngLogoBytes);

        var renderer = new PdfOrderDocumentRenderer(
            scopeProvider,
            pdfService,
            currencyService,
            templateService,
            options,
            storeSettingsService: settingsService,
            mediaContentResolver: mediaResolverMock.Object,
            paymentService: paymentService);

        var invoiceDoc = await renderer.RenderInvoicePdfAsync(invoice.Id);
        invoiceDoc.ShouldNotBeNull();
        invoiceDoc!.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(invoiceDoc.Content, 0, 8).ShouldStartWith("%PDF-");

        var packingSlipDoc = await renderer.RenderPackingSlipPdfAsync(order.Id, hidePrices: true);
        packingSlipDoc.ShouldNotBeNull();
        packingSlipDoc!.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(packingSlipDoc.Content, 0, 8).ShouldStartWith("%PDF-");

        mediaResolverMock.Verify(
            r => r.ReadMediaBytesAsync(logoKey, It.IsAny<CancellationToken>()),
            Times.AtLeast(2));

        // Legacy/upgrade compatibility: renderer without IMediaContentResolver and store with null branding fields
        var legacyConfig = await settingsService.GetStoreConfigurationAsync();
        legacyConfig.Store.LogoMediaKey = null;
        legacyConfig.Store.TaxRegistrationNumber = null;
        legacyConfig.Store.DocumentFooterNotes = null;
        (await settingsService.SaveStoreConfigurationAsync(legacyConfig)).Success.ShouldBeTrue();

        var legacyRenderer = new PdfOrderDocumentRenderer(
            scopeProvider,
            pdfService,
            currencyService,
            templateService,
            options,
            storeSettingsService: settingsService);

        var legacyPdf = await legacyRenderer.RenderInvoicePdfAsync(invoice.Id);
        legacyPdf.ShouldNotBeNull();
        Encoding.ASCII.GetString(legacyPdf!.Content, 0, 8).ShouldStartWith("%PDF-");
    }

    [Fact]
    public async Task CustomerService_PersistsClearsAndPreservesLegacyPreferredCulture()
    {
        var customerService = _fixture.GetService<ICustomerService>();
        var addressService = _fixture.GetService<ICustomerAddressService>();

        var createResult = await customerService.CreateAsync(new CreateCustomerParameters
        {
            Email = "multilang@example.com",
            FirstName = "Claire",
            LastName = "Dubois",
            PreferredCulture = "fr-FR"
        });
        createResult.Success.ShouldBeTrue();
        var customer = createResult.ResultObject!;
        customer.PreferredCulture.ShouldBe("fr-FR");

        var page = await customerService.GetPagedAsync(new CustomerQueryParameters { Search = "multilang@example.com" });
        page.Items.Single().PreferredCulture.ShouldBe("fr-FR");

        // Update unrelated field without passing PreferredCulture -> must preserve existing value
        var preserveResult = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customer.Id,
            FirstName = "Claire-Marie"
        });
        preserveResult.Success.ShouldBeTrue();
        preserveResult.ResultObject!.PreferredCulture.ShouldBe("fr-FR");

        // Explicitly clear PreferredCulture -> null
        var clearResult = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customer.Id,
            ClearPreferredCulture = true
        });
        clearResult.Success.ShouldBeTrue();
        clearResult.ResultObject!.PreferredCulture.ShouldBeNull();

        // Legacy customer with null PreferredCulture updates cleanly
        var legacyUpdate = await customerService.UpdateAsync(new UpdateCustomerParameters
        {
            Id = customer.Id,
            LastName = "Martin"
        });
        legacyUpdate.Success.ShouldBeTrue();
        legacyUpdate.ResultObject!.PreferredCulture.ShouldBeNull();

        // Saved address CRUD roundtrip
        var createdAddr = await addressService.CreateAsync(customer.Id, new CreateCustomerAddressDto
        {
            Label = "Paris HQ",
            AddressType = AddressType.Both,
            IsDefault = true,
            Name = "Claire-Marie Martin",
            AddressOne = "10 Rue de Rivoli",
            TownCity = "Paris",
            PostalCode = "75004",
            Country = "France",
            CountryCode = "FR"
        });
        createdAddr.Success.ShouldBeTrue();

        var addresses = await addressService.GetByCustomerIdAsync(customer.Id);
        addresses.Count.ShouldBe(1);
        addresses[0].Label.ShouldBe("Paris HQ");

        var deleted = await addressService.DeleteAsync(customer.Id, createdAddr.ResultObject!.Id);
        deleted.ShouldBeTrue();
        (await addressService.GetByCustomerIdAsync(customer.Id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ProductService_QueryProductsSummary_FiltersByStatusAndSortsByPopularityAndDates()
    {
        var productService = _fixture.GetService<IProductService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Sort WH", "US");
        var shippingOption = dataBuilder.CreateShippingOption("Ground", warehouse, fixedCost: 5m);
        var customer = dataBuilder.CreateCustomer("shopper@example.com");

        var draftRoot = dataBuilder.CreateProductRoot("Alpha Draft Item");
        draftRoot.Status = ProductStatus.Draft;
        _ = dataBuilder.CreateProduct("Alpha Draft Item", draftRoot, price: 10m);

        var archivedRoot = dataBuilder.CreateProductRoot("Beta Archived Item");
        archivedRoot.Status = ProductStatus.Archived;
        _ = dataBuilder.CreateProduct("Beta Archived Item", archivedRoot, price: 20m);

        var bestSellerRoot = dataBuilder.CreateProductRoot("Gamma Bestseller");
        bestSellerRoot.Status = ProductStatus.Active;
        var bestVariantA = dataBuilder.CreateProduct("Gamma Bestseller - S", bestSellerRoot, price: 30m, isDefault: true);
        var bestVariantB = dataBuilder.CreateProduct("Gamma Bestseller - L", bestSellerRoot, price: 30m, isDefault: false);

        var lowSellerRoot = dataBuilder.CreateProductRoot("Delta Low Seller");
        lowSellerRoot.Status = ProductStatus.Active;
        var lowVariant = dataBuilder.CreateProduct("Delta Low Seller", lowSellerRoot, price: 40m);

        // Completed order sales: Gamma sells 8 units across 2 variants, Delta sells 1 unit
        var invoice = dataBuilder.CreateInvoice("shopper@example.com", total: 280m, customer: customer);
        var completedOrder = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.Completed);
        dataBuilder.CreateLineItem(completedOrder, product: bestVariantA, quantity: 3, amount: 30m);
        dataBuilder.CreateLineItem(completedOrder, product: bestVariantB, quantity: 5, amount: 30m);
        dataBuilder.CreateLineItem(completedOrder, product: lowVariant, quantity: 1, amount: 40m);
        await dataBuilder.SaveChangesAsync();

        // Status filtering + DTO labels
        var drafts = (await productService.QueryProductsSummary(new ProductQueryParameters
        {
            Status = ProductStatus.Draft
        })).Items.ToList();
        drafts.Count.ShouldBe(1);
        drafts[0].RootName.ShouldBe("Alpha Draft Item");
        drafts[0].Status.ShouldBe(ProductStatus.Draft);
        drafts[0].StatusLabel.ShouldBe("Draft");
        drafts[0].StatusCssClass.ShouldBe("badge-warning");

        var archived = (await productService.QueryProductsSummary(new ProductQueryParameters
        {
            Status = ProductStatus.Archived
        })).Items.ToList();
        archived.Count.ShouldBe(1);
        archived[0].StatusLabel.ShouldBe("Archived");
        archived[0].StatusCssClass.ShouldBe("badge-default");

        // Popularity sort across active products: Gamma (8 sold) > Delta (1 sold)
        var popular = (await productService.QueryProductsSummary(new ProductQueryParameters
        {
            Status = ProductStatus.Active,
            OrderBy = ProductOrderBy.Popularity
        })).Items.ToList();
        popular.Count.ShouldBe(2);
        popular[0].ProductRootId.ShouldBe(bestSellerRoot.Id);
        popular[0].StatusLabel.ShouldBe("Active");
        popular[0].StatusCssClass.ShouldBe("badge-positive");
        popular[1].ProductRootId.ShouldBe(lowSellerRoot.Id);

        // DateCreated & DateUpdated sorts execute cleanly
        var byCreated = (await productService.QueryProductsSummary(new ProductQueryParameters
        {
            OrderBy = ProductOrderBy.DateCreated
        })).Items.ToList();
        byCreated.Count.ShouldBe(4);

        var byUpdated = (await productService.QueryProductsSummary(new ProductQueryParameters
        {
            OrderBy = ProductOrderBy.DateUpdated
        })).Items.ToList();
        byUpdated.Count.ShouldBe(4);
    }

    [Fact]
    public async Task ProductFilterService_BatchUpdateProductRootFilters_PreservesUntouchedMixedPerVariantFilters()
    {
        var filterService = new ProductFilterService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ProductFilterGroupFactory(),
            new ProductFilterFactory(),
            new Mock<ILogger<ProductFilterService>>().Object);
        var dataBuilder = _fixture.CreateDataBuilder();

        var group = (await filterService.CreateFilterGroup("Attributes")).ResultObject!;
        var filterShared = (await filterService.CreateFilter(new CreateFilterParameters { FilterGroupId = group.Id, Name = "Shared" })).ResultObject!;
        var filterMixed = (await filterService.CreateFilter(new CreateFilterParameters { FilterGroupId = group.Id, Name = "VariantOnly" })).ResultObject!;
        var filterNew = (await filterService.CreateFilter(new CreateFilterParameters { FilterGroupId = group.Id, Name = "NewBatch" })).ResultObject!;

        var root = dataBuilder.CreateProductRoot("Multi-Variant Tee");
        var v1 = dataBuilder.CreateProduct("Multi-Variant Tee - S", root, price: 25m, isDefault: true);
        var v2 = dataBuilder.CreateProduct("Multi-Variant Tee - M", root, price: 25m, isDefault: false);
        var v3 = dataBuilder.CreateProduct("Multi-Variant Tee - L", root, price: 25m, isDefault: false);
        await dataBuilder.SaveChangesAsync();

        // Assign filterShared to all 3 variants, and filterMixed ONLY to v2
        (await filterService.AssignFiltersToProduct(v1.Id, [filterShared.Id])).Success.ShouldBeTrue();
        (await filterService.AssignFiltersToProduct(v2.Id, [filterShared.Id, filterMixed.Id])).Success.ShouldBeTrue();
        (await filterService.AssignFiltersToProduct(v3.Id, [filterShared.Id])).Success.ShouldBeTrue();

        var initialSummary = await filterService.GetProductRootFilterSummaryAsync(root.Id);
        initialSummary.ShouldNotBeNull();
        initialSummary!.TotalVariantCount.ShouldBe(3);
        initialSummary.FilterAssignments.Single(f => f.FilterId == filterShared.Id).AssignedVariantCount.ShouldBe(3);
        initialSummary.FilterAssignments.Single(f => f.FilterId == filterMixed.Id).AssignedVariantCount.ShouldBe(1);

        // Batch add filterNew and remove filterShared while leaving filterMixed untouched
        var batchResult = await filterService.BatchUpdateProductRootFiltersAsync(new BatchUpdateProductRootFiltersParameters
        {
            ProductRootId = root.Id,
            AddFilterIds = [filterNew.Id],
            RemoveFilterIds = [filterShared.Id]
        });

        batchResult.Success.ShouldBeTrue();

        var updatedSummary = await filterService.GetProductRootFilterSummaryAsync(root.Id);
        updatedSummary.ShouldNotBeNull();
        updatedSummary!.TotalVariantCount.ShouldBe(3);
        updatedSummary.FilterAssignments.Any(f => f.FilterId == filterShared.Id).ShouldBeFalse();
        updatedSummary.FilterAssignments.Single(f => f.FilterId == filterNew.Id).AssignedVariantCount.ShouldBe(3);
        // Untouched mixed filter MUST remain on v2 only!
        updatedSummary.FilterAssignments.Single(f => f.FilterId == filterMixed.Id).AssignedVariantCount.ShouldBe(1);

        var v1Filters = await filterService.GetFiltersForProduct(v1.Id);
        var v2Filters = await filterService.GetFiltersForProduct(v2.Id);
        var v3Filters = await filterService.GetFiltersForProduct(v3.Id);

        v1Filters.Select(f => f.Id).ShouldBe([filterNew.Id]);
        v2Filters.Select(f => f.Id).OrderBy(x => x).ShouldBe(new[] { filterMixed.Id, filterNew.Id }.OrderBy(x => x));
        v3Filters.Select(f => f.Id).ShouldBe([filterNew.Id]);
    }

    [Fact]
    public async Task DraftOrderService_CatalogBackedProductHydratesTaxGroupAndCalculatesTaxWithAddresses()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("UK Standard VAT", 20m);
        var root = dataBuilder.CreateProductRoot("Taxed Widget", taxGroup: taxGroup);
        var variant = dataBuilder.CreateProduct("Taxed Widget", root, price: 100m);
        variant.CostOfGoods = 45m;
        await dataBuilder.SaveChangesAsync();

        var createResult = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = "buyer@uk.example",
            BillingAddress = new AddressDto
            {
                Name = "UK Buyer",
                AddressOne = "10 Downing St",
                TownCity = "London",
                PostalCode = "SW1A 2AA",
                Country = "United Kingdom",
                CountryCode = "GB"
            },
            ShippingSameAsBilling = false,
            ShippingAddress = new AddressDto
            {
                Name = "UK Warehouse",
                AddressOne = "22 Depot Way",
                TownCity = "Manchester",
                PostalCode = "M1 1AE",
                Country = "United Kingdom",
                CountryCode = "GB"
            },
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    Sku = variant.Sku,
                    Name = "Taxed Widget",
                    Quantity = 2,
                    UnitPrice = 100m,
                    IsTaxable = true
                    // Intentionally omit TaxGroupId so DraftOrderService hydrates it from ProductRoot
                }
            ]
        });

        createResult.Success.ShouldBeTrue();
        var draft = createResult.ResultObject!;
        draft.SubTotal.ShouldBe(200m);
        draft.Tax.ShouldBe(40m); // 20% VAT hydrated from ProductRoot.TaxGroupId
        draft.Total.ShouldBe(240m);
        draft.ShippingSameAsBilling.ShouldBeFalse();
        draft.ShippingAddress.TownCity.ShouldBe("Manchester");

        var lineItem = draft.LineItems.Single();
        lineItem.TaxGroupId.ShouldBe(taxGroup.Id);
        lineItem.Cost.ShouldBe(45m);

        // Quote PDF also renders cleanly
        var quotePdf = await draftService.RenderQuotePdfAsync(draft.Id);
        quotePdf.ShouldNotBeNull();
        quotePdf!.ContentType.ShouldBe("application/pdf");
        Encoding.ASCII.GetString(quotePdf.Content, 0, 8).ShouldStartWith("%PDF-");
    }
}
