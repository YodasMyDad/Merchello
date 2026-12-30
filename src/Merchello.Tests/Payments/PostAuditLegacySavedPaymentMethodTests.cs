using Merchello.Core.Accounting.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Post-audit MG-1: saved payment methods vaulted before the nullable <c>SavedPaymentMethod.StoreId</c> column
/// existed all carry <c>StoreId = NULL</c>, which the remediation reads as "vaulted under Global". On sites that
/// already used per-store provider overrides those cards must keep working: a row without the store-scope marker is
/// legacy (scope unknown) and is adopted into the scope it is first charged under, while every row that carries the
/// marker keeps the strict cross-store isolation rule.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditLegacySavedPaymentMethodTests : IClassFixture<ServiceTestFixture>
{
    // The marker is persisted inside SavedPaymentMethod.ExtendedData, so its literal value is a stored data contract.
    private const string StoreScopeStampedKey = "merchello:storeScopeStamped";
    private const string ProviderAlias = "stripe";

    private readonly ServiceTestFixture _fixture;
    private readonly StoreContext _storeContext = new();
    private readonly MerchelloStore _defaultStore = CreateStore("default", isDefault: true);
    private readonly MerchelloStore _storeX = CreateStore("store-x", isDefault: false);
    private readonly MerchelloStore _storeY = CreateStore("store-y", isDefault: false);
    private readonly Mock<IPaymentProvider> _globalProvider = CreateProviderMock("Stripe Global");
    private readonly Mock<IPaymentProvider> _storeXProvider = CreateProviderMock("Stripe Store X");
    private readonly Mock<IPaymentProvider> _storeYProvider = CreateProviderMock("Stripe Store Y");
    private readonly SavedPaymentMethodService _service;

    public PostAuditLegacySavedPaymentMethodTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        foreach (var store in new[] { _defaultStore, _storeX, _storeY })
        {
            multiStoreMock.Setup(m => m.GetStoreByIdAsync(store.Id, It.IsAny<CancellationToken>())).ReturnsAsync(store);
        }

        multiStoreMock.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_defaultStore);

        // Global Stripe configuration plus dedicated overrides (different gateway accounts) for Store X and Store Y.
        var globalRegistration = new RegisteredPaymentProvider(_globalProvider.Object, CreateSetting(storeId: null));
        var storeXRegistration = new RegisteredPaymentProvider(_storeXProvider.Object, CreateSetting(_storeX.Id));
        var storeYRegistration = new RegisteredPaymentProvider(_storeYProvider.Object, CreateSetting(_storeY.Id));

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (_storeContext.IsDefaultStore || _storeContext.IsAllStoresScope)
                {
                    return globalRegistration;
                }

                return _storeContext.CurrentStoreId == _storeX.Id
                    ? storeXRegistration
                    : _storeContext.CurrentStoreId == _storeY.Id
                        ? storeYRegistration
                        : globalRegistration;
            });

        _service = new SavedPaymentMethodService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providerManagerMock.Object,
            _fixture.GetService<ICustomerService>(),
            new SavedPaymentMethodFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            NullLogger<SavedPaymentMethodService>.Instance,
            _fixture.GetService<IPaymentService>(),
            _storeContext,
            multiStoreMock.Object);
    }

    [Fact]
    public async Task MG1_LegacyMethod_UnderStoreOverride_IsListedChargeable_AndAdoptedIntoThatStoreAfterSuccessfulCharge()
    {
        var seed = await SeedAsync(builder =>
        {
            var customer = builder.CreateCustomer("legacy-x@example.com");
            return (
                Customer: customer,
                Legacy: builder.CreateSavedPaymentMethod(customer, ProviderAlias, providerMethodId: "pm_legacy_x", isDefault: true),
                StoreXInvoice: CreateInvoice(builder, customer, _storeX.Id),
                DefaultStoreInvoice: CreateInvoice(builder, customer, _defaultStore.Id));
        });

        _storeXProvider
            .Setup(p => p.ChargeVaultedMethodAsync(
                It.Is<ChargeVaultedMethodRequest>(r => r.ProviderMethodId == "pm_legacy_x"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Completed("pi_store_x_1", 100m));

        // The pre-upgrade row has no StoreId, so it must stay visible where the customer vaulted it.
        using (BeginStoreScope(_storeX))
        {
            (await _service.GetCustomerPaymentMethodsAsync(seed.Customer.Id)).Select(m => m.Id)
                .ShouldBe([seed.Legacy.Id], "a legacy (unstamped, StoreId NULL) card must be listed under a store override");
            (await _service.GetDefaultPaymentMethodAsync(seed.Customer.Id)).ShouldNotBeNull().Id.ShouldBe(seed.Legacy.Id);
        }

        var charge = await _service.ChargeAsync(new ChargeSavedMethodParameters
        {
            SavedPaymentMethodId = seed.Legacy.Id,
            InvoiceId = seed.StoreXInvoice.Id,
            Amount = 100m
        });

        charge.Success.ShouldBeTrue(DescribeMessages(charge));
        _storeXProvider.Verify(
            p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _globalProvider.Verify(
            p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // The successful charge proves which configuration owns the token: the row is adopted into Store X.
        var adopted = await ReloadAsync(seed.Legacy.Id);
        adopted.StoreId.ShouldBe(_storeX.Id);
        IsStoreScopeStamped(adopted).ShouldBeTrue();
        adopted.DateLastUsed.ShouldNotBeNull();

        // From here on it follows the strict rule like any newly vaulted Store X card.
        using (BeginStoreScope(_storeX))
        {
            (await _service.GetCustomerPaymentMethodsAsync(seed.Customer.Id)).Select(m => m.Id).ShouldBe([seed.Legacy.Id]);
        }

        using (BeginStoreScope(_defaultStore))
        {
            (await _service.GetCustomerPaymentMethodsAsync(seed.Customer.Id)).ShouldBeEmpty();
        }

        var crossStoreCharge = await _service.ChargeAsync(new ChargeSavedMethodParameters
        {
            SavedPaymentMethodId = seed.Legacy.Id,
            InvoiceId = seed.DefaultStoreInvoice.Id,
            Amount = 100m
        });
        crossStoreCharge.Success.ShouldBeFalse();
        crossStoreCharge.Messages.ShouldContain(m =>
            m.Message != null && m.Message.Contains("not valid for this store", StringComparison.OrdinalIgnoreCase));
        _globalProvider.Verify(
            p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task MG1_LegacyMethod_ChargedUnderGlobalSetting_IsAdoptedAsGlobal_AndThenStrictUnderStoreOverride()
    {
        var seed = await SeedAsync(builder =>
        {
            var customer = builder.CreateCustomer("legacy-global@example.com");
            return (
                Customer: customer,
                Legacy: builder.CreateSavedPaymentMethod(customer, ProviderAlias, providerMethodId: "pm_legacy_global"),
                StoreXInvoice: CreateInvoice(builder, customer, _storeX.Id),
                DefaultStoreInvoice: CreateInvoice(builder, customer, _defaultStore.Id));
        });

        _globalProvider
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Authorized("pi_global_1", 100m));

        var charge = await _service.ChargeAsync(new ChargeSavedMethodParameters
        {
            SavedPaymentMethodId = seed.Legacy.Id,
            InvoiceId = seed.DefaultStoreInvoice.Id,
            Amount = 100m
        });
        charge.Success.ShouldBeTrue(DescribeMessages(charge));

        var adopted = await ReloadAsync(seed.Legacy.Id);
        adopted.StoreId.ShouldBeNull();
        IsStoreScopeStamped(adopted).ShouldBeTrue("a legacy row charged under Global must be stamped as authoritative Global");

        using (BeginStoreScope(_storeX))
        {
            (await _service.GetCustomerPaymentMethodsAsync(seed.Customer.Id)).ShouldBeEmpty();
        }

        var crossStoreCharge = await _service.ChargeAsync(new ChargeSavedMethodParameters
        {
            SavedPaymentMethodId = seed.Legacy.Id,
            InvoiceId = seed.StoreXInvoice.Id,
            Amount = 100m
        });
        crossStoreCharge.Success.ShouldBeFalse();
        _storeXProvider.Verify(
            p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task MG1_StampedGlobalMethod_IsNotListedOrChargeableUnderStoreOverride()
    {
        var seed = await SeedAsync(builder =>
        {
            var customer = builder.CreateCustomer("stamped-global@example.com");
            var stampedGlobal = builder.CreateSavedPaymentMethod(customer, ProviderAlias, providerMethodId: "pm_stamped_global");
            stampedGlobal.ExtendedData[StoreScopeStampedKey] = true;
            return (
                Customer: customer,
                StampedGlobal: stampedGlobal,
                StoreXInvoice: CreateInvoice(builder, customer, _storeX.Id));
        });

        using (BeginStoreScope(_storeX))
        {
            (await _service.GetCustomerPaymentMethodsAsync(seed.Customer.Id)).ShouldBeEmpty();
            (await _service.GetDefaultPaymentMethodAsync(seed.Customer.Id)).ShouldBeNull();
        }

        using (BeginStoreScope(_defaultStore))
        {
            (await _service.GetCustomerPaymentMethodsAsync(seed.Customer.Id)).Select(m => m.Id).ShouldBe([seed.StampedGlobal.Id]);
        }

        var charge = await _service.ChargeAsync(new ChargeSavedMethodParameters
        {
            SavedPaymentMethodId = seed.StampedGlobal.Id,
            InvoiceId = seed.StoreXInvoice.Id,
            Amount = 100m
        });

        charge.Success.ShouldBeFalse();
        charge.Messages.ShouldContain(m =>
            m.Message != null && m.Message.Contains("not valid for this store", StringComparison.OrdinalIgnoreCase));
        _storeXProvider.Verify(
            p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);

        var unchanged = await ReloadAsync(seed.StampedGlobal.Id);
        unchanged.StoreId.ShouldBeNull();
    }

    [Fact]
    public async Task MG1_StampedStoreMethod_IsNotUsableInAnotherStore()
    {
        var seed = await SeedAsync(builder =>
        {
            var customer = builder.CreateCustomer("stamped-x@example.com");
            return (
                Customer: customer,
                StoreYInvoice: CreateInvoice(builder, customer, _storeY.Id),
                DefaultStoreInvoice: CreateInvoice(builder, customer, _defaultStore.Id));
        });

        SetupVaultConfirmation(_storeXProvider, "pm_new_store_x");

        SavedPaymentMethod storeXMethod;
        using (BeginStoreScope(_storeX))
        {
            var confirm = await _service.ConfirmSetupAsync(new ConfirmVaultSetupParameters
            {
                CustomerId = seed.Customer.Id,
                ProviderAlias = ProviderAlias,
                SetupSessionId = $"seti_{Guid.NewGuid():N}",
                PaymentMethodToken = "tok_store_x"
            });
            confirm.Success.ShouldBeTrue(DescribeMessages(confirm));
            storeXMethod = confirm.ResultObject!;
        }

        using (BeginStoreScope(_storeY))
        {
            (await _service.GetCustomerPaymentMethodsAsync(seed.Customer.Id)).ShouldBeEmpty();
        }

        using (BeginStoreScope(_defaultStore))
        {
            (await _service.GetCustomerPaymentMethodsAsync(seed.Customer.Id)).ShouldBeEmpty();
        }

        foreach (var invoice in new[] { seed.StoreYInvoice, seed.DefaultStoreInvoice })
        {
            var charge = await _service.ChargeAsync(new ChargeSavedMethodParameters
            {
                SavedPaymentMethodId = storeXMethod.Id,
                InvoiceId = invoice.Id,
                Amount = 100m
            });
            charge.Success.ShouldBeFalse();
            charge.Messages.ShouldContain(m =>
                m.Message != null && m.Message.Contains("not valid for this store", StringComparison.OrdinalIgnoreCase));
        }

        _storeYProvider.Verify(
            p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _globalProvider.Verify(
            p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task MG1_NewlyCreatedMethods_CarryTheStoreScopeMarker()
    {
        var customer = await SeedAsync(builder => builder.CreateCustomer("new-methods@example.com"));

        SetupVaultConfirmation(_storeXProvider, "pm_vault_store_x");

        Guid vaultedInStoreXId;
        Guid savedAtStoreXCheckoutId;
        using (BeginStoreScope(_storeX))
        {
            var confirm = await _service.ConfirmSetupAsync(new ConfirmVaultSetupParameters
            {
                CustomerId = customer.Id,
                ProviderAlias = ProviderAlias,
                SetupSessionId = $"seti_{Guid.NewGuid():N}",
                PaymentMethodToken = "tok_store_x"
            });
            confirm.Success.ShouldBeTrue(DescribeMessages(confirm));
            vaultedInStoreXId = confirm.ResultObject!.Id;

            var checkoutSave = await _service.SaveFromCheckoutAsync(CreateCheckoutSaveParameters(customer, "pm_checkout_store_x"));
            checkoutSave.Success.ShouldBeTrue(DescribeMessages(checkoutSave));
            savedAtStoreXCheckoutId = checkoutSave.ResultObject!.Id;
        }

        Guid savedAtGlobalCheckoutId;
        var callerOwnedExtendedData = new Dictionary<string, object> { ["fingerprint"] = "fp_global_1" };
        using (BeginStoreScope(_defaultStore))
        {
            var checkoutSave = await _service.SaveFromCheckoutAsync(
                CreateCheckoutSaveParameters(customer, "pm_checkout_global", callerOwnedExtendedData));
            checkoutSave.Success.ShouldBeTrue(DescribeMessages(checkoutSave));
            savedAtGlobalCheckoutId = checkoutSave.ResultObject!.Id;
        }

        var vaultedInStoreX = await ReloadAsync(vaultedInStoreXId);
        vaultedInStoreX.StoreId.ShouldBe(_storeX.Id);
        IsStoreScopeStamped(vaultedInStoreX).ShouldBeTrue("standalone vault confirmation must stamp the store scope marker");

        var savedAtStoreXCheckout = await ReloadAsync(savedAtStoreXCheckoutId);
        savedAtStoreXCheckout.StoreId.ShouldBe(_storeX.Id);
        IsStoreScopeStamped(savedAtStoreXCheckout).ShouldBeTrue("save-during-checkout must stamp the store scope marker");

        // StoreId NULL together with the marker means "authoritatively Global", unlike a legacy row.
        var savedAtGlobalCheckout = await ReloadAsync(savedAtGlobalCheckoutId);
        savedAtGlobalCheckout.StoreId.ShouldBeNull();
        IsStoreScopeStamped(savedAtGlobalCheckout).ShouldBeTrue("a card vaulted under Global must be stamped as authoritative Global");
        savedAtGlobalCheckout.ExtendedData["fingerprint"].UnwrapJsonElement().ShouldBe("fp_global_1");
        callerOwnedExtendedData.ShouldNotContainKey(StoreScopeStampedKey);
    }

    [Fact]
    public async Task MG1_LegacyMethod_FailedGatewayCharge_IsNotStamped()
    {
        var seed = await SeedAsync(builder =>
        {
            var customer = builder.CreateCustomer("legacy-wrong-store@example.com");
            return (
                Customer: customer,
                Legacy: builder.CreateSavedPaymentMethod(customer, ProviderAlias, providerMethodId: "pm_legacy_vaulted_under_global"),
                StoreXInvoice: CreateInvoice(builder, customer, _storeX.Id));
        });

        // The token really lives in the Global gateway account, so Store X's account does not know it.
        _storeXProvider
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Failed("No such PaymentMethod: 'pm_legacy_vaulted_under_global'"));

        var charge = await _service.ChargeAsync(new ChargeSavedMethodParameters
        {
            SavedPaymentMethodId = seed.Legacy.Id,
            InvoiceId = seed.StoreXInvoice.Id,
            Amount = 100m
        });

        charge.Success.ShouldBeFalse();
        _storeXProvider.Verify(
            p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "a legacy card must reach the gateway under the store override instead of being blocked up front");
        charge.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("No such PaymentMethod", StringComparison.Ordinal));

        var stillLegacy = await ReloadAsync(seed.Legacy.Id);
        stillLegacy.StoreId.ShouldBeNull();
        IsStoreScopeStamped(stillLegacy).ShouldBeFalse("a failed charge proves nothing about the token's scope");
        stillLegacy.DateLastUsed.ShouldBeNull();
    }

    [Fact]
    public async Task MG1_LegacyMethod_AdoptionCollidingWithExistingStoreRow_StaysUnstamped_AndChargeStillSucceeds()
    {
        var seed = await SeedAsync(builder =>
        {
            var customer = builder.CreateCustomer("legacy-collision@example.com");
            var legacy = builder.CreateSavedPaymentMethod(customer, ProviderAlias, providerMethodId: "pm_same_token");

            // The same gateway token was vaulted again in Store X after the upgrade (stamped row).
            var stampedStoreX = builder.CreateSavedPaymentMethod(customer, ProviderAlias, providerMethodId: "pm_same_token");
            stampedStoreX.StoreId = _storeX.Id;
            stampedStoreX.ExtendedData[StoreScopeStampedKey] = true;

            return (
                Customer: customer,
                Legacy: legacy,
                StampedStoreX: stampedStoreX,
                StoreXInvoice: CreateInvoice(builder, customer, _storeX.Id));
        });

        _storeXProvider
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Completed("pi_store_x_collision", 100m));

        CrudResult<Payment>? recordedPayment = null;
        var charge = await _service.ChargeAsync(new ChargeSavedMethodParameters
        {
            SavedPaymentMethodId = seed.Legacy.Id,
            InvoiceId = seed.StoreXInvoice.Id,
            Amount = 100m,
            IdempotencyKey = $"idem-collision-{Guid.NewGuid():N}",
            RecordPaymentInsideLock = true,
            OnPaymentRecorded = r => recordedPayment = r
        });

        // Stamping would violate the (CustomerId, StoreId, ProviderAlias, ProviderMethodId) unique index:
        // the money has moved, so the failure must be swallowed, the payment recorded and the legacy row left as it was.
        charge.Success.ShouldBeTrue(DescribeMessages(charge));
        charge.ResultObject!.TransactionId.ShouldBe("pi_store_x_collision");
        recordedPayment.ShouldNotBeNull();
        recordedPayment!.Success.ShouldBeTrue(DescribeMessages(recordedPayment));
        recordedPayment.ResultObject!.TransactionId.ShouldBe("pi_store_x_collision");

        var stillLegacy = await ReloadAsync(seed.Legacy.Id);
        stillLegacy.StoreId.ShouldBeNull();
        IsStoreScopeStamped(stillLegacy).ShouldBeFalse();
        stillLegacy.DateLastUsed.ShouldNotBeNull();

        var untouched = await ReloadAsync(seed.StampedStoreX.Id);
        untouched.StoreId.ShouldBe(_storeX.Id);
    }

    [Fact]
    public async Task MG1_LegacyMethod_DeletedFromStoreOverride_IsRevokedWithThatStoresProvider()
    {
        var seed = await SeedAsync(builder =>
        {
            var customer = builder.CreateCustomer("legacy-delete@example.com");
            return (
                Customer: customer,
                Legacy: builder.CreateSavedPaymentMethod(
                    customer,
                    ProviderAlias,
                    providerMethodId: "pm_legacy_delete",
                    providerCustomerId: "cus_legacy_delete"));
        });

        _storeXProvider
            .Setup(p => p.DeleteVaultedMethodAsync("pm_legacy_delete", "cus_legacy_delete", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        CrudResult<bool> delete;
        using (BeginStoreScope(_storeX))
        {
            delete = await _service.DeleteAsync(seed.Legacy.Id);
        }

        delete.Success.ShouldBeTrue(DescribeMessages(delete));
        delete.Messages.ShouldBeEmpty("the token must be revoked at the store override's gateway account without warnings");
        _storeXProvider.Verify(
            p => p.DeleteVaultedMethodAsync("pm_legacy_delete", "cus_legacy_delete", It.IsAny<CancellationToken>()),
            Times.Once);
        _globalProvider.Verify(
            p => p.DeleteVaultedMethodAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
        (await _service.GetPaymentMethodAsync(seed.Legacy.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task MG1_StampedGlobalMethod_DeletedFromStoreOverride_IsStillRevokedWithGlobalProvider()
    {
        var seed = await SeedAsync(builder =>
        {
            var customer = builder.CreateCustomer("stamped-global-delete@example.com");
            var stampedGlobal = builder.CreateSavedPaymentMethod(
                customer,
                ProviderAlias,
                providerMethodId: "pm_stamped_global_delete",
                providerCustomerId: "cus_stamped_global_delete");
            stampedGlobal.ExtendedData[StoreScopeStampedKey] = true;
            return (Customer: customer, StampedGlobal: stampedGlobal);
        });

        _globalProvider
            .Setup(p => p.DeleteVaultedMethodAsync("pm_stamped_global_delete", "cus_stamped_global_delete", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        CrudResult<bool> delete;
        using (BeginStoreScope(_storeX))
        {
            delete = await _service.DeleteAsync(seed.StampedGlobal.Id);
        }

        delete.Success.ShouldBeTrue(DescribeMessages(delete));
        _globalProvider.Verify(
            p => p.DeleteVaultedMethodAsync("pm_stamped_global_delete", "cus_stamped_global_delete", It.IsAny<CancellationToken>()),
            Times.Once);
        _storeXProvider.Verify(
            p => p.DeleteVaultedMethodAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // =====================================================
    // Helpers
    // =====================================================

    private async Task<T> SeedAsync<T>(Func<TestDataBuilder, T> seed)
    {
        var builder = _fixture.CreateDataBuilder();
        var seeded = seed(builder);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return seeded;
    }

    private static Invoice CreateInvoice(TestDataBuilder builder, Customer customer, Guid storeId)
    {
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.StoreId = storeId;
        return invoice;
    }

    private async Task<SavedPaymentMethod> ReloadAsync(Guid id)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.SavedPaymentMethods.AsNoTracking().SingleAsync(m => m.Id == id);
    }

    private static bool IsStoreScopeStamped(SavedPaymentMethod method) =>
        method.ExtendedData.TryGetValue(StoreScopeStampedKey, out var raw) && raw.UnwrapJsonElement() is true;

    private IDisposable BeginStoreScope(MerchelloStore store) =>
        _storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault, isMultiStoreActive: true);

    private static string DescribeMessages<T>(CrudResult<T> result) =>
        string.Join(" | ", result.Messages.Select(m => m.Message));

    private static void SetupVaultConfirmation(Mock<IPaymentProvider> provider, string providerMethodId) =>
        provider
            .Setup(p => p.ConfirmVaultSetupAsync(It.IsAny<VaultConfirmRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = providerMethodId,
                ProviderCustomerId = "cus_post_audit",
                MethodType = SavedPaymentMethodType.Card,
                CardBrand = "visa",
                Last4 = "4242",
                DisplayLabel = "Visa ending in 4242"
            });

    private static SavePaymentMethodFromCheckoutParameters CreateCheckoutSaveParameters(
        Customer customer,
        string providerMethodId,
        Dictionary<string, object>? extendedData = null) => new()
    {
        CustomerId = customer.Id,
        ProviderAlias = ProviderAlias,
        ProviderMethodId = providerMethodId,
        ProviderCustomerId = "cus_post_audit",
        MethodType = SavedPaymentMethodType.Card,
        CardBrand = "visa",
        Last4 = "4242",
        ExtendedData = extendedData
    };

    private static MerchelloStore CreateStore(string storeKey, bool isDefault) => new()
    {
        Id = Guid.NewGuid(),
        StoreKey = storeKey,
        DisplayName = storeKey,
        IsDefault = isDefault,
        IsActive = true
    };

    private static PaymentProviderSetting CreateSetting(Guid? storeId) => new()
    {
        ProviderAlias = ProviderAlias,
        StoreId = storeId,
        IsEnabled = true,
        IsVaultingEnabled = true
    };

    private static Mock<IPaymentProvider> CreateProviderMock(string displayName)
    {
        var provider = new Mock<IPaymentProvider>();
        provider.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = ProviderAlias,
            DisplayName = displayName,
            SupportsVaultedPayments = true
        });
        return provider;
    }
}
