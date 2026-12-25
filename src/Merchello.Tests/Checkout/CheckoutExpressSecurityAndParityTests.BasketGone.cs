using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

public partial class CheckoutExpressSecurityAndParityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Widget_BasketIsGoneWhileItStarts_MakesNoSecondOrder(bool isPaid)
    {
        var (checkout, basket, paidId) = await StartWithBasketGoneAsync("SKU-GONE-W" + isPaid, isPaid, "paypal", isExpress: false);

        var result = (await CreateExpressService(checkoutService: checkout)
            .CreateWidgetOrderAsync("paypal", new CreateWidgetOrderDto { MethodAlias = "paypal", AcceptedTerms = true }))
            .Payload.ShouldBeOfType<CreateWidgetOrderResultDto>();

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldNotContain("may have been charged");
        if (isPaid)
        {
            result.InvoiceId.ShouldBe(paidId);
            result.ErrorMessage.ShouldBe("This order has already been completed.");
        }

        (await _fixture.DbContext.Baskets.CountAsync()).ShouldBe(0);
        (await _fixture.DbContext.Invoices.CountAsync(i => i.BasketId == basket.Id)).ShouldBe(isPaid ? 1 : 0);
    }

    [Fact]
    public async Task Express_BasketCleanedUpWhileItStarts_ChargesNothing_AndSaysSo()
    {
        var (checkout, basket, _) = await StartWithBasketGoneAsync("SKU-GONE-E", isPaid: false, "stripe", isExpress: true);
        var session = await _checkoutSessionService.GetSessionAsync(basket.Id);

        var result = (await CreateExpressService(checkoutService: checkout).ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = "stripe",
            MethodAlias = "paypal",
            PaymentToken = "pm_not_charged_yet",
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = "express@example.com",
                FullName = "Express Tester",
                ShippingAddress = MapToExpressAddress(session.ShippingAddress),
                BillingAddress = MapToExpressAddress(session.BillingAddress)
            }
        })).Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldNotContain("may have been charged");
        (await _fixture.DbContext.Invoices.CountAsync(i => i.BasketId == basket.Id)).ShouldBe(0);
    }

    /// <summary>A basket that is deleted just before it is saved, because it was paid or cleaned up.</summary>
    private async Task<(ICheckoutService Checkout, Basket Basket, Guid? PaidId)> StartWithBasketGoneAsync(string sku, bool isPaid, string alias, bool isExpress)
    {
        var provider = new Mock<IPaymentProvider>();
        provider.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata { Alias = alias, DisplayName = alias });
        provider.Setup(x => x.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition { Alias = "paypal", DisplayName = "PayPal", IntegrationType = PaymentIntegrationType.Widget, IsExpressCheckout = isExpress }
        ]);
        _fixture.PaymentProviderManagerMock.Setup(x => x.GetProviderAsync(alias, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                provider.Object, new PaymentProviderSetting { ProviderAlias = alias, DisplayName = alias, IsEnabled = true }));
        var (basket, session) = await SeedCheckoutBasketAsync(sku, 40m);
        await PersistBasketAndSessionAsync(basket, session);
        Guid? paidId = null;
        if (isPaid)
        {
            var data = _fixture.CreateDataBuilder();
            var paid = data.CreateInvoiceWithOrders(1, 1, 40m);
            paid.BasketId = basket.Id;
            data.CreatePayment(paid);
            await data.SaveChangesAsync();
            paidId = paid.Id;
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var attribution = new Mock<IOrderAttributionService>();
        attribution.Setup(x => x.ApplyToBasket(It.IsAny<Basket>())).Callback(() => _fixture.DbContext.Baskets.ExecuteDelete());
        return (ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.GetService<IServiceProvider>(), attribution.Object), basket, paidId);
    }
}
