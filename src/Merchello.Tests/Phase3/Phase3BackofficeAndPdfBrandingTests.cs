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
using Merchello.Core.Data.Extensions;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services.Models;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Shouldly;
using Umbraco.Cms.Core.IO;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Services;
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

    private IMerchelloStoreSettingsService CreateRealStoreSettingsService(MerchelloSettings? initialSettings = null)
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
            MonitorOf(initialSettings ?? new MerchelloSettings()),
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
        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        var filterService = new ProductFilterService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new ProductFilterGroupFactory(),
            new ProductFilterFactory(),
            new Mock<ILogger<ProductFilterService>>().Object,
            notificationPublisherMock.Object);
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

        notificationPublisherMock.Verify(
            p => p.PublishAsync(
                It.Is<ProductSavedNotification>(n => n.Product.Id == root.Id),
                CancellationToken.None),
            Times.AtLeastOnce);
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

    [Fact]
    public async Task DraftOrderService_UpdateAsync_RecalculatesTaxOnTaxExemptDestinationAndTaxableChanges()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var taxService = _fixture.GetService<ITaxService>();
        var dataBuilder = _fixture.CreateDataBuilder();
        var taxGroup = dataBuilder.CreateTaxGroup("Regional VAT/Sales", 20m);
        var root = dataBuilder.CreateProductRoot("Regional Widget", taxGroup: taxGroup);
        var variant = dataBuilder.CreateProduct("Regional Widget", root, price: 100m);
        await dataBuilder.SaveChangesAsync();

        (await taxService.CreateTaxGroupRate(taxGroup.Id, "GB", null, 20m)).Success.ShouldBeTrue();
        (await taxService.CreateTaxGroupRate(taxGroup.Id, "US", "CA", 8.25m)).Success.ShouldBeTrue();
        (await taxService.CreateTaxGroupRate(taxGroup.Id, "US", "OR", 0m)).Success.ShouldBeTrue();

        static AddressDto MakeAddress(string countryCode, string country, string? regionCode = null, string? countyState = null) =>
            new()
            {
                Name = "Buyer",
                AddressOne = "100 Main St",
                TownCity = "City",
                CountyState = countyState,
                RegionCode = regionCode,
                PostalCode = "10001",
                Country = country,
                CountryCode = countryCode
            };

        // 1. Create as TaxExempt = true -> Tax is 0
        var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = "b2b@example.com",
            TaxExempt = true,
            BillingAddress = MakeAddress("GB", "United Kingdom"),
            ShippingSameAsBilling = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    Sku = variant.Sku,
                    Name = "Regional Widget",
                    Quantity = 2,
                    UnitPrice = 100m,
                    IsTaxable = true
                }
            ]
        });
        createRes.Success.ShouldBeTrue();
        var draft = createRes.ResultObject!;
        draft.Tax.ShouldBe(0m);
        draft.Total.ShouldBe(200m);

        // 2. Toggle TaxExempt true -> false while passing stale TaxRate = 0m -> must recalculate GB 20%
        var unexemptRes = await draftService.UpdateAsync(draft.Id, new CreateDraftOrderDto
        {
            CustomerEmail = "b2b@example.com",
            TaxExempt = false,
            BillingAddress = MakeAddress("GB", "United Kingdom"),
            ShippingSameAsBilling = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    Sku = variant.Sku,
                    Name = "Regional Widget",
                    Quantity = 2,
                    UnitPrice = 100m,
                    IsTaxable = true,
                    TaxRate = 0m // Stale rate from previous TaxExempt state
                }
            ]
        });
        unexemptRes.Success.ShouldBeTrue();
        unexemptRes.ResultObject!.Tax.ShouldBe(40m);
        unexemptRes.ResultObject.Total.ShouldBe(240m);

        // 3. Change destination GB -> US/CA while passing stale TaxRate = 20m -> must recalculate 8.25%
        var caRes = await draftService.UpdateAsync(draft.Id, new CreateDraftOrderDto
        {
            CustomerEmail = "b2b@example.com",
            TaxExempt = false,
            BillingAddress = MakeAddress("US", "United States", "CA", "California"),
            ShippingSameAsBilling = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    Sku = variant.Sku,
                    Name = "Regional Widget",
                    Quantity = 2,
                    UnitPrice = 100m,
                    IsTaxable = true,
                    TaxRate = 20m // Stale GB rate
                }
            ]
        });
        caRes.Success.ShouldBeTrue();
        caRes.ResultObject!.Tax.ShouldBe(16.50m);
        caRes.ResultObject.Total.ShouldBe(216.50m);

        // 4. Change destination US/CA -> US/OR (0%) while passing stale TaxRate = 8.25m -> must recalculate 0%
        var orRes = await draftService.UpdateAsync(draft.Id, new CreateDraftOrderDto
        {
            CustomerEmail = "b2b@example.com",
            TaxExempt = false,
            BillingAddress = MakeAddress("US", "United States", "OR", "Oregon"),
            ShippingSameAsBilling = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    Sku = variant.Sku,
                    Name = "Regional Widget",
                    Quantity = 2,
                    UnitPrice = 100m,
                    IsTaxable = true,
                    TaxRate = 8.25m
                }
            ]
        });
        orRes.Success.ShouldBeTrue();
        orRes.ResultObject!.Tax.ShouldBe(0m);

        // 5. Toggle IsTaxable false -> true back in US/CA (omitting TaxGroupId) -> re-hydrates & calculates 8.25%
        var nontaxableRes = await draftService.UpdateAsync(draft.Id, new CreateDraftOrderDto
        {
            CustomerEmail = "b2b@example.com",
            BillingAddress = MakeAddress("US", "United States", "CA", "California"),
            ShippingSameAsBilling = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    Sku = variant.Sku,
                    Name = "Regional Widget",
                    Quantity = 2,
                    UnitPrice = 100m,
                    IsTaxable = false
                }
            ]
        });
        nontaxableRes.Success.ShouldBeTrue();
        nontaxableRes.ResultObject!.Tax.ShouldBe(0m);

        var reTaxableRes = await draftService.UpdateAsync(draft.Id, new CreateDraftOrderDto
        {
            CustomerEmail = "b2b@example.com",
            BillingAddress = MakeAddress("US", "United States", "CA", "California"),
            ShippingSameAsBilling = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    Sku = variant.Sku,
                    Name = "Regional Widget",
                    Quantity = 2,
                    UnitPrice = 100m,
                    IsTaxable = true
                }
            ]
        });
        reTaxableRes.Success.ShouldBeTrue();
        reTaxableRes.ResultObject!.Tax.ShouldBe(16.50m);

        // 6. Explicit manual override honors merchant's explicit rate
        var manualOverrideRes = await draftService.UpdateAsync(draft.Id, new CreateDraftOrderDto
        {
            CustomerEmail = "b2b@example.com",
            BillingAddress = MakeAddress("US", "United States", "CA", "California"),
            ShippingSameAsBilling = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    Sku = variant.Sku,
                    Name = "Regional Widget",
                    Quantity = 2,
                    UnitPrice = 100m,
                    IsTaxable = true,
                    TaxRate = 12.5m,
                    IsManualTaxRateOverride = true
                }
            ]
        });
        manualOverrideRes.Success.ShouldBeTrue();
        manualOverrideRes.ResultObject!.Tax.ShouldBe(25m);
    }

    [Fact]
    public async Task DraftOrderService_ReserveInventory_AutoResolvesWarehouseEnforcesStockAndRejectsCustomOnly()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var dataBuilder = _fixture.CreateDataBuilder();

        var warehouse = dataBuilder.CreateWarehouse("Primary Fulfillment", "GB");
        var root = dataBuilder.CreateProductRoot("Tracked Mug");
        var variant = dataBuilder.CreateProduct("Tracked Mug", root, price: 15m);
        dataBuilder.AddWarehouseToProductRoot(root, warehouse, priorityOrder: 1);
        dataBuilder.CreateProductWarehouse(variant, warehouse, stock: 5, trackStock: true, reservedStock: 0);
        await dataBuilder.SaveChangesAsync();

        async Task<int> GetReservedStockAsync()
        {
            using var scope = scopeProvider.CreateScope();
            var reserved = await scope.ExecuteWithContextAsync(async db =>
                await db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => pw.ProductId == variant.Id && pw.WarehouseId == warehouse.Id)
                    .Select(pw => pw.ReservedStock)
                    .SingleAsync());
            scope.Complete();
            return reserved;
        }

        // 1. Custom-only draft with ReserveInventory = true fails cleanly without saving
        var customHoldResult = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = "custom@example.com",
            ReserveInventory = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    Name = "Bespoke Consultation",
                    Quantity = 1,
                    UnitPrice = 200m
                }
            ]
        });
        customHoldResult.Success.ShouldBeFalse();

        // 2. Catalog item without explicit WarehouseId auto-resolves warehouse and reserves 3 units
        var createRes = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = "hold@example.com",
            ReserveInventory = true,
            ReserveInventoryMinutes = 60,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    Sku = variant.Sku,
                    Name = "Tracked Mug",
                    Quantity = 3,
                    UnitPrice = 15m
                    // WarehouseId intentionally omitted -> auto-resolved from product warehouse priority
                }
            ]
        });
        createRes.Success.ShouldBeTrue();
        var draft = createRes.ResultObject!;
        draft.ReserveInventory.ShouldBeTrue();
        draft.ReserveInventoryUntilUtc.ShouldNotBeNull();
        draft.LineItems.Single().WarehouseId.ShouldBe(warehouse.Id);
        (await GetReservedStockAsync()).ShouldBe(3);

        // 3. Updating to exceed available stock (10 > 5) fails cleanly AND restores the prior 3-unit hold
        var overReserveRes = await draftService.UpdateAsync(draft.Id, new CreateDraftOrderDto
        {
            CustomerEmail = "hold@example.com",
            ReserveInventory = true,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = variant.Id,
                    Sku = variant.Sku,
                    Name = "Tracked Mug",
                    Quantity = 10,
                    UnitPrice = 15m
                }
            ]
        });
        overReserveRes.Success.ShouldBeFalse();
        (await GetReservedStockAsync()).ShouldBe(3);

        // 4. Cancelling the draft releases the 3-unit hold
        var cancelRes = await draftService.CancelAsync(draft.Id);
        cancelRes.Success.ShouldBeTrue();
        (await GetReservedStockAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task CustomerAddressService_ClearsStaleRegionOnCountryChangeClearsOptionalFieldsAndBlocksAnonymized()
    {
        var customerService = _fixture.GetService<ICustomerService>();
        var addressService = _fixture.GetService<ICustomerAddressService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        var customer = (await customerService.CreateAsync(new CreateCustomerParameters
        {
            Email = "address-audit@example.com",
            FirstName = "Jordan",
            LastName = "Lee"
        })).ResultObject!;

        var created = await addressService.CreateAsync(customer.Id, new CreateCustomerAddressDto
        {
            Label = "US Office",
            AddressType = AddressType.Shipping,
            Name = "Jordan Lee",
            Company = "Acme Inc",
            AddressOne = "350 5th Ave",
            AddressTwo = "Suite 400",
            TownCity = "New York",
            CountyState = "New York",
            RegionCode = "NY",
            PostalCode = "10118",
            Country = "United States",
            CountryCode = "US",
            Phone = "+1-555-0100"
        });
        created.Success.ShouldBeTrue();
        var addressId = created.ResultObject!.Id;

        // Switching country US -> GB without sending region fields MUST clear stale NY/New York
        var movedToUk = await addressService.UpdateAsync(customer.Id, addressId, new UpdateCustomerAddressDto
        {
            AddressOne = "10 Downing St",
            TownCity = "London",
            PostalCode = "SW1A 2AA",
            Country = "United Kingdom",
            CountryCode = "GB"
        });
        movedToUk.Success.ShouldBeTrue();
        movedToUk.ResultObject!.CountryCode.ShouldBe("GB");
        movedToUk.ResultObject.CountyState.ShouldBeNull();
        movedToUk.ResultObject.RegionCode.ShouldBeNull();

        // Explicit empty strings clear optional fields while keeping country
        var clearedOptionals = await addressService.UpdateAsync(customer.Id, addressId, new UpdateCustomerAddressDto
        {
            Label = "",
            Company = "",
            AddressTwo = "",
            Phone = ""
        });
        clearedOptionals.Success.ShouldBeTrue();
        clearedOptionals.ResultObject!.Label.ShouldBe("");
        clearedOptionals.ResultObject.Company.ShouldBe("");
        clearedOptionals.ResultObject.AddressTwo.ShouldBe("");
        clearedOptionals.ResultObject.Phone.ShouldBe("");

        // Anonymized customer cannot create, update, or delete addresses
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var entity = await db.Customers.SingleAsync(c => c.Id == customer.Id);
                entity.IsAnonymized = true;
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var blockedCreate = await addressService.CreateAsync(customer.Id, new CreateCustomerAddressDto
        {
            Name = "Blocked",
            AddressOne = "1 Road",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            Country = "United Kingdom",
            CountryCode = "GB"
        });
        blockedCreate.Success.ShouldBeFalse();
        blockedCreate.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("anonymized", StringComparison.OrdinalIgnoreCase));

        var blockedUpdate = await addressService.UpdateAsync(customer.Id, addressId, new UpdateCustomerAddressDto { TownCity = "Oxford" });
        blockedUpdate.Success.ShouldBeFalse();
        blockedUpdate.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("anonymized", StringComparison.OrdinalIgnoreCase));

        var blockedDelete = await addressService.DeleteAsync(customer.Id, addressId);
        blockedDelete.ShouldBeFalse();
    }

    [Fact]
    public async Task ProductService_PopularitySort_IsolatesStoresAndExcludesCancelledAndDeletedInvoices()
    {
        var productService = _fixture.GetService<IProductService>();
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var dataBuilder = _fixture.CreateDataBuilder();

        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;
        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU Store",
            StoreKey = "eu-store",
            StoreCurrencyCode = "EUR",
            DefaultShippingCountry = "DE"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;

        var warehouse = dataBuilder.CreateWarehouse("Global WH", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var customer = dataBuilder.CreateCustomer("multi-store@example.com");

        var storeAHeroRoot = dataBuilder.CreateProductRoot("Store A Bestseller");
        storeAHeroRoot.Status = ProductStatus.Active;
        var storeAHero = dataBuilder.CreateProduct("Store A Bestseller", storeAHeroRoot, price: 25m);

        var storeBHeroRoot = dataBuilder.CreateProductRoot("Store B Bestseller");
        storeBHeroRoot.Status = ProductStatus.Active;
        var storeBHero = dataBuilder.CreateProduct("Store B Bestseller", storeBHeroRoot, price: 30m);

        // Store A valid completed sale: 50 units of Store A Bestseller
        var invA = dataBuilder.CreateInvoice("multi-store@example.com", total: 1250m, customer: customer);
        invA.StoreId = defaultStore.Id;
        var orderA = dataBuilder.CreateOrder(invA, warehouse, shippingOption, OrderStatus.Completed);
        orderA.StoreId = defaultStore.Id;
        dataBuilder.CreateLineItem(orderA, product: storeAHero, quantity: 50, amount: 25m);

        // Store A CANCELLED invoice (100 units) & SOFT-DELETED invoice (200 units) on Store B Bestseller -> MUST be ignored!
        var cancelledInv = dataBuilder.CreateInvoice("multi-store@example.com", total: 3000m, customer: customer);
        cancelledInv.StoreId = defaultStore.Id;
        cancelledInv.IsCancelled = true;
        var cancelledOrder = dataBuilder.CreateOrder(cancelledInv, warehouse, shippingOption, OrderStatus.Completed);
        cancelledOrder.StoreId = defaultStore.Id;
        dataBuilder.CreateLineItem(cancelledOrder, product: storeBHero, quantity: 100, amount: 30m);

        var deletedInv = dataBuilder.CreateInvoice("multi-store@example.com", total: 6000m, customer: customer);
        deletedInv.StoreId = defaultStore.Id;
        deletedInv.IsDeleted = true;
        var deletedOrder = dataBuilder.CreateOrder(deletedInv, warehouse, shippingOption, OrderStatus.Completed);
        deletedOrder.StoreId = defaultStore.Id;
        dataBuilder.CreateLineItem(deletedOrder, product: storeBHero, quantity: 200, amount: 30m);

        // Store B valid completed sale: 2 units of Store B Bestseller
        var invB = dataBuilder.CreateInvoice("multi-store@example.com", total: 60m, customer: customer);
        invB.StoreId = storeB.Id;
        var orderB = dataBuilder.CreateOrder(invB, warehouse, shippingOption, OrderStatus.Completed);
        orderB.StoreId = storeB.Id;
        dataBuilder.CreateLineItem(orderB, product: storeBHero, quantity: 2, amount: 30m);

        await dataBuilder.SaveChangesAsync();

        // Store A scope: Store A Bestseller ranks #1 (cancelled/deleted Store B sales ignored)
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            var storeAResults = (await productService.QueryProductsSummary(new ProductQueryParameters
            {
                Status = ProductStatus.Active,
                OrderBy = ProductOrderBy.Popularity
            })).Items.ToList();

            storeAResults.Count.ShouldBe(2);
            storeAResults[0].ProductRootId.ShouldBe(storeAHeroRoot.Id);
            storeAResults[1].ProductRootId.ShouldBe(storeBHeroRoot.Id);
        }

        // Store B scope: Store B Bestseller ranks #1 (Store A's 50 units MUST NOT bleed into Store B)
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var storeBResults = (await productService.QueryProductsSummary(new ProductQueryParameters
            {
                Status = ProductStatus.Active,
                OrderBy = ProductOrderBy.Popularity
            })).Items.ToList();

            storeBResults.Count.ShouldBe(2);
            storeBResults[0].ProductRootId.ShouldBe(storeBHeroRoot.Id);
            storeBResults[1].ProductRootId.ShouldBe(storeAHeroRoot.Id);
        }
    }

    [Fact]
    public async Task PdfOrderDocumentRenderer_AuthorizedStampAndMultiPagePaginationWithTallFooter()
    {
        var settingsService = CreateRealStoreSettingsService();
        var realPdfService = new PdfService();
        var capturingPdf = new CapturingPdfService(realPdfService);
        var currencyService = _fixture.GetService<ICurrencyService>();
        var templateService = _fixture.GetService<IDocumentTemplateService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var options = _fixture.GetService<IOptions<MerchelloSettings>>();

        var config = await settingsService.GetStoreConfigurationAsync();
        config.Store.Name = "Very Long Enterprise Commerce International Holdings Limited";
        config.Store.Address = "100 Enterprise Parkway, Floor 42, Financial District, London, EC2N 4AY, United Kingdom";
        config.Store.TaxRegistrationNumber = "VAT-GB-999-888-777-ENTERPRISE";
        config.Store.DocumentFooterNotes = string.Join(
            "\n",
            "Line 1: Bank Name - Merchello Corporate Bank PLC",
            "Line 2: Account Number - 12345678 / Sort Code 01-02-03",
            "Line 3: IBAN - GB29NWBK60161331926819 / SWIFT - NWBKGB2L",
            "Line 4: Payment terms strictly Net 30 days from invoice date.",
            "Line 5: Registered in England & Wales No. 01234567.",
            "Line 6: Late payments incur statutory interest under UK law.",
            "Line 7: Overflow line trimmed gracefully with ellipsis.");
        (await settingsService.SaveStoreConfigurationAsync(config)).Success.ShouldBeTrue();

        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main WH", "GB");
        var shippingOption = dataBuilder.CreateShippingOption("Courier", warehouse, fixedCost: 15m);
        var customer = dataBuilder.CreateCustomer("paginate@example.com", "Sam", "Taylor");
        var invoice = dataBuilder.CreateInvoice("paginate@example.com", total: 4015m, customer: customer);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        for (var i = 1; i <= 40; i++)
        {
            dataBuilder.CreateLineItem(order, name: $"Enterprise Hardware Component #{i:D2}", quantity: 1, amount: 100m);
        }

        await dataBuilder.SaveChangesAsync();

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails
            {
                Status = InvoicePaymentStatus.Authorized,
                StatusDisplay = "Authorized",
                TotalAuthorized = 4015m,
                BalanceDue = 4015m
            });

        var renderer = new PdfOrderDocumentRenderer(
            scopeProvider,
            capturingPdf,
            currencyService,
            templateService,
            options,
            storeSettingsService: settingsService,
            paymentService: paymentServiceMock.Object);

        var invoiceDoc = await renderer.RenderInvoicePdfAsync(invoice.Id);
        invoiceDoc.ShouldNotBeNull();
        capturingPdf.LastHeaderBranding.ShouldNotBeNull();
        capturingPdf.LastHeaderBranding!.StatusStamp.ShouldNotBeNull();
        capturingPdf.LastHeaderBranding.StatusStamp!.Label.ShouldBe("AUTHORIZED");
        capturingPdf.LastHeaderBranding.StatusStamp.Tone.ShouldBe(PdfStatusStampTone.Warning);

        using var ms = new MemoryStream(invoiceDoc!.Content);
        using var parsed = PdfReader.Open(ms, PdfDocumentOpenMode.Import);
        parsed.PageCount.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task DraftOrderService_RenderQuotePdfAsync_PaginatesAndHandlesEmptyBillingNameWithFullDetails()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();

        var lineItems = Enumerable.Range(1, 35)
            .Select(i => new CreateDraftOrderLineItemDto
            {
                Sku = $"QUOTE-{i:D3}",
                Name = $"Custom Configured Assembly #{i:D2}",
                Quantity = 1,
                UnitPrice = 25m,
                IsTaxable = false
            })
            .ToList();

        var created = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerEmail = "procurement@acme.example",
            PurchaseOrder = "PO-2026-8841",
            TaxExempt = true,
            Notes = "Please reference PO-2026-8841 on all dispatch notes.\nDelivery window: Mon-Fri 08:00-16:00.",
            BillingAddress = new AddressDto
            {
                Name = "", // Intentionally empty -> should fall back to CustomerEmail / "Customer"
                Company = "Acme Procurement Ltd",
                AddressOne = "1 Finance Square",
                TownCity = "London",
                PostalCode = "EC1A 1BB",
                Country = "United Kingdom",
                CountryCode = "GB"
            },
            ShippingSameAsBilling = false,
            ShippingAddress = new AddressDto
            {
                Name = "Receiving Dock B",
                AddressOne = "99 Industrial Estate",
                TownCity = "Leeds",
                PostalCode = "LS1 4AA",
                Country = "United Kingdom",
                CountryCode = "GB"
            },
            LineItems = lineItems
        });
        created.Success.ShouldBeTrue();

        var quotePdf = await draftService.RenderQuotePdfAsync(created.ResultObject!.Id);
        quotePdf.ShouldNotBeNull();
        quotePdf!.ContentType.ShouldBe("application/pdf");

        using var ms = new MemoryStream(quotePdf.Content);
        using var parsed = PdfReader.Open(ms, PdfDocumentOpenMode.Import);
        parsed.PageCount.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task UmbracoMediaContentResolver_ReturnsNullForTrashedMedia()
    {
        var mediaKey = Guid.NewGuid();
        var trashedMediaMock = new Mock<IMedia>();
        trashedMediaMock.SetupGet(m => m.Trashed).Returns(true);

        var mediaServiceMock = new Mock<IMediaService>();
        mediaServiceMock.Setup(s => s.GetById(mediaKey)).Returns(trashedMediaMock.Object);

        var resolver = new UmbracoMediaContentResolver(
            mediaServiceMock.Object,
            new MediaUrlGeneratorCollection(() => []),
            null!,
            new Mock<ILogger<UmbracoMediaContentResolver>>().Object);

        var bytes = await resolver.ReadMediaBytesAsync(mediaKey);
        bytes.ShouldBeNull();
    }

    [Fact]
    public void PdfService_LogsWarningWhenLogoBytesCannotBeDecoded()
    {
        var loggerMock = new Mock<ILogger<PdfService>>();
        var pdfService = new PdfService(loggerMock.Object);
        using var doc = pdfService.CreateDocument("Invalid Logo Test");
        var (page, graphics) = pdfService.AddPage(doc);

        var svgBytes = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>");
        var headerBottom = pdfService.DrawHeader(
            graphics,
            page,
            "INVOICE",
            "Merchello Test Store",
            "1 Test Way",
            new PdfHeaderBranding(LogoBytes: svgBytes, TaxRegistrationNumber: "GB123"));

        headerBottom.ShouldBeGreaterThan(pdfService.Margins.Top);
        loggerMock.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => (v != null && (v.ToString() ?? string.Empty).Contains("PNG", StringComparison.OrdinalIgnoreCase))),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task StoreSettings_CreateDefaultStore_PreservesAppsettingsPdfBrandingFields()
    {
        var logoKey = Guid.NewGuid();
        var initial = new MerchelloSettings
        {
            Store = new StoreSettings
            {
                Name = "Seeded Branded Store",
                LogoMediaKey = logoKey,
                TaxRegistrationNumber = "DE 123 456 789",
                DocumentFooterNotes = "Seeded footer note"
            }
        };

        var settingsService = CreateRealStoreSettingsService(initial);
        var runtime = await settingsService.GetRuntimeSettingsAsync();

        runtime.Merchello.Store.LogoMediaKey.ShouldBe(logoKey);
        runtime.Merchello.Store.TaxRegistrationNumber.ShouldBe("DE 123 456 789");
        runtime.Merchello.Store.DocumentFooterNotes.ShouldBe("Seeded footer note");
    }

    private sealed class CapturingPdfService(IPdfService inner) : IPdfService
    {
        public PdfHeaderBranding? LastHeaderBranding { get; private set; }

        public PdfFonts Fonts => inner.Fonts;
        public PdfMargins Margins => inner.Margins;

        public PdfDocument CreateDocument(string title, PdfPageSize pageSize = PdfPageSize.A4) =>
            inner.CreateDocument(title, pageSize);

        public (PdfPage Page, XGraphics Graphics) AddPage(PdfDocument document) =>
            inner.AddPage(document);

        public (PdfPage Page, XGraphics Graphics) AddPage(PdfDocument document, PdfPageSize pageSize) =>
            inner.AddPage(document, pageSize);

        public double DrawHeader(XGraphics graphics, PdfPage page, string title, string companyName, string? companyAddress = null) =>
            inner.DrawHeader(graphics, page, title, companyName, companyAddress);

        public double DrawHeader(XGraphics graphics, PdfPage page, string title, string companyName, string? companyAddress, PdfHeaderBranding? branding)
        {
            LastHeaderBranding = branding;
            return inner.DrawHeader(graphics, page, title, companyName, companyAddress, branding);
        }

        public void DrawFooter(XGraphics graphics, PdfPage page, int pageNumber, int totalPages, DateTime generatedDate) =>
            inner.DrawFooter(graphics, page, pageNumber, totalPages, generatedDate);

        public void DrawFooter(XGraphics graphics, PdfPage page, int pageNumber, int totalPages, DateTime generatedDate, string? footerNotes) =>
            inner.DrawFooter(graphics, page, pageNumber, totalPages, generatedDate, footerNotes);

        public double MeasureFooterHeight(XGraphics graphics, PdfPage page, string? footerNotes = null) =>
            inner.MeasureFooterHeight(graphics, page, footerNotes);

        public double DrawTable(XGraphics graphics, double startY, IReadOnlyList<PdfTableColumn> columns, IReadOnlyList<string[]> rows, double leftMargin = 40) =>
            inner.DrawTable(graphics, startY, columns, rows, leftMargin);

        public double DrawTable(XGraphics graphics, double startY, IReadOnlyList<PdfTableColumn> columns, IReadOnlyList<string[]> rows, double leftMargin, string? accentColorHex) =>
            inner.DrawTable(graphics, startY, columns, rows, leftMargin, accentColorHex);

        public (PdfPage Page, XGraphics Graphics, double NextY) DrawPaginatedTable(
            PdfDocument document,
            PdfPage page,
            XGraphics graphics,
            double startY,
            IReadOnlyList<PdfTableColumn> columns,
            IReadOnlyList<string[]> rows,
            double leftMargin,
            string? accentColorHex,
            double footerReservedHeight,
            Func<PdfPage, XGraphics, double> drawContinuationHeader,
            Action<PdfPage>? onPageAdded = null) =>
            inner.DrawPaginatedTable(
                document,
                page,
                graphics,
                startY,
                columns,
                rows,
                leftMargin,
                accentColorHex,
                footerReservedHeight,
                drawContinuationHeader,
                onPageAdded);

        public double MeasureWrappedTextHeight(XGraphics graphics, string text, double maxWidth, XFont? font = null, double lineHeight = 14.0) =>
            inner.MeasureWrappedTextHeight(graphics, text, maxWidth, font, lineHeight);

        public double DrawWrappedText(XGraphics graphics, string text, double x, double startY, double maxWidth, XFont? font = null, XBrush? brush = null, double lineHeight = 14.0) =>
            inner.DrawWrappedText(graphics, text, x, startY, maxWidth, font, brush, lineHeight);

        public void DrawText(XGraphics graphics, string text, double x, double y, XFont? font = null, XBrush? brush = null) =>
            inner.DrawText(graphics, text, x, y, font, brush);

        public void DrawLine(XGraphics graphics, double y, double leftMargin, double rightMargin, PdfPage page, double thickness = 0.5) =>
            inner.DrawLine(graphics, y, leftMargin, rightMargin, page, thickness);

        public byte[] SaveToBytes(PdfDocument document) =>
            inner.SaveToBytes(document);
    }
}
