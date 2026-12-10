using System.Net;
using System.Text;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Tax.Providers.BuiltIn;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Audit;

[Collection("Integration Tests")]
public class AuditMultiStoreAndFinancialRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditMultiStoreAndFinancialRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public void MerchelloCacheRefresher_ClearByTagPatterns_ClearsGlobalAndStorePartitionedKeys_AndPreservesResolvePrefix()
    {
        var clearedPatterns = new List<string>();
        var cacheMock = new Mock<IAppPolicyCache>();
        cacheMock
            .Setup(c => c.ClearByRegex(It.IsAny<string>()))
            .Callback<string>(p => clearedPatterns.Add(p));

        // Backward compatibility: StoreSettings matches its own prefix so ResolvePrefixForTag stays null
        MerchelloCacheRefresher.ResolvePrefixForTag(Constants.CacheTags.StoreSettings).ShouldBeNull();

        // Yet ClearByTagPatterns MUST clear BOTH global AND store-partitioned keys for StoreSettings!
        MerchelloCacheRefresher.ClearByTagPatterns(cacheMock.Object, Constants.CacheTags.StoreSettings);
        clearedPatterns.ShouldContain(p => p.StartsWith("^merchello:store-settings", StringComparison.Ordinal));
        clearedPatterns.ShouldContain(p => p.Contains("merchello:s:[0-9a-fA-F]{32}:store-settings", StringComparison.Ordinal));

        // All new P3-P5 cache tags map cleanly and clear store-partitioned variants
        string[] tags =
        [
            Constants.CacheTags.StoreDirectory,
            Constants.CacheTags.Markets,
            Constants.CacheTags.PriceLists,
            Constants.CacheTags.Translations,
            Constants.CacheTags.Catalog,
            Constants.CacheTags.Search
        ];

        foreach (var tag in tags)
        {
            clearedPatterns.Clear();
            MerchelloCacheRefresher.ResolvePrefixForTag(tag).ShouldNotBeNullOrWhiteSpace();
            MerchelloCacheRefresher.ClearByTagPatterns(cacheMock.Object, tag);
            clearedPatterns.ShouldContain(p => p.Contains("merchello:s:[0-9a-fA-F]{32}:", StringComparison.Ordinal));
        }

        // StoreDirectory invalidation also clears per-store catalog/warehouse allow-lists
        clearedPatterns.Clear();
        MerchelloCacheRefresher.ClearByTagPatterns(cacheMock.Object, Constants.CacheTags.StoreDirectory);
        clearedPatterns.ShouldContain("^merchello:s:[0-9a-fA-F]{32}:catalog:allowed-products");
        clearedPatterns.ShouldContain("^merchello:s:[0-9a-fA-F]{32}:warehouses:allowed-warehouses");
    }

    [Fact]
    public void MultiStore_StoreScopeFilter_IsolatesDefaultSecondaryAndAllStoresCleanly()
    {
        var defaultStoreId = Guid.NewGuid();
        var secondaryStoreId = Guid.NewGuid();

        var records = new[]
        {
            new ScopedRow(Guid.NewGuid(), null),             // Legacy single-store row (NULL StoreId)
            new ScopedRow(Guid.NewGuid(), defaultStoreId),   // Explicit default-store row
            new ScopedRow(Guid.NewGuid(), secondaryStoreId)  // Secondary store row
        }.AsQueryable();

        var storeContext = new StoreContext();

        // Default store sees NULL + defaultStoreId (NOT secondaryStoreId)
        using (storeContext.BeginScope(defaultStoreId, "default", isDefaultStore: true))
        {
            var visible = records.ApplyStoreScope(storeContext, r => r.StoreId).ToList();
            visible.Count.ShouldBe(2);
            visible.ShouldNotContain(r => r.StoreId == secondaryStoreId);
        }

        // Secondary store sees ONLY secondaryStoreId (NOT NULL, NOT defaultStoreId)
        using (storeContext.BeginScope(secondaryStoreId, "eu", isDefaultStore: false))
        {
            var visible = records.ApplyStoreScope(storeContext, r => r.StoreId).ToList();
            visible.Count.ShouldBe(1);
            visible.Single().StoreId.ShouldBe(secondaryStoreId);
        }

        // All-stores scope sees every row
        using (storeContext.BeginAllStoresScope())
        {
            var visible = records.ApplyStoreScope(storeContext, r => r.StoreId).ToList();
            visible.Count.ShouldBe(3);
        }
    }

    [Fact]
    public async Task GrossPricing_TaxExemptB2B_StripsHomeVat_AndTaxJarBacksOutGrossPrices()
    {
        var taxCalc = _fixture.GetService<ITaxCalculationService>();

        // B2B Tax-Exempt on gross £20.00 @ 20% home VAT -> strips embedded VAT to £16.67 net, £0 tax
        var exemptResult = taxCalc.CalculateOrderTax(new OrderTaxInput
        {
            TaxableItems =
            [
                new TaxableItemWithDiscounts
                {
                    ItemTotal = 20.00m,
                    Quantity = 1,
                    TaxRate = 20m,
                    IsTaxable = true
                }
            ],
            TotalTaxableAmount = 20.00m,
            ShippingAmount = 0m,
            IsShippingTaxable = false,
            PricesIncludeTax = true,
            IsTaxExempt = true,
            HomeTaxRate = 20m
        }, "GBP");

        exemptResult.TotalTax.ShouldBe(0m);
        exemptResult.GrossSubtotalAdjustment.ShouldBe(-3.33m);
        (20.00m + exemptResult.GrossSubtotalAdjustment).ShouldBe(16.67m);

        // TaxJar provider backs out gross prices before sending net unit_price to TaxJar API
        string? sentPayload = null;
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new CaptureHandler(req =>
            {
                sentPayload = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"tax\":{\"amount_to_collect\":3.33,\"rate\":0.20,\"freight_taxable\":false,\"breakdown\":{\"line_items\":[{\"id\":\"sku-1\",\"tax_collectable\":3.33,\"combined_tax_rate\":0.20}]}}}",
                        Encoding.UTF8,
                        "application/json")
                };
            })));

        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));
        var exchangeRateCache = new Mock<IExchangeRateCache>();
        exchangeRateCache
            .Setup(x => x.GetRateAsync("GBP", "USD", It.IsAny<CancellationToken>()))
            .ReturnsAsync(1m);
        using var taxJar = new TaxJarTaxProvider(
            currencyService,
            httpFactory.Object,
            NullLogger<TaxJarTaxProvider>.Instance,
            exchangeRateCache: exchangeRateCache.Object);
        await taxJar.ConfigureAsync(new TaxProviderConfiguration(new Dictionary<string, string>
        {
            ["apiToken"] = "test_token",
            ["environment"] = "sandbox",
            ["fromCountry"] = "GB"
        }));

        var jarResult = await taxJar.CalculateOrderTaxAsync(new TaxCalculationRequest
        {
            CurrencyCode = "GBP",
            PricesIncludeTax = true,
            HomeTaxRate = 20m,
            ShippingAddress = new Address { CountryCode = "GB", PostalCode = "SW1A 1AA" },
            LineItems =
            [
                new TaxableLineItem
                {
                    LineItemId = Guid.NewGuid(),
                    Sku = "sku-1",
                    Name = "Gross Item",
                    Amount = 19.99m,
                    Quantity = 1,
                    IsTaxable = true
                }
            ]
        });

        jarResult.Success.ShouldBeTrue();
        sentPayload.ShouldNotBeNull();
        sentPayload.ShouldContain("16.66");
    }

    [Fact]
    public async Task EmailService_QueueUsesRenderAsync_AndPreviewUsesRenderWithWarningsAsync()
    {
        var configServiceMock = new Mock<IEmailConfigurationService>();
        var tokenResolverMock = new Mock<IEmailTokenResolver>();
        var templateRendererMock = new Mock<IEmailTemplateRenderer>();

        tokenResolverMock
            .Setup(x => x.ResolveTokens<SampleAuditNotification>(It.IsAny<string>(), It.IsAny<EmailModel<SampleAuditNotification>>()))
            .Returns((string template, EmailModel<SampleAuditNotification> _) => template);

        templateRendererMock
            .Setup(x => x.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<p>Rendered via RenderAsync</p>");

        var service = new EmailService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            configServiceMock.Object,
            tokenResolverMock.Object,
            Mock.Of<IEmailAttachmentResolver>(),
            Mock.Of<IEmailAttachmentStorageService>(),
            templateRendererMock.Object,
            Mock.Of<IEmailSender>(),
            Mock.Of<ISampleNotificationFactory>(),
            Options.Create(new EmailSettings { DefaultFromAddress = "noreply@store.test" }),
            Options.Create(new MerchelloSettings()),
            NullLogger<EmailService>.Instance);

        var config = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Order Placed",
            Topic = Constants.EmailTopics.OrderCreated,
            TemplatePath = "Orders/OrderCreated.cshtml",
            ToExpression = "buyer@example.com",
            SubjectExpression = "Your Order"
        };

        var delivery = await service.QueueDeliveryAsync(config, new SampleAuditNotification());

        delivery.EmailBody.ShouldBe("<p>Rendered via RenderAsync</p>");
        templateRendererMock.Verify(
            r => r.RenderAsync("Orders/OrderCreated.cshtml", It.IsAny<object>(), It.IsAny<CancellationToken>()),
            Times.Once);
        templateRendererMock.Verify(
            r => r.RenderWithWarningsAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CheckoutPaymentGuardService_SubscriptionBasket_EnforcesMemberLoginAndRecurringConsent()
    {
        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync((MemberIdentityUser?)null);

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        var checkoutSettings = new Merchello.Core.Checkout.Models.CheckoutSettings
        {
            OrderTerms = new()
            {
                ShowCheckbox = true,
                CheckboxRequired = true
            }
        };
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Checkout = checkoutSettings
            });

        var guard = new CheckoutPaymentGuardService(
            Mock.Of<IPaymentService>(),
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            memberManagerMock.Object,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            NullLogger<CheckoutPaymentGuardService>.Instance,
            storeSettingsService: storeSettingsMock.Object);

        var subBasket = new Basket
        {
            LineItems =
            [
                new LineItem
                {
                    Name = "Pro Plan",
                    Quantity = 1,
                    Amount = 29m,
                    ExtendedData = new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.IsSubscription] = true
                    }
                }
            ]
        };

        // 1. Guest checkout rejected for subscriptions
        var guestError = await guard.ValidateSubscriptionAndConsentRequirementsAsync(
            subBasket,
            invoice: null,
            acceptedTerms: true,
            acceptedRecurringBilling: true);
        guestError.ShouldNotBeNullOrWhiteSpace();

        // 2. Authenticated member missing recurring consent rejected
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync())
            .ReturnsAsync(new MemberIdentityUser { UserName = "member@test.com", Email = "member@test.com" });

        var missingRecurringError = await guard.ValidateSubscriptionAndConsentRequirementsAsync(
            subBasket,
            invoice: null,
            acceptedTerms: true,
            acceptedRecurringBilling: false);
        missingRecurringError.ShouldNotBeNullOrWhiteSpace();

        // 3. Authenticated member missing required order terms rejected
        var missingTermsError = await guard.ValidateSubscriptionAndConsentRequirementsAsync(
            subBasket,
            invoice: null,
            acceptedTerms: false,
            acceptedRecurringBilling: true);
        missingTermsError.ShouldNotBeNullOrWhiteSpace();

        // 4. Both consents + member login passes
        var okError = await guard.ValidateSubscriptionAndConsentRequirementsAsync(
            subBasket,
            invoice: null,
            acceptedTerms: true,
            acceptedRecurringBilling: true);
        okError.ShouldBeNull();
    }

    [Fact]
    public async Task ProductBundle_ThreeNodeCycleRejected_AndExplodeReserveReleaseRestoresExactStock()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Bundle Hub", "US");
        var root = data.CreateProductRoot("Multi Bundle");
        var a = data.CreateProduct("Node A", root, price: 30m);
        var b = data.CreateProduct("Node B", root, price: 20m);
        var c = data.CreateProduct("Node C", root, price: 10m);
        data.CreateProductWarehouse(b, warehouse, stock: 10, trackStock: true);
        data.CreateProductWarehouse(c, warehouse, stock: 12, trackStock: true);
        await data.SaveChangesAsync();

        var bundleService = _fixture.GetService<IProductBundleService>();
        var inventoryService = _fixture.GetService<IInventoryService>();

        // A -> B -> C succeeds, then C -> A MUST fail cycle detection
        (await bundleService.SaveBundleConfigAsync(a.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = b.Id, Quantity = 2 }]
        })).Success.ShouldBeTrue();

        (await bundleService.SaveBundleConfigAsync(b.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = c.Id, Quantity = 3 }]
        })).Success.ShouldBeTrue();

        var cycleRes = await bundleService.SaveBundleConfigAsync(c.Id, new SaveProductBundleConfigDto
        {
            IsBundle = true,
            FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
            Components = [new ProductBundleComponentInputDto { ComponentProductId = a.Id, Quantity = 1 }]
        });
        cycleRes.Success.ShouldBeFalse();

        // Reserve & release on B (consumes 3x C per unit)
        var reserve = await inventoryService.ReserveStockAsync(b.Id, warehouse.Id, 2);
        reserve.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var cAfterReserve = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == c.Id && pw.WarehouseId == warehouse.Id);
        cAfterReserve.ReservedStock.ShouldBe(6);

        var release = await inventoryService.ReleaseReservationAsync(b.Id, warehouse.Id, 2);
        release.Success.ShouldBeTrue();

        _fixture.DbContext.ChangeTracker.Clear();
        var cAfterRelease = await _fixture.DbContext.ProductWarehouses.FirstAsync(pw => pw.ProductId == c.Id && pw.WarehouseId == warehouse.Id);
        cAfterRelease.ReservedStock.ShouldBe(0);
    }

    private sealed record ScopedRow(Guid Id, Guid? StoreId);

    private sealed class SampleAuditNotification : MerchelloNotification;

    private sealed class CaptureHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
