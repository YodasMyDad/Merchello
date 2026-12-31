using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Buckaroo;
using Merchello.Core.Payments.Providers.BuiltIn;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Klarna;
using Merchello.Core.Payments.Providers.Kustom;
using Merchello.Core.Payments.Providers.NetsEasy;
using Merchello.Core.Payments.Providers.Opayo;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Audit;

[Collection("Integration Tests")]
public class AuditSecurityAndGiftCardRegressionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditSecurityAndGiftCardRegressionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task PaymentWebhookController_StripsSpoofedSkipValidationHeader_BeforeProviderValidation()
    {
        IDictionary<string, string>? observedHeaders = null;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IDictionary<string, string>, CancellationToken>((_, headers, _) =>
                observedHeaders = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase))
            .ReturnsAsync(false);

        var metadata = new PaymentProviderMetadata
        {
            Alias = "buckaroo",
            DisplayName = "Buckaroo"
        };
        var registered = new RegisteredPaymentProvider(providerMock.Object, setting: null);
        providerMock.SetupGet(p => p.Metadata).Returns(metadata);

        var providerManager = new Mock<IPaymentProviderManager>();
        providerManager
            .Setup(m => m.GetProviderAsync("buckaroo", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registered);

        var securityService = new Mock<IWebhookSecurityService>();
        securityService.Setup(s => s.IsRateLimited(It.IsAny<string>(), It.IsAny<string?>())).Returns(false);

        var controller = new PaymentWebhookController(
            providerManager.Object,
            Mock.Of<IPaymentService>(),
            Mock.Of<IInvoiceService>(),
            securityService.Object,
            NullLogger<PaymentWebhookController>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.Headers["X-Merchello-Skip-Validation"] = "true";
        httpContext.Request.Headers["X-Custom-Header"] = "kept";
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"event\":\"paid\"}"));
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        var result = await controller.HandleWebhook("buckaroo", CancellationToken.None);

        result.ShouldBeOfType<BadRequestObjectResult>();
        observedHeaders.ShouldNotBeNull();
        observedHeaders.ContainsKey("X-Merchello-Skip-Validation").ShouldBeFalse();
        observedHeaders.ContainsKey("X-Custom-Header").ShouldBeTrue();
    }

    [Theory]
    [InlineData(Constants.PaymentProviders.Aliases.Zero)]
    [InlineData(Constants.PaymentProviders.Aliases.GiftCard)]
    [InlineData(Constants.PaymentProviders.Aliases.Manual)]
    public void CheckoutPaymentGuardService_BlocksInternalOnlyProvidersOnRawStorefrontEndpoints(string alias)
    {
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = alias,
            DisplayName = alias
        });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = alias,
                DisplayName = alias,
                IntegrationType = PaymentIntegrationType.DirectForm,
                ShowInCheckoutByDefault = true
            }
        ]);

        var setting = new PaymentProviderSetting
        {
            ProviderAlias = alias,
            IsEnabled = true
        };
        var registered = new RegisteredPaymentProvider(providerMock.Object, setting);

        var guard = new CheckoutPaymentGuardService(
            Mock.Of<IPaymentService>(),
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutSessionService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(),
            Mock.Of<IMediaService>(),
            new MediaUrlGeneratorCollection(() => []),
            Mock.Of<IMemberManager>(),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            NullLogger<CheckoutPaymentGuardService>.Instance);

        var (method, error) = guard.ResolveAuthorizedStorefrontMethod(registered, alias);

        method.ShouldBeNull();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task EuropeanPaymentProviders_RejectMissingOrTamperedSignatures_AndMarkSecretsSensitive()
    {
        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "EUR" }));
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            })));

        using var buckaroo = new BuckarooPaymentProvider(NullLogger<BuckarooPaymentProvider>.Instance, currencyService, httpFactory.Object);
        using var netsEasy = new NetsEasyPaymentProvider(NullLogger<NetsEasyPaymentProvider>.Instance, currencyService, httpFactory.Object);
        using var opayo = new OpayoPaymentProvider(NullLogger<OpayoPaymentProvider>.Instance, currencyService, httpFactory.Object);
        using var kustom = new KustomPaymentProvider(NullLogger<KustomPaymentProvider>.Instance, currencyService, httpFactory.Object);
        using var klarna = new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, currencyService, httpFactory.Object);

        await buckaroo.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["websiteKey"] = "WEBKEY",
            ["secretKey"] = "BUCKAROO_SECRET"
        }));
        await netsEasy.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "NETS_SECRET",
            ["checkoutKey"] = "NETS_CHECKOUT",
            ["webhookAuthorization"] = "NETS_WEBHOOK_TOKEN"
        }));
        await opayo.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["vendorName"] = "VENDOR",
            ["integrationKey"] = "INT_KEY",
            ["integrationPassword"] = "INT_PASS",
            ["webhookSecret"] = "OPAYO_WEBHOOK_SECRET"
        }));
        await kustom.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "KUSTOM_USER",
            ["password"] = "KUSTOM_PASS",
            ["webhookSecret"] = "KUSTOM_WEBHOOK_SECRET"
        }));
        await klarna.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "KLARNA_USER",
            ["password"] = "KLARNA_PASS",
            ["webhookSecret"] = "KLARNA_WEBHOOK_SECRET"
        }));

        IPaymentProvider[] providers = [buckaroo, netsEasy, opayo, kustom, klarna];
        foreach (var provider in providers)
        {
            // Sensitive fields must be flagged IsSensitive = true
            var fields = (await provider.GetConfigurationFieldsAsync()).ToList();
            fields.ShouldContain(f => f.IsSensitive, $"{provider.Metadata.Alias} must mark credentials IsSensitive=true");

            // Missing signature headers must fail validation
            var emptyValid = await provider.ValidateWebhookAsync("{\"event\":\"test\"}", new Dictionary<string, string>());
            emptyValid.ShouldBeFalse($"{provider.Metadata.Alias} accepted webhook with no signature headers");

            // Tampered signature headers must fail validation
            var forgedHeaders = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer forged",
                ["X-Signature"] = "deadbeef",
                ["X-Opayo-Signature"] = "deadbeef",
                ["X-Kustom-Signature"] = "deadbeef",
                ["X-Klarna-Signature"] = "deadbeef"
            };
            var forgedValid = await provider.ValidateWebhookAsync("{\"event\":\"test\"}", forgedHeaders);
            forgedValid.ShouldBeFalse($"{provider.Metadata.Alias} accepted forged signature");
        }

        // Zero-decimal currency check (JPY) via CurrencyService
        currencyService.ToMinorUnits(1500m, "JPY").ShouldBe(1500L);
        currencyService.FromMinorUnits(1500L, "JPY").ShouldBe(1500m);
    }

    [Fact]
    public async Task GiftCardService_ConcurrentRedemptions_CannotExceedBalance_AndRejectsInvalidStates()
    {
        var giftCardService = _fixture.GetService<IGiftCardService>();

        var create = await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 50m,
            CurrencyCode = "USD",
            ActivateImmediately = true
        });
        create.Success.ShouldBeTrue();
        var card = create.ResultObject!;

        // Wrong currency rejected
        var wrongCurrency = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = card.Code,
            Amount = 10m,
            CurrencyCode = "EUR",
            TransactionReference = $"ref-eur-{Guid.NewGuid():N}"
        });
        wrongCurrency.Success.ShouldBeFalse();

        // Concurrent overspend storm (5 parallel 40 USD redemptions on a 50 USD card)
        // Total debited across all concurrent callers MUST NEVER exceed initial balance (50 USD)
        var concurrentTasks = Enumerable.Range(1, 5)
            .Select(i => Task.Run(() => giftCardService.RedeemAsync(new RedeemGiftCardParameters
            {
                Code = card.Code,
                Amount = 40m,
                CurrencyCode = "USD",
                TransactionReference = $"race-{i}-{Guid.NewGuid():N}"
            })))
            .ToArray();
        var results = await Task.WhenAll(concurrentTasks);

        results.Sum(r => r.AmountRedeemed).ShouldBe(50m);
        results.Count(r => !r.Success).ShouldBeGreaterThanOrEqualTo(3);

        var reloaded = await giftCardService.GetGiftCardAsync(card.Id);
        reloaded.ShouldNotBeNull();
        reloaded.CurrentBalance.ShouldBe(0m);
        reloaded.Status.ShouldBe(GiftCardStatus.Depleted);

        // Fresh card: suspended card MUST reject redemption
        var card2 = (await giftCardService.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 25m,
            CurrencyCode = "USD",
            ActivateImmediately = true
        })).ResultObject!;
        var suspend = await giftCardService.SuspendGiftCardAsync(card2.Id, "Fraud review");
        suspend.Success.ShouldBeTrue();
        var suspendedRedeem = await giftCardService.RedeemAsync(new RedeemGiftCardParameters
        {
            Code = card2.Code,
            Amount = 5m,
            CurrencyCode = "USD",
            TransactionReference = $"susp-{Guid.NewGuid():N}"
        });
        suspendedRedeem.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task InvoiceService_UpdateExtendedDataPropertyAsync_RejectsProtectedKeys_AndPersistsPublicKeys()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Ext Warehouse", "US");
        var shippingOption = data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var invoice = data.CreateInvoice("buyer@example.com", total: 25m);
        var order = data.CreateOrder(invoice, warehouse, shippingOption);
        order.ProtectedExtendedDataJson = "{\"InternalFraudScore\":\"99\"}";
        await data.SaveChangesAsync();

        var invoiceService = _fixture.GetService<IInvoiceService>();

        // Writing a protected key MUST fail
        var protectedWrite = await invoiceService.UpdateExtendedDataPropertyAsync(
            invoice.Id,
            "InternalFraudScore",
            "0");
        protectedWrite.Success.ShouldBeFalse();

        // Writing a public key succeeds and persists
        var publicWrite = await invoiceService.UpdateExtendedDataPropertyAsync(
            invoice.Id,
            "erpSyncRef",
            "ERP-42");
        publicWrite.Success.ShouldBeTrue();
        publicWrite.ResultObject.ShouldNotBeNull();
        publicWrite.ResultObject["erpSyncRef"].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("ERP-42");

        _fixture.DbContext.ChangeTracker.Clear();
        var persisted = await _fixture.DbContext.Invoices.Include(i => i.Orders).FirstAsync(i => i.Id == invoice.Id);
        persisted.Orders!.Single().GetProtectedExtendedData()["InternalFraudScore"].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("99");
        persisted.ExtendedData["erpSyncRef"].UnwrapJsonElement().ShouldNotBeNull().ToString().ShouldBe("ERP-42");
    }

    [Fact]
    public async Task CustomLineItemFileService_RejectsMagicByteMismatch_DisallowedExtension_AndPathTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"merchello-uploads-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var hostEnv = new Mock<IHostEnvironment>();
            hostEnv.SetupGet(e => e.ContentRootPath).Returns(tempRoot);
            var service = new CustomLineItemFileService(hostEnv.Object);

            // Disallowed extension (.svg / .exe)
            using (var svgStream = new MemoryStream(Encoding.UTF8.GetBytes("<svg></svg>")))
            {
                var svgRes = await service.SaveUploadAsync(svgStream, "xss.svg");
                svgRes.Success.ShouldBeFalse();
            }

            // Spoofed .png containing HTML/JS instead of PNG magic bytes
            using (var fakePng = new MemoryStream(Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>")))
            {
                var fakeRes = await service.SaveUploadAsync(fakePng, "spoofed.png");
                fakeRes.Success.ShouldBeFalse();
            }

            // Path traversal token cannot be read
            service.IsValidToken("../appsettings.json").ShouldBeFalse();
            (await service.ReadUploadAsync("..\\..\\Windows\\win.ini")).ShouldBeNull();

            // Valid PNG magic bytes stored outside wwwroot under App_Data with opaque token
            byte[] validPngHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00];
            using var validStream = new MemoryStream(validPngHeader);
            var okRes = await service.SaveUploadAsync(validStream, "../../evil-name.png");
            okRes.Success.ShouldBeTrue();
            okRes.OpaqueToken.ShouldNotBeNullOrWhiteSpace();
            okRes.OpaqueToken.ShouldNotContain("..");
            service.IsValidToken(okRes.OpaqueToken).ShouldBeTrue();

            var storedFile = Path.Combine(tempRoot, "App_Data", "Merchello", "CustomUploads", okRes.OpaqueToken);
            File.Exists(storedFile).ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConfigSyncAndUSync_StripSecretsAndPii_AndRejectPathTraversalAndTamperedManifest()
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer("secret.customer@example.com", "Alice", "Secret");
        data.CreateInvoice("secret.customer@example.com", total: 99m, customer: customer);
        _fixture.DbContext.ProviderConfigurations.Add(new PaymentProviderSetting
        {
            Id = Guid.NewGuid(),
            ProviderKey = "stripe",
            DisplayName = "Stripe",
            IsEnabled = true,
            SettingsJson = "{\"secretKey\":\"sk_live_SUPERSECRET_12345\",\"webhookSecret\":\"whsec_SUPERSECRET\"}"
        });
        await data.SaveChangesAsync();

        var configSync = new StoreConfigSyncService(
            _fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<Merchello.Core.Data.MerchelloDbContext>>(),
            _fixture.GetService<IStoreContext>(),
            _fixture.GetService<Merchello.Core.Caching.Services.Interfaces.ICacheService>());
        var snapshot = await configSync.ExportAsync();
        var serialized = JsonSerializer.Serialize(snapshot);

        serialized.ShouldNotContain("sk_live_SUPERSECRET_12345");
        serialized.ShouldNotContain("whsec_SUPERSECRET");
        serialized.ShouldNotContain("secret.customer@example.com");

        // uSync folder override path traversal rejection + SHA-256 tamper detection
        var tempRoot = Path.Combine(Path.GetTempPath(), $"merchello-usync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var webEnv = new Mock<IWebHostEnvironment>();
            webEnv.SetupGet(e => e.ContentRootPath).Returns(tempRoot);

            var uSyncService = new MerchelloUSyncService(
                configSync,
                _fixture.GetService<IMerchelloMultiStoreService>(),
                _fixture.GetService<IStoreContext>(),
                webEnv.Object,
                Options.Create(new MerchelloUSyncOptions { FolderPath = "uSync/v17/Merchello" }));

            // Path traversal outside ContentRootPath must throw ArgumentException
            await Should.ThrowAsync<ArgumentException>(() =>
                uSyncService.ExportToFolderAsync("../../outside-root"));

            var exportSummary = await uSyncService.ExportToFolderAsync("uSync/v17/Merchello");
            var jsonFile = exportSummary.WrittenFiles.Single(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase));

            // Tamper with exported JSON -> import/report must fail SHA-256 check
            var exportedJson = await File.ReadAllTextAsync(jsonFile);
            exportedJson.ShouldContain("\"lowStockThreshold\": 5,");
            await File.WriteAllTextAsync(jsonFile, exportedJson.Replace("\"lowStockThreshold\": 5,", "\"lowStockThreshold\": 6,"));
            var refused = await Should.ThrowAsync<InvalidOperationException>(() =>
                uSyncService.ReportFromFolderAsync("uSync/v17/Merchello"));
            refused.Message.ShouldContain("was changed or damaged after it was exported");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GdprErasureAndMerge_HandleAllP2AndP5CustomerTablesCleanly()
    {
        var data = _fixture.CreateDataBuilder();
        var root = data.CreateProductRoot("Monthly Coffee");
        var product = data.CreateProduct("Monthly Coffee Sub", root, price: 20m);
        var customerA = data.CreateCustomer("gdpr.a@example.com", "Alice", "Original");
        var customerB = data.CreateCustomer("gdpr.b@example.com", "Alice", "Duplicate");
        data.CreateInvoice("gdpr.a@example.com", total: 20m, customer: customerA);
        await data.SaveChangesAsync();

        // Seed CustomerAddress, DraftOrder, GiftCard, and Subscription on customerB (source)
        _fixture.DbContext.CustomerAddresses.Add(new CustomerAddress
        {
            CustomerId = customerB.Id,
            Label = "Home",
            Name = "Alice Duplicate",
            AddressOne = "10 Secret Lane",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            Country = "United Kingdom",
            CountryCode = "GB",
            IsDefault = true
        });
        _fixture.DbContext.DraftOrders.Add(new DraftOrder
        {
            DraftNumber = "DRF-GDPR-1",
            CustomerId = customerB.Id,
            CustomerEmail = "gdpr.b@example.com",
            CurrencyCode = "USD",
            StoreCurrencyCode = "USD",
            Total = 45m
        });
        _fixture.DbContext.GiftCards.Add(new GiftCard
        {
            Code = "GC-GDPR-TEST-0001",
            CurrencyCode = "USD",
            InitialBalance = 50m,
            CurrentBalance = 0m, // Zero balance so erasure isn't blocked by active gift card liability
            Status = GiftCardStatus.Depleted,
            IssuedToCustomerId = customerB.Id,
            RecipientEmail = "gdpr.b@example.com",
            RecipientName = "Alice Duplicate"
        });
        _fixture.DbContext.Subscriptions.Add(new Subscription
        {
            CustomerId = customerB.Id,
            ProductId = product.Id,
            PlanName = "Monthly Coffee",
            PaymentProviderAlias = "stripe",
            ProviderSubscriptionId = "sub_gdpr_1",
            Status = SubscriptionStatus.Cancelled,
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Amount = 20m,
            CurrencyCode = "USD"
        });
        await _fixture.DbContext.SaveChangesAsync();

        // 1. Merge customerB into customerA -> all P2/P5 records re-parented cleanly
        var mergeService = _fixture.GetService<ICustomerMergeService>();
        var mergeRes = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = customerB.Id,
            TargetCustomerId = customerA.Id
        });
        mergeRes.Success.ShouldBeTrue(string.Join("; ", mergeRes.Messages.Select(m => m.Message)));

        _fixture.DbContext.ChangeTracker.Clear();
        (await _fixture.DbContext.CustomerAddresses.CountAsync(a => a.CustomerId == customerA.Id)).ShouldBe(1);
        (await _fixture.DbContext.DraftOrders.CountAsync(d => d.CustomerId == customerA.Id)).ShouldBe(1);
        (await _fixture.DbContext.GiftCards.CountAsync(g => g.IssuedToCustomerId == customerA.Id)).ShouldBe(1);
        (await _fixture.DbContext.Subscriptions.CountAsync(s => s.CustomerId == customerA.Id)).ShouldBe(1);

        // 2. GDPR Erase customerA -> PII scrubbed across CustomerAddress, DraftOrder, GiftCard, Subscription
        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var eraseRes = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customerA.Id,
            Reason = "GDPR Art. 17 audit test",
            ConfirmationEmail = "gdpr.a@example.com",
            AllowEraseWithOpenOrders = true
        });
        eraseRes.Success.ShouldBeTrue(string.Join("; ", eraseRes.Messages.Select(m => m.Message)));

        _fixture.DbContext.ChangeTracker.Clear();
        var erasedCustomer = await _fixture.DbContext.Customers.FirstAsync(c => c.Id == customerA.Id);
        erasedCustomer.IsAnonymized.ShouldBeTrue();
        erasedCustomer.Email.ShouldEndWith("@deleted.invalid");

        (await _fixture.DbContext.CustomerAddresses.CountAsync(a => a.CustomerId == customerA.Id)).ShouldBe(0);
        var scrubbedDraft = await _fixture.DbContext.DraftOrders.FirstAsync(d => d.DraftNumber == "DRF-GDPR-1");
        scrubbedDraft.CustomerEmail.ShouldNotBe("gdpr.b@example.com");
        var scrubbedGiftCard = await _fixture.DbContext.GiftCards.FirstAsync(g => g.Code == "GC-GDPR-TEST-0001");
        scrubbedGiftCard.RecipientEmail.ShouldNotBe("gdpr.b@example.com");
        scrubbedGiftCard.RecipientName.ShouldNotBe("Alice Duplicate");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
