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
/// A saved card belongs to the gateway account that saved it. A store that changed a shared provider but uses the
/// global credentials is on the global account. A store with its own credentials is not.
/// </summary>
[Collection("Integration Tests")]
public class SavedPaymentMethodGlobalAccountTests : IClassFixture<ServiceTestFixture>
{
    private const string ProviderAlias = "stripe";

    private readonly ServiceTestFixture _fixture;
    private readonly StoreContext _storeContext = new();
    private readonly MerchelloStore _defaultStore = CreateStore("default", isDefault: true);
    private readonly MerchelloStore _sharingStore = CreateStore("sharing", isDefault: false);
    private readonly MerchelloStore _separateStore = CreateStore("separate", isDefault: false);
    private readonly Mock<IPaymentProvider> _sharingProvider = CreateProviderMock();
    private readonly Mock<IPaymentProvider> _separateProvider = CreateProviderMock();
    private readonly SavedPaymentMethodService _service;

    public SavedPaymentMethodGlobalAccountTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();

        var stores = new Mock<IMerchelloMultiStoreService>();
        foreach (var store in new[] { _defaultStore, _sharingStore, _separateStore })
        {
            stores.Setup(m => m.GetStoreByIdAsync(store.Id, It.IsAny<CancellationToken>())).ReturnsAsync(store);
        }

        stores.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_defaultStore);

        var globalRegistration = new RegisteredPaymentProvider(CreateProviderMock().Object, CreateSetting(null));
        var sharingSetting = CreateSetting(_sharingStore.Id);
        sharingSetting.UsesGlobalConfiguration = true;
        var sharingRegistration = new RegisteredPaymentProvider(_sharingProvider.Object, sharingSetting);
        var separateRegistration = new RegisteredPaymentProvider(_separateProvider.Object, CreateSetting(_separateStore.Id));

        var providers = new Mock<IPaymentProviderManager>();
        providers
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _storeContext.CurrentStoreId == _sharingStore.Id
                ? sharingRegistration
                : _storeContext.CurrentStoreId == _separateStore.Id
                    ? separateRegistration
                    : globalRegistration);

        _service = new SavedPaymentMethodService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            providers.Object,
            _fixture.GetService<ICustomerService>(),
            new SavedPaymentMethodFactory(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            _fixture.GetService<IPaymentIdempotencyService>(),
            NullLogger<SavedPaymentMethodService>.Instance,
            _fixture.GetService<IPaymentService>(),
            _storeContext,
            stores.Object);
    }

    [Fact]
    public async Task CardSavedUnderTheGlobalAccount_WorksInAStoreThatUsesIt_AndIsHiddenFromAStoreWithItsOwnAccount()
    {
        var (customer, sharingInvoice, separateInvoice) = await SeedCustomerAsync();
        Guid cardId;
        using (Enter(_defaultStore))
        {
            cardId = await SaveCardAtCheckoutAsync(customer, "pm_global");
        }

        SetupCharge(_sharingProvider);
        SetupCharge(_separateProvider);

        using (Enter(_sharingStore))
        {
            (await _service.GetCustomerPaymentMethodsAsync(customer.Id)).Select(m => m.Id).ShouldBe([cardId]);
        }

        using (Enter(_separateStore))
        {
            (await _service.GetCustomerPaymentMethodsAsync(customer.Id)).ShouldBeEmpty();
        }

        (await ChargeAsync(cardId, sharingInvoice)).Success.ShouldBeTrue();
        (await ChargeAsync(cardId, separateInvoice)).Success.ShouldBeFalse();
        _separateProvider.Verify(
            p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CardSavedInAStoreThatUsesTheGlobalAccount_BelongsToTheGlobalAccount()
    {
        var (customer, _, _) = await SeedCustomerAsync();
        _sharingProvider
            .Setup(p => p.ConfirmVaultSetupAsync(It.IsAny<VaultConfirmRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VaultConfirmResult
            {
                Success = true,
                ProviderMethodId = "pm_confirmed",
                ProviderCustomerId = "cus_made_up",
                MethodType = SavedPaymentMethodType.Card,
                Last4 = "4242"
            });

        var cardIds = new List<Guid>();
        using (Enter(_sharingStore))
        {
            cardIds.Add(await SaveCardAtCheckoutAsync(customer, "pm_checkout"));
            var confirmed = await _service.ConfirmSetupAsync(new ConfirmVaultSetupParameters
            {
                CustomerId = customer.Id,
                ProviderAlias = ProviderAlias,
                SetupSessionId = "seti_made_up",
                PaymentMethodToken = "tok_made_up"
            });
            confirmed.Success.ShouldBeTrue();
            cardIds.Add(confirmed.ResultObject!.Id);
        }

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.SavedPaymentMethods.AsNoTracking().Where(m => cardIds.Contains(m.Id)).ToListAsync())
                .ShouldAllBe(m => m.StoreId == null);
        }

        using (Enter(_defaultStore))
        {
            (await _service.GetCustomerPaymentMethodsAsync(customer.Id)).Count().ShouldBe(2);
        }

        using (Enter(_separateStore))
        {
            (await _service.GetCustomerPaymentMethodsAsync(customer.Id)).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task CardOfAStoresFormerOwnAccount_IsNeverSentToTheGlobalAccount()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("former@example.com");
        var card = builder.CreateSavedPaymentMethod(customer, ProviderAlias, providerMethodId: "pm_former");
        card.StoreId = _sharingStore.Id;
        card.ExtendedData["merchello:storeScopeStamped"] = true;
        var invoice = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        invoice.StoreId = _sharingStore.Id;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        SetupCharge(_sharingProvider);

        using (Enter(_sharingStore))
        {
            (await _service.GetCustomerPaymentMethodsAsync(customer.Id)).ShouldBeEmpty();
        }

        (await ChargeAsync(card.Id, invoice)).Success.ShouldBeFalse();
        (await _service.DeleteAsync(card.Id)).Success.ShouldBeTrue();

        _sharingProvider.Verify(
            p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _sharingProvider.Verify(
            p => p.DeleteVaultedMethodAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private Task<CrudResult<PaymentResult>> ChargeAsync(Guid cardId, Invoice invoice) =>
        _service.ChargeAsync(new ChargeSavedMethodParameters
        {
            SavedPaymentMethodId = cardId,
            InvoiceId = invoice.Id,
            Amount = 100m
        });

    private async Task<Guid> SaveCardAtCheckoutAsync(Customer customer, string providerMethodId)
    {
        var saved = await _service.SaveFromCheckoutAsync(new SavePaymentMethodFromCheckoutParameters
        {
            CustomerId = customer.Id,
            ProviderAlias = ProviderAlias,
            ProviderMethodId = providerMethodId,
            ProviderCustomerId = "cus_made_up",
            MethodType = SavedPaymentMethodType.Card,
            Last4 = "4242"
        });
        saved.Success.ShouldBeTrue();
        return saved.ResultObject!.Id;
    }

    private async Task<(Customer Customer, Invoice SharingInvoice, Invoice SeparateInvoice)> SeedCustomerAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("cards@example.com");
        var sharing = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        sharing.StoreId = _sharingStore.Id;
        var separate = builder.CreateInvoice(customer.Email, total: 100m, customer: customer);
        separate.StoreId = _separateStore.Id;
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (customer, sharing, separate);
    }

    private IDisposable Enter(MerchelloStore store) =>
        _storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault, isMultiStoreActive: true);

    private static void SetupCharge(Mock<IPaymentProvider> provider) =>
        provider
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentResult.Completed("pi_made_up", 100m));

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

    private static Mock<IPaymentProvider> CreateProviderMock()
    {
        var provider = new Mock<IPaymentProvider>();
        provider.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = ProviderAlias,
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        return provider;
    }
}
