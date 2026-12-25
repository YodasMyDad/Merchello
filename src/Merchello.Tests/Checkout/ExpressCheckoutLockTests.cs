using System.Reflection;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>What an express payment does while its invoice is locked, and what it does before and after.</summary>
[Collection("Integration Tests")]
public class ExpressCheckoutLockTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string Alias = "stripe";
    private readonly Mock<IPaymentProvider> _gateway = new();
    private readonly Mock<IPostPurchaseUpsellService> _offers = new();

    /// <summary>The offers have a lock of their own, and somebody who has that one waits for the invoice.</summary>
    [Fact]
    public async Task OffersAfterThePayment_AreLookedUpWhenTheInvoiceIsFree()
    {
        var driver = new CheckoutPaymentTestDriver(fixture);
        await driver.StartCheckoutAsync();
        UseGateway();
        _gateway
            .Setup(p => p.ProcessExpressCheckoutAsync(It.IsAny<ExpressCheckoutRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExpressCheckoutRequest request, CancellationToken _) => ExpressCheckoutResult.Completed("txn_1", request.Amount));
        var isInvoiceFree = new List<bool>();
        _offers
            .Setup(o => o.InitializePostPurchaseAsync(It.IsAny<InitializePostPurchaseParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InitializePostPurchaseParameters parameters, CancellationToken _) =>
            {
                isInvoiceFree.Add(InvoicePaymentLocks.GetLock(parameters.InvoiceId).CurrentCount == 1);
                return Core.Shared.OperationResult<bool>.Ok(true);
            });
        var address = new ExpressCheckoutAddressDto { AddressOne = "1 High Street", TownCity = "London", PostalCode = CheckoutPaymentTestDriver.Postcode, CountryCode = "GB" };

        var result = await CreateService().ProcessExpressCheckoutAsync(new ExpressCheckoutRequestDto
        {
            ProviderAlias = Alias,
            MethodAlias = "applepay",
            PaymentToken = "tok_applepay",
            CustomerData = new ExpressCheckoutCustomerDataDto
            {
                Email = CheckoutPaymentTestDriver.Email,
                FullName = "Test Shopper",
                ShippingAddress = address,
                BillingAddress = address
            }
        });

        var response = result.Payload.ShouldBeOfType<ExpressCheckoutResponseDto>();
        response.Success.ShouldBeTrue(response.ErrorMessage);
        response.HasPostPurchaseOffers.ShouldBeTrue();
        response.RedirectUrl.ShouldNotBeNull().ShouldContain("post-purchase");
        isInvoiceFree.ShouldBe([true]);
    }

    /// <summary>
    /// One request gives a payment back while it has the invoice, another one does the same without it. Today the basket
    /// lock keeps two such requests apart, so this calls the step itself.
    /// </summary>
    [Fact]
    public async Task GivingTheSamePaymentBackTwice_FromInsideAndOutsideTheInvoiceLock_BothFinish()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        UseGateway();
        _gateway.Setup(p => p.VoidPaymentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new PaymentVoidResult { Success = true });
        var invoiceId = Guid.NewGuid();
        var service = CreateService();
        var hasInvoice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inside = Together.StartRequest(() => InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            hasInvoice.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(1)); // Long enough for the other one to get as far as it can
            await GiveBackAsync();
            return true;
        }));
        await hasInvoice.Task;
        var outside = Together.StartRequest(async () =>
        {
            await GiveBackAsync();
            return true;
        });

        await Together.ShouldFinishAsync(("inside", inside), ("outside", outside));

        async Task GiveBackAsync()
        {
            var method = typeof(CheckoutExpressPaymentService).GetMethod("TryCompensateFailedExpressPaymentAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var provider = await fixture.PaymentProviderManagerMock.Object.GetProviderAsync(Alias);
            await (Task)method.Invoke(service, [provider, "txn_1", "test", false, null, invoiceId, false])!;
        }
    }

    private void UseGateway()
    {
        _gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = Alias, DisplayName = "Stripe" });
        _gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition { Alias = "applepay", DisplayName = "Apple Pay", IntegrationType = PaymentIntegrationType.Widget, IsExpressCheckout = true }
        ]);
        fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(Alias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(_gateway.Object, new PaymentProviderSetting { ProviderAlias = Alias, DisplayName = "Stripe", IsEnabled = true }));
    }

    private CheckoutExpressPaymentService CreateService()
    {
        var members = Mock.Of<IMemberManager>();
        var guard = ActivatorUtilities.CreateInstance<CheckoutPaymentGuardService>(
            fixture.ServiceProvider, _offers.Object, Mock.Of<IMediaService>(), new MediaUrlGeneratorCollection(() => []), members, fixture.MockHttpContext,
            NullLogger<CheckoutPaymentGuardService>.Instance);
        return ActivatorUtilities.CreateInstance<CheckoutExpressPaymentService>(fixture.ServiceProvider, members, guard, fixture.MockHttpContext);
    }
}
