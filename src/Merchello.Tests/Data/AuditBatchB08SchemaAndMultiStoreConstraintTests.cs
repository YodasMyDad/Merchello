using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Helpers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Data;

[Collection("Integration Tests")]
public class AuditBatchB08SchemaAndMultiStoreConstraintTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB08SchemaAndMultiStoreConstraintTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public void S05_02_PaymentIdempotencyKeyHelper_NormalizesOversizedCompositeKeyDeterministically()
    {
        var shortKey = "idem-short-123";
        PaymentIdempotencyKeyHelper.Normalize(shortKey).ShouldBe(shortKey);

        var oversizedKey = $"ucp:{Guid.NewGuid():N}:https://agent.example.com/profiles/very-long-agent-profile-identifier:{new string('k', 120)}";
        oversizedKey.Length.ShouldBeGreaterThan(128);

        var normalized1 = PaymentIdempotencyKeyHelper.Normalize(oversizedKey);
        var normalized2 = PaymentIdempotencyKeyHelper.Normalize(oversizedKey);

        normalized1.ShouldNotBeNull();
        normalized1.ShouldBe(normalized2);
        normalized1.Length.ShouldBeLessThanOrEqualTo(PaymentIdempotencyKeyHelper.MaxNormalizedLength);
        normalized1.ShouldStartWith("sha256:");
    }

    [Fact]
    public async Task S05_02_PaymentService_RecordPaymentAndManualPayment_NormalizeOversizedIdempotencyKey()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentService = _fixture.GetService<IPaymentService>();
        var oversizedKey = $"ucp:{Guid.NewGuid():N}:https://agent.example.com/profile/{new string('a', 150)}";
        var expectedNormalized = PaymentIdempotencyKeyHelper.Normalize(oversizedKey);

        var first = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "tx_b08_001",
            IdempotencyKey = oversizedKey,
            Amount = 50m
        });

        first.Success.ShouldBeTrue();
        first.ResultObject.ShouldNotBeNull();
        first.ResultObject.IdempotencyKey.ShouldBe(expectedNormalized);
        first.ResultObject.IdempotencyKey!.Length.ShouldBeLessThanOrEqualTo(128);

        // Retry with the exact same oversized key replays the existing payment idempotently
        var replay = await paymentService.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "tx_b08_002",
            IdempotencyKey = oversizedKey,
            Amount = 50m
        });

        replay.Success.ShouldBeTrue();
        replay.ResultObject.ShouldNotBeNull();
        replay.ResultObject.Id.ShouldBe(first.ResultObject.Id);

        // Manual payment also normalizes oversized keys and replays idempotently
        var manualKey = $"manual:{Guid.NewGuid():N}:{new string('m', 160)}";
        var manual1 = await paymentService.RecordManualPaymentAsync(new RecordManualPaymentParameters
        {
            InvoiceId = invoice.Id,
            Amount = 25m,
            PaymentMethod = "Bank Transfer",
            IdempotencyKey = manualKey
        });

        manual1.Success.ShouldBeTrue();
        manual1.ResultObject.ShouldNotBeNull();
        manual1.ResultObject.IdempotencyKey.ShouldBe(PaymentIdempotencyKeyHelper.Normalize(manualKey));

        var manual2 = await paymentService.RecordManualPaymentAsync(new RecordManualPaymentParameters
        {
            InvoiceId = invoice.Id,
            Amount = 25m,
            PaymentMethod = "Bank Transfer",
            IdempotencyKey = manualKey
        });

        manual2.Success.ShouldBeTrue();
        manual2.ResultObject!.Id.ShouldBe(manual1.ResultObject.Id);
    }

    [Fact]
    public void XB_07_CheckoutValidator_EnforcesAddressMaxLengthsMatchingDatabaseSchema()
    {
        var validator = new CheckoutValidator(Options.Create(new CheckoutSettings()));

        var oversizedAddress = new AddressDto
        {
            Name = new string('N', 201),
            Company = new string('C', 201),
            AddressOne = new string('A', 501),
            AddressTwo = new string('B', 501),
            TownCity = new string('T', 201),
            PostalCode = new string('P', 21),
            CountryCode = "GB",
            CountyState = new string('S', 201),
            RegionCode = new string('R', 21),
            Phone = new string('9', 51)
        };

        var errors = validator.ValidateAddressRequest(new SaveAddressesRequestDto
        {
            Email = "buyer@example.com",
            BillingAddress = oversizedAddress,
            ShippingSameAsBilling = true
        });

        errors.ShouldContainKey("billing.name");
        errors.ShouldContainKey("billing.company");
        errors.ShouldContainKey("billing.addressOne");
        errors.ShouldContainKey("billing.addressTwo");
        errors.ShouldContainKey("billing.townCity");
        errors.ShouldContainKey("billing.postalCode");
        errors.ShouldContainKey("billing.countyState");
        errors.ShouldContainKey("billing.regionCode");
        errors.ShouldContainKey("billing.phone");

        // RegionCode up to 20 chars now passes (widened from 10 to 20 to match CustomerAddressDbMapping)
        var validAddress = new AddressDto
        {
            Name = "Jane Doe",
            AddressOne = "123 High Street",
            TownCity = "London",
            PostalCode = "SW1A 1AA",
            CountryCode = "GB",
            CountyState = "Greater London",
            RegionCode = "GB-ENG-LONDON15",
            Phone = "+44 20 7946 0958"
        };

        var validErrors = validator.ValidateAddressRequest(new SaveAddressesRequestDto
        {
            Email = "buyer@example.com",
            BillingAddress = validAddress,
            ShippingSameAsBilling = true
        });
        validErrors.ShouldBeEmpty();
    }

    [Fact]
    public void XB_07_LineItemFactory_ClampsOversizedAddonSkuToDatabaseMaxLength()
    {
        var factory = new LineItemFactory(_fixture.GetService<ICurrencyService>());
        var productRoot = new ProductRoot { Id = Guid.NewGuid(), RootName = "Widget" };
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Sku = new string('P', 180),
            ProductRoot = productRoot
        };
        var option = new ProductOption { Id = Guid.NewGuid(), Name = "Engraving" };
        var optionValue = new ProductOptionValue
        {
            Id = Guid.NewGuid(),
            Name = "Custom Gold",
            SkuSuffix = new string('S', 80),
            PriceAdjustment = 10m
        };

        var lineItem = factory.CreateAddonForBasket(
            product,
            option,
            optionValue,
            product.Sku,
            parentLineItemId: Guid.NewGuid(),
            quantity: 1);

        lineItem.Sku.ShouldNotBeNull();
        lineItem.Sku.Length.ShouldBe(200);
    }

    [Fact]
    public async Task XB_07_SchemaHardening_EnforcesShipmentProviderUniqueAndRowVersionAndGiftCardIssuanceUnique()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse();
        var shippingOption = dataBuilder.CreateShippingOption(warehouse: warehouse);
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        var order = dataBuilder.CreateOrder(invoice, warehouse, shippingOption);
        await dataBuilder.SaveChangesAsync();

        var shipment1 = new Shipment
        {
            OrderId = order.Id,
            WarehouseId = warehouse.Id,
            ProviderShipmentId = "shipbob-12345"
        };
        _fixture.DbContext.Shipments.Add(shipment1);
        await _fixture.DbContext.SaveChangesAsync();

        // UpdateConcurrencyTokens populates RowVersion on save and rotates it on update
        shipment1.RowVersion.ShouldNotBeNull();
        shipment1.RowVersion.Length.ShouldBe(16);
        var initialVersion = shipment1.RowVersion.ToArray();

        shipment1.TrackingNumber = "TRK-001";
        await _fixture.DbContext.SaveChangesAsync();
        shipment1.RowVersion.ShouldNotBe(initialVersion);

        // Duplicate (OrderId, ProviderShipmentId) violates the filtered unique index
        _fixture.DbContext.Shipments.Add(new Shipment
        {
            OrderId = order.Id,
            WarehouseId = warehouse.Id,
            ProviderShipmentId = "shipbob-12345"
        });
        await Should.ThrowAsync<DbUpdateException>(() => _fixture.DbContext.SaveChangesAsync());
        _fixture.DbContext.ChangeTracker.Clear();

        // GiftCard unique (SourceInvoiceId, SourceLineItemId, IssuanceIndex) blocks duplicate issuance
        var sourceLineItemId = Guid.NewGuid();
        _fixture.DbContext.GiftCards.Add(new GiftCard
        {
            Code = "GC-B08-001",
            CurrencyCode = "USD",
            InitialBalance = 50m,
            CurrentBalance = 50m,
            SourceInvoiceId = invoice.Id,
            SourceLineItemId = sourceLineItemId,
            IssuanceIndex = 0
        });
        await _fixture.DbContext.SaveChangesAsync();

        _fixture.DbContext.GiftCards.Add(new GiftCard
        {
            Code = "GC-B08-002",
            CurrencyCode = "USD",
            InitialBalance = 50m,
            CurrentBalance = 50m,
            SourceInvoiceId = invoice.Id,
            SourceLineItemId = sourceLineItemId,
            IssuanceIndex = 0
        });
        await Should.ThrowAsync<DbUpdateException>(() => _fixture.DbContext.SaveChangesAsync());
        _fixture.DbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task S05_05_SavedPaymentMethod_IsolatesByProviderStoreScope_AndSurfacesRemoteRevocationFailureToGdpr()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var customer = dataBuilder.CreateCustomer(email: "vault-b08@example.com");
        var defaultStore = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "default",
            DisplayName = "Default Store",
            IsDefault = true,
            IsActive = true
        };
        var storeB = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "store-b",
            DisplayName = "Store B",
            IsDefault = false,
            IsActive = true
        };

        var invoiceStoreA = dataBuilder.CreateInvoice(total: 100m, customer: customer);
        invoiceStoreA.StoreId = defaultStore.Id;
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = new StoreContext();
        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(storeB);
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(defaultStore.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(defaultStore);
        multiStoreMock.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(defaultStore);

        var globalProviderMock = new Mock<IPaymentProvider>();
        globalProviderMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe Global",
            SupportsVaultedPayments = true
        });
        var globalSetting = new PaymentProviderSetting
        {
            ProviderAlias = "stripe",
            StoreId = null,
            IsEnabled = true,
            IsVaultingEnabled = true
        };

        var storeBProviderMock = new Mock<IPaymentProvider>();
        storeBProviderMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe Store B",
            SupportsVaultedPayments = true
        });
        storeBProviderMock.Setup(p => p.ConfirmVaultSetupAsync(It.IsAny<VaultConfirmRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = "pm_store_b_001",
                ProviderCustomerId = "cus_store_b_001",
                MethodType = SavedPaymentMethodType.Card,
                CardBrand = "visa",
                Last4 = "4242",
                DisplayLabel = "Visa ending in 4242"
            });
        // Remote revocation returns false on Store B to verify warning propagation to GDPR erasure
        storeBProviderMock.Setup(p => p.DeleteVaultedMethodAsync("pm_store_b_001", "cus_store_b_001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var storeBSetting = new PaymentProviderSetting
        {
            ProviderAlias = "stripe",
            StoreId = storeB.Id,
            IsEnabled = true,
            IsVaultingEnabled = true
        };

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock.Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
                !storeContext.IsDefaultStore && !storeContext.IsAllStoresScope && storeContext.CurrentStoreId == storeB.Id
                    ? new RegisteredPaymentProvider(storeBProviderMock.Object, storeBSetting)
                    : new RegisteredPaymentProvider(globalProviderMock.Object, globalSetting));

        var savedMethodService = new SavedPaymentMethodService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerManagerMock.Object,
            _fixture.GetService<ICustomerService>(),
            new SavedPaymentMethodFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            NullLogger<SavedPaymentMethodService>.Instance,
            _fixture.GetService<IPaymentService>(),
            storeContext,
            multiStoreMock.Object);

        // 1. Vault on Store B stamps StoreId == storeB.Id
        SavedPaymentMethod storeBMethod;
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var confirmResult = await savedMethodService.ConfirmSetupAsync(new ConfirmVaultSetupParameters
            {
                CustomerId = customer.Id,
                ProviderAlias = "stripe",
                SetupSessionId = "seti_store_b_001",
                PaymentMethodToken = "tok_store_b",
                SetAsDefault = true
            });

            confirmResult.Success.ShouldBeTrue();
            confirmResult.ResultObject.ShouldNotBeNull();
            confirmResult.ResultObject.StoreId.ShouldBe(storeB.Id);
            storeBMethod = confirmResult.ResultObject;
        }

        // 2. Listing under Default Store (Global Stripe) hides Store B's override-vaulted card
        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            var defaultStoreMethods = (await savedMethodService.GetCustomerPaymentMethodsAsync(customer.Id)).ToList();
            defaultStoreMethods.ShouldBeEmpty();
            (await savedMethodService.GetDefaultPaymentMethodAsync(customer.Id)).ShouldBeNull();
        }

        // 3. Listing under Store B returns Store B's card
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var storeBMethods = (await savedMethodService.GetCustomerPaymentMethodsAsync(customer.Id)).ToList();
            storeBMethods.Count.ShouldBe(1);
            storeBMethods[0].Id.ShouldBe(storeBMethod.Id);
        }

        // 4. Charging Store B's card against a Store A (Global) invoice is blocked even under All-Stores scope
        using (storeContext.BeginAllStoresScope())
        {
            var crossStoreCharge = await savedMethodService.ChargeAsync(new ChargeSavedMethodParameters
            {
                SavedPaymentMethodId = storeBMethod.Id,
                InvoiceId = invoiceStoreA.Id,
                Amount = 100m
            });
            crossStoreCharge.Success.ShouldBeFalse();
            crossStoreCharge.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("not valid for this store", StringComparison.OrdinalIgnoreCase));
        }

        // 5. GDPR erasure under All-Stores scope enters Store B's provider scope, invokes Store B provider,
        //    and records revocation failure/warning when remote DeleteVaultedMethodAsync returns false
        var privacyService = new Merchello.Core.Customers.Services.CustomerPrivacyService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<AddressFactory>(),
            _fixture.GetService<AuditTrailEntryFactory>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<Merchello.Core.Customers.Services.CustomerPrivacyService>.Instance,
            savedPaymentMethodService: savedMethodService);

        using (storeContext.BeginAllStoresScope())
        {
            var erasure = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
            {
                CustomerId = customer.Id,
                Reason = "GDPR B08 test"
            });

            erasure.Success.ShouldBeTrue();
            erasure.ResultObject.ShouldNotBeNull();
            erasure.ResultObject.SavedPaymentMethodsRevoked.ShouldBe(0);
            erasure.ResultObject.SavedPaymentMethodRevocationFailures.ShouldBe(1);
            erasure.ResultObject.Warnings.ShouldContain(w => w.Contains("did not confirm remote revocation", StringComparison.OrdinalIgnoreCase));
        }

        storeBProviderMock.Verify(
            p => p.DeleteVaultedMethodAsync("pm_store_b_001", "cus_store_b_001", It.IsAny<CancellationToken>()),
            Times.Once);
        globalProviderMock.Verify(
            p => p.DeleteVaultedMethodAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S11_02_UcpIdempotencyStore_ScopesKeysByStoreId_AndDoesNotDeleteCompletedRowOnStaleCheck()
    {
        var store = new UcpIdempotencyStore(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<UcpIdempotencyStore>.Instance);

        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var bodyHashA = UcpIdempotencyStore.ComputeBodySha256("{\"store\":\"A\"}"u8);
        var bodyHashB = UcpIdempotencyStore.ComputeBodySha256("{\"store\":\"B\"}"u8);

        // Identical key + agent + path across Store A and Store B must not collide or replay cross-store
        var acquireA = await store.AcquireAsync("ucp", "agent-1", "POST", "/api/v1/checkout-sessions", "shared-key-1", bodyHashA, storeAId);
        acquireA.Outcome.ShouldBe(IdempotencyAcquireOutcome.Acquired);
        acquireA.CompositeKeyHash.ShouldNotBeNull();
        await store.CompleteAsync(acquireA.CompositeKeyHash, 201, "application/json", "{\"order\":\"store-a\"}");

        var acquireB = await store.AcquireAsync("ucp", "agent-1", "POST", "/api/v1/checkout-sessions", "shared-key-1", bodyHashB, storeBId);
        acquireB.Outcome.ShouldBe(IdempotencyAcquireOutcome.Acquired);
        acquireB.CompositeKeyHash.ShouldNotBeNull();
        acquireB.CompositeKeyHash.ShouldNotBe(acquireA.CompositeKeyHash);
        await store.CompleteAsync(acquireB.CompositeKeyHash, 201, "application/json", "{\"order\":\"store-b\"}");

        // Replays return each store's own cached response independently
        var replayA = await store.AcquireAsync("ucp", "agent-1", "POST", "/api/v1/checkout-sessions", "shared-key-1", bodyHashA, storeAId);
        replayA.Outcome.ShouldBe(IdempotencyAcquireOutcome.ReplayCached);
        replayA.CachedResponseBody.ShouldBe("{\"order\":\"store-a\"}");

        var replayB = await store.AcquireAsync("ucp", "agent-1", "POST", "/api/v1/checkout-sessions", "shared-key-1", bodyHashB, storeBId);
        replayB.Outcome.ShouldBe(IdempotencyAcquireOutcome.ReplayCached);
        replayB.CachedResponseBody.ShouldBe("{\"order\":\"store-b\"}");

        // Stale row that is already "completed" (even with old CreatedAtUtc > 2m ago, unexpired) MUST replay, never delete
        var staleCompletedHash = UcpIdempotencyStore.ComputeCompositeKeyHash("ucp", "agent-1", "POST", "/api/v1/checkout-sessions", "stale-completed-key", storeAId);
        _fixture.DbContext.ProtocolIdempotencyRecords.Add(new ProtocolIdempotencyRecord
        {
            StoreId = storeAId,
            CompositeKeyHash = staleCompletedHash,
            Protocol = "ucp",
            AgentId = "agent-1",
            HttpMethod = "POST",
            RequestPath = "/api/v1/checkout-sessions",
            IdempotencyKey = "stale-completed-key",
            RequestBodyHash = bodyHashA,
            State = "completed",
            StatusCode = 201,
            ResponseContentType = "application/json",
            ResponseBody = "{\"order\":\"completed-preserved\"}",
            CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10),
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(24)
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var staleCompletedReplay = await store.AcquireAsync("ucp", "agent-1", "POST", "/api/v1/checkout-sessions", "stale-completed-key", bodyHashA, storeAId);
        staleCompletedReplay.Outcome.ShouldBe(IdempotencyAcquireOutcome.ReplayCached);
        staleCompletedReplay.CachedResponseBody.ShouldBe("{\"order\":\"completed-preserved\"}");

        // Stale row still in "in_progress" (>2m old) IS reclaimed atomically
        var staleInProgressHash = UcpIdempotencyStore.ComputeCompositeKeyHash("ucp", "agent-1", "POST", "/api/v1/checkout-sessions", "stale-inprogress-key", storeAId);
        _fixture.DbContext.ProtocolIdempotencyRecords.Add(new ProtocolIdempotencyRecord
        {
            StoreId = storeAId,
            CompositeKeyHash = staleInProgressHash,
            Protocol = "ucp",
            AgentId = "agent-1",
            HttpMethod = "POST",
            RequestPath = "/api/v1/checkout-sessions",
            IdempotencyKey = "stale-inprogress-key",
            RequestBodyHash = bodyHashA,
            State = "in_progress",
            StatusCode = 0,
            CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10),
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(24)
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var reclaimed = await store.AcquireAsync("ucp", "agent-1", "POST", "/api/v1/checkout-sessions", "stale-inprogress-key", bodyHashA, storeAId);
        reclaimed.Outcome.ShouldBe(IdempotencyAcquireOutcome.Acquired);
    }
}
