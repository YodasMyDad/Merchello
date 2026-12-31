using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A gateway only recognises a repeated idempotency key when the rest of the request is the same too, and that contains
/// the invoice. So a retry after an unclear answer keeps the invoice, even though a page reload saved the basket again.
/// </summary>
[Collection("Integration Tests")]
public class SavedCardRetryTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly CheckoutPaymentTestDriver _shopper;
    private readonly SavedCardTestDriver _savedCards;
    private readonly Mock<IPaymentProvider> _gateway = new();
    private readonly List<ChargeVaultedMethodRequest> _requests = [];

    public SavedCardRetryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _shopper = new CheckoutPaymentTestDriver(fixture);
        _gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = SavedCardTestDriver.ProviderAlias,
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        _gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition { Alias = "cards", DisplayName = "Card", MethodType = PaymentMethodTypes.Cards, IntegrationType = PaymentIntegrationType.HostedFields }
        ]);
        _gateway
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ChargeVaultedMethodRequest request, CancellationToken _) =>
            {
                _requests.Add(request);
                return _requests.Count == 1
                    ? PaymentResult.TransientFailure("No answer")
                    : PaymentResult.Completed("pi_1", request.Amount);
            });
        _savedCards = new SavedCardTestDriver(fixture, _shopper, _gateway.Object);
    }

    [Theory]
    [InlineData("pay_1", CheckoutPaymentTestDriver.Postcode, true)]
    [InlineData("pay_2", CheckoutPaymentTestDriver.Postcode, false)] // Another payment
    [InlineData("pay_1", "SW1A 2AA", false)] // Another delivery, which can have another price
    public async Task Retry_AfterTheBasketWasSavedAgain_KeepsTheInvoiceOfTheSamePayment(string retryKey, string postcode, bool isSameInvoice)
    {
        var card = await _savedCards.StartAsync();
        var first = await _savedCards.PayAsync(card, "pay_1");
        first.Status.ShouldBe("unconfirmed", first.ErrorMessage);

        await _shopper.SaveAddressAsync(postcode, street: "2 High Street");
        await _savedCards.EndTheWaitAsync(first.InvoiceId);
        var retry = await _savedCards.PayAsync(card, retryKey);

        retry.Success.ShouldBeTrue(retry.ErrorMessage);
        _requests.Count.ShouldBe(2);
        (_requests[1].InvoiceId == _requests[0].InvoiceId).ShouldBe(isSameInvoice);
        var paid = await _shopper.LoadAsync(retry.InvoiceId);
        paid.Id.ShouldBe(_requests[1].InvoiceId);
        paid.Payments!.ShouldHaveSingleItem();
        paid.ShippingAddress.AddressOne.ShouldBe("2 High Street");
    }

    [Fact]
    public async Task AnotherTabSavesTheBasketAtTheSameMoment_NothingIsCharged_AndTheNextClickPays()
    {
        var card = await _savedCards.StartAsync();
        _gateway
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ChargeVaultedMethodRequest request, CancellationToken _) =>
            {
                _requests.Add(request);
                return PaymentResult.Completed("pi_1", request.Amount);
            });
        var isSavedByOtherTab = false;
        _gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(() =>
        {
            // Asked between the moment the basket is read and the moment it is saved
            if (!isSavedByOtherTab)
            {
                isSavedByOtherTab = true;
                using var db = _fixture.CreateDbContext();
                db.Baskets.ExecuteUpdate(set => set.SetProperty(b => b.ConcurrencyStamp, Guid.NewGuid().ToString()));
            }

            return [new PaymentMethodDefinition { Alias = "cards", DisplayName = "Card", MethodType = PaymentMethodTypes.Cards, IntegrationType = PaymentIntegrationType.HostedFields }];
        });

        var first = await _savedCards.PayAsync(card, "pay_1");

        isSavedByOtherTab.ShouldBeTrue();
        first.Status.ShouldBe("notCharged", first.ErrorMessage);
        first.IsPaymentAttemptOver.ShouldBeFalse(); // The page keeps the key
        _requests.ShouldBeEmpty();
        // Otherwise the next click takes the basket for priced, and the fee of this payment method is missing
        (await _shopper.Sessions.GetSessionAsync(_shopper.BasketId)).SelectedPaymentMethodAlias.ShouldBeNull();
        var second = await _savedCards.PayAsync(card, "pay_1");
        second.Success.ShouldBeTrue(second.ErrorMessage);
        _requests.ShouldHaveSingleItem();
    }
}
