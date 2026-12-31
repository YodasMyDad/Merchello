using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;
using Microsoft.Extensions.Options;
using Merchello.Core.Shared.Models;

namespace Merchello.Tests.Checkout;

public partial class CheckoutExpressSecurityAndParityTests
{
    /// <summary>
    /// The wallet took the money in the browser (Stripe pi_...). When the settings cannot be read the payment must be
    /// recorded or given back, as every other refusal in this method does. It must not be left behind.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task B24_WalletPaymentAlreadyTaken_SettingsUnreadable_IsRecordedOrGivenBack(bool isBasketUnreadable, bool isMember)
    {
        const string intent = "pi_b24_taken";
        var provider = new Mock<IPaymentProvider>();
        provider.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe", SupportsRefunds = true });
        provider.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition { Alias = "applepay", DisplayName = "Apple Pay", IntegrationType = PaymentIntegrationType.Widget, IsExpressCheckout = true }
        ]);
        provider.Setup(x => x.VoidPaymentAsync(intent, It.IsAny<CancellationToken>())).ReturnsAsync(PaymentVoidResult.Failure("succeeded"));
        provider.Setup(x => x.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(RefundResult.Successful("re_1", 45m));
        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, new PaymentProviderSetting { ProviderAlias = "stripe", DisplayName = "Stripe", IsEnabled = true }));
        var (basket, session) = await SeedCheckoutBasketAsync("SKU-B24", 40m);
        var member = new MemberIdentityUser(1) { Key = Guid.NewGuid() };
        if (isMember)
        {
            var customer = _fixture.CreateDataBuilder().CreateCustomer();
            customer.MemberKey = member.Key;
            basket.CustomerId = customer.Id;
        }

        await PersistBasketAndSessionAsync(basket, session);
        await _checkoutSessionService.SaveActiveExpressOrderAsync(basket.Id, intent, "stripe");

        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StoreSettingsUnavailableException("default", new TimeoutException()));
        var members = Mock.Of<IMemberManager>(x => x.GetCurrentMemberAsync() == Task.FromResult(isMember ? member : null));
        var guard = new CheckoutPaymentGuardService(
            _paymentService, _checkoutService, _checkoutSessionService, _customerService,
            _fixture.GetService<IPostPurchaseUpsellService>(), new Mock<IMediaService>().Object,
            new MediaUrlGeneratorCollection(() => []), members, _httpContextAccessor,
            NullLogger<CheckoutPaymentGuardService>.Instance, storeSettingsService: settings.Object);
        var checkout = isBasketUnreadable
            ? ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.GetService<IServiceProvider>(), settings.Object)
            : _checkoutService;
        if (isBasketUnreadable)
        {
            // A new request knows only the cookie, or the member
            _httpContextAccessor.HttpContext!.Items.Remove("merchello:Basket");
            _httpContextAccessor.HttpContext.Request.Headers.Cookie =
                isMember ? string.Empty : $"{Merchello.Core.Constants.Cookies.BasketId}={basket.Id}";
            await Should.ThrowAsync<StoreSettingsUnavailableException>(() => checkout.GetBasket(new GetBasketParameters()));
        }

        var service = new CheckoutExpressPaymentService(
            _fixture.PaymentProviderManagerMock.Object, _paymentService, _savedPaymentMethodService, _invoiceService,
            checkout, _checkoutSessionService,
            _fixture.GetService<Merchello.Core.Checkout.Services.Interfaces.IBasketCalculationService>(), _customerService,
            _fixture.GetService<Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService>(), _currencyService,
            _fixture.GetService<Merchello.Core.ExchangeRates.Services.Interfaces.IExchangeRateCache>(), members, _addressFactory,
            _fixture.GetService<Merchello.Core.Checkout.Factories.BasketFactory>(),
            _fixture.GetService<Merchello.Core.Accounting.Factories.LineItemFactory>(), guard,
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD" }), _httpContextAccessor,
            NullLogger<CheckoutExpressPaymentService>.Instance, storeSettingsService: settings.Object, lineItemService: _lineItemService);

        CheckoutApiResult? answer = null;
        Exception? thrown = null;
        try
        {
            answer = await service.ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
            {
                ProviderAlias = "stripe", MethodAlias = "applepay", PaymentToken = intent,
                CustomerData = new ExpressCheckoutCustomerDataDto
                {
                    Email = session.BillingAddress.Email!, FullName = session.BillingAddress.Name,
                    ShippingAddress = MapToExpressAddress(session.ShippingAddress), BillingAddress = MapToExpressAddress(session.BillingAddress)
                }
            });
        }
        catch (Exception ex) { thrown = ex; }

        var isRecorded = await _paymentService.GetPaymentByTransactionIdAsync(intent) != null;
        var isGivenBack = provider.Invocations.Any(x => x.Method.Name is "VoidPaymentAsync" or "RefundPaymentAsync");
        (isRecorded || isGivenBack).ShouldBeTrue($"The payment is neither recorded nor given back. Exception: {thrown}");
        thrown.ShouldBeNull();
        answer!.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>().Success.ShouldBeFalse();
    }
}
