using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Payments;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Reflection;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Payments;

[Collection("Integration Tests")]
public class AuditBatchB06bExpiryAndAsyncRefreshTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Fact]
    public void S05_05_SavedPaymentMethodExpiryHelper_NormalizesTwoDigitYears_AndUsesUtcBoundaries()
    {
        var futureTwoDigitYear = (DateTime.UtcNow.Year + 2) % 100;
        var pastTwoDigitYear = 20;

        SavedPaymentMethodExpiryHelper.NormalizeExpiryYear(29).ShouldBe(2029);
        SavedPaymentMethodExpiryHelper.NormalizeExpiryYear(2029).ShouldBe(2029);

        SavedPaymentMethodExpiryHelper.IsExpired(12, futureTwoDigitYear).ShouldBeFalse();
        SavedPaymentMethodExpiryHelper.FormatExpiry(12, futureTwoDigitYear).ShouldBe($"12/{futureTwoDigitYear:D2}");

        SavedPaymentMethodExpiryHelper.IsExpired(12, pastTwoDigitYear).ShouldBeTrue();
        SavedPaymentMethodExpiryHelper.FormatExpiry(12, pastTwoDigitYear).ShouldBe("12/20");

        // Null expiry (non-card payment method like PayPal/SEPA) is never expired
        SavedPaymentMethodExpiryHelper.IsExpired(null, null).ShouldBeFalse();
        SavedPaymentMethodExpiryHelper.FormatExpiry(null, null).ShouldBeNull();

        // Out-of-range month/year fails closed
        SavedPaymentMethodExpiryHelper.IsExpired(13, futureTwoDigitYear).ShouldBeTrue();
        SavedPaymentMethodExpiryHelper.IsExpired(0, futureTwoDigitYear).ShouldBeTrue();
        SavedPaymentMethodExpiryHelper.IsExpired(12, -1).ShouldBeTrue();
        SavedPaymentMethodExpiryHelper.FormatExpiry(13, futureTwoDigitYear).ShouldBeNull();

        // Exact UTC month-end boundary
        var justBeforeExpiry = new DateTime(2029, 12, 31, 23, 59, 59, DateTimeKind.Utc);
        var exactExpiryInstant = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SavedPaymentMethodExpiryHelper.IsExpired(12, 29, justBeforeExpiry).ShouldBeFalse();
        SavedPaymentMethodExpiryHelper.IsExpired(12, 29, exactExpiryInstant).ShouldBeTrue();
    }

    [Fact]
    public async Task S05_05_CheckoutSavedPaymentService_TwoDigitFutureExpiryYear_IsNotMarkedExpired()
    {
        var futureTwoDigitYear = (DateTime.UtcNow.Year + 2) % 100;
        var memberKey = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });

        var registeredProvider = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting
            {
                ProviderAlias = "stripe",
                IsEnabled = true,
                IsVaultingEnabled = true
            });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetCheckoutPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        providerManagerMock
            .Setup(m => m.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([registeredProvider]);

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket?)null);

        var guardServiceMock = new Mock<ICheckoutPaymentGuardService>();
        guardServiceMock
            .Setup(g => g.BasketHasSubscriptionProducts(It.IsAny<Basket?>()))
            .Returns(false);

        var member = MemberIdentityUser.CreateNew(
            "vault.buyer@example.com",
            "vault.buyer@example.com",
            "Vault Buyer",
            true,
            "member",
            memberKey);

        var memberManagerMock = new Mock<IMemberManager>();
        memberManagerMock.Setup(m => m.GetCurrentMemberAsync()).ReturnsAsync(member);

        var customerServiceMock = new Mock<ICustomerService>();
        customerServiceMock
            .Setup(c => c.GetByMemberKeyAsync(memberKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Customer { Id = customerId, Email = "vault.buyer@example.com", MemberKey = memberKey });

        var savedPaymentMethodServiceMock = new Mock<ISavedPaymentMethodService>();
        savedPaymentMethodServiceMock
            .Setup(s => s.GetCustomerPaymentMethodsAsync(customerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new SavedPaymentMethod
                {
                    Id = Guid.NewGuid(),
                    CustomerId = customerId,
                    ProviderAlias = "stripe",
                    ProviderMethodId = "pm_future_2digit",
                    DisplayLabel = "Visa ending in 4242",
                    CardBrand = "visa",
                    Last4 = "4242",
                    ExpiryMonth = 12,
                    ExpiryYear = futureTwoDigitYear,
                    IsDefault = true
                },
                new SavedPaymentMethod
                {
                    Id = Guid.NewGuid(),
                    CustomerId = customerId,
                    ProviderAlias = "stripe",
                    ProviderMethodId = "pm_past_2digit",
                    DisplayLabel = "Visa ending in 1111",
                    CardBrand = "visa",
                    Last4 = "1111",
                    ExpiryMonth = 12,
                    ExpiryYear = 20,
                    IsDefault = false
                }
            ]);

        var service = new CheckoutSavedPaymentService(
            providerManagerMock.Object,
            Mock.Of<IPaymentService>(),
            savedPaymentMethodServiceMock.Object,
            Mock.Of<IInvoiceService>(),
            checkoutServiceMock.Object,
            customerServiceMock.Object,
            memberManagerMock.Object,
            guardServiceMock.Object,
            NullLogger<CheckoutSavedPaymentService>.Instance);

        var apiResult = await service.GetPaymentOptionsAsync();
        apiResult.StatusCode.ShouldBe(StatusCodes.Status200OK);

        var payload = apiResult.Payload.ShouldBeOfType<CheckoutPaymentOptionsDto>();
        payload.SavedPaymentMethods.Count.ShouldBe(2);

        var futureCard = payload.SavedPaymentMethods.Single(m => m.Last4 == "4242");
        futureCard.IsExpired.ShouldBeFalse();
        futureCard.ExpiryFormatted.ShouldBe($"12/{futureTwoDigitYear:D2}");

        var pastCard = payload.SavedPaymentMethods.Single(m => m.Last4 == "1111");
        pastCard.IsExpired.ShouldBeTrue();
        pastCard.ExpiryFormatted.ShouldBe("12/20");
    }

    [Fact]
    public async Task S05_06_PaymentProviderManager_RefreshCacheAsync_AwaitsLockAsynchronously_SupportsCancellation_AndClearsCache()
    {
        var firstLoadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstLoadToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dbLoadCount = 0;

        var scopeMock = new Mock<IEfCoreScope<MerchelloDbContext>>();
        scopeMock
            .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<List<PaymentProviderSetting>>>>()))
            .Returns(async () =>
            {
                var callNumber = Interlocked.Increment(ref dbLoadCount);
                if (callNumber == 1)
                {
                    firstLoadEntered.TrySetResult();
                    await allowFirstLoadToFinish.Task;
                }

                return new List<PaymentProviderSetting>();
            });
        scopeMock.Setup(s => s.Complete()).Returns(true);

        var scopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopeProviderMock
            .Setup(p => p.CreateScope(
                It.IsAny<Umbraco.Cms.Core.Scoping.RepositoryCacheMode>(),
                It.IsAny<bool?>()))
            .Returns(scopeMock.Object);

        var scopeFactory = fixture.ServiceProvider.GetRequiredService<IServiceScopeFactory>();
        var extensionManager = fixture.GetService<ExtensionManager>();

        await using var manager = new PaymentProviderManager(
            extensionManager,
            scopeFactory,
            scopeProviderMock.Object,
            NullLogger<PaymentProviderManager>.Instance);

        // Start initial cache load (holds _cacheLock asynchronously while DB query is in flight)
        var initialLoadTask = manager.GetAvailableProvidersAsync();
        await firstLoadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 1. RefreshCacheAsync returns an incomplete Task immediately (never blocks caller thread)
        var refreshTask = manager.RefreshCacheAsync();
        refreshTask.IsCompleted.ShouldBeFalse();

        // 2. RefreshCacheAsync honors CancellationToken while waiting for _cacheLock
        using var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Should.ThrowAsync<OperationCanceledException>(
            () => manager.RefreshCacheAsync(cancelCts.Token));

        // 3. Once initialization finishes, pending RefreshCacheAsync completes and clears cache
        allowFirstLoadToFinish.TrySetResult();
        await initialLoadTask.WaitAsync(TimeSpan.FromSeconds(5));
        await refreshTask.WaitAsync(TimeSpan.FromSeconds(5));

        // 4. Next GetAvailableProvidersAsync triggers a fresh DB load (proving cache was cleared)
        await manager.GetAvailableProvidersAsync();
        dbLoadCount.ShouldBe(2);
    }
}
