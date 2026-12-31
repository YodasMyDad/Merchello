using Merchello.Core;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A saved card pays what a gift card leaves, while another request wants the same order. Either both pay, or neither.
/// </summary>
[Collection("Integration Tests")]
public class SavedCardWhileOrderIsBusyTests(SiteHandlersFixture fixture) : IClassFixture<SiteHandlersFixture>
{
    private int _charges;

    /// <summary>The other request comes once the gift card is redeemed, and keeps the order for longer than the limit.</summary>
    [Fact]
    public async Task NobodyComesBetweenTheGiftCardAndTheCard()
    {
        var (driver, card, gift) = await StartAsync();
        var isPaid = new TaskCompletionSource<bool>();
        Task? other = null;
        fixture.Handlers.On<PaymentCreatedNotification>(async n =>
        {
            if (other == null && n.Payment.PaymentProviderAlias == Constants.PaymentProviders.Aliases.GiftCard)
            {
                other = KeepBusyAsync(n.Payment.InvoiceId, isPaid.Task);
                await Task.Delay(500);
            }
        });

        ProcessPaymentResultDto result;
        try
        {
            result = await driver.PayAsync(card, "pay_1");
        }
        finally
        {
            isPaid.SetResult(true);
        }

        await other.ShouldNotBeNull();
        result.Success.ShouldBeTrue(result.ErrorMessage);
        _charges.ShouldBe(1);
        (await GetBalanceAsync(gift)).ShouldBe(0m);
    }

    /// <summary>The order is busy from the start. The shopper hears that nothing was charged, and can pay afterwards.</summary>
    [Fact]
    public async Task ABusyOrder_IsNotPaid_AndTheGiftCardIsNotTouched()
    {
        var (driver, card, gift) = await StartAsync();
        var isReleased = new TaskCompletionSource<bool>();
        Task? other = null;
        fixture.Handlers.On<InvoiceSavingNotification>(async n =>
        {
            other ??= KeepBusyAsync(n.Invoice.Id, isReleased.Task);
            await Task.Delay(500);
        });

        ProcessPaymentResultDto refused;
        try
        {
            refused = await driver.PayAsync(card, "pay_1");
        }
        finally
        {
            isReleased.SetResult(true);
        }

        refused.Success.ShouldBeFalse();
        refused.Status.ShouldBe("notCharged");
        refused.ErrorMessage.ShouldNotBeNull().ShouldContain("try again");
        _charges.ShouldBe(0);
        (await GetBalanceAsync(gift)).ShouldBe(40m);
        await other.ShouldNotBeNull();
        (await driver.PayAsync(card, "pay_1", refused.InvoiceId)).Success.ShouldBeTrue();
        _charges.ShouldBe(1);
        (await GetBalanceAsync(gift)).ShouldBe(0m);
    }

    private static Task KeepBusyAsync(Guid invoiceId, Task<bool> until) =>
        Together.StartRequest(() => InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, () => until));

    private async Task<(SavedCardTestDriver Driver, SavedPaymentMethod Card, GiftCard Gift)> StartAsync()
    {
        var gateway = new Mock<IPaymentProvider>();
        gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = SavedCardTestDriver.ProviderAlias, DisplayName = "Stripe", SupportsVaultedPayments = true });
        gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns(
            [new PaymentMethodDefinition { Alias = "cards", DisplayName = "Card", MethodType = PaymentMethodTypes.Cards, IntegrationType = PaymentIntegrationType.HostedFields }]);
        gateway.Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ChargeVaultedMethodRequest r, CancellationToken _) => PaymentResult.Completed($"pi_{Interlocked.Increment(ref _charges)}", r.Amount));
        var shopper = new CheckoutPaymentTestDriver(fixture);
        var driver = new SavedCardTestDriver(fixture, shopper, gateway.Object, fixture.GetService<IGiftCardService>());
        var card = await driver.StartAsync();
        var gift = await shopper.IssueGiftCardAsync(40m);
        await shopper.Sessions.SaveAppliedGiftCardsAsync(shopper.BasketId,
            [new AppliedGiftCardSessionItem { GiftCardId = gift.Id, Code = gift.Code, CurrencyCode = "USD", AppliedAmount = 40m, AvailableBalance = 40m }]);
        return (driver, card, gift);
    }

    private async Task<decimal> GetBalanceAsync(GiftCard gift)
    {
        await using var db = fixture.CreateDbContext();
        return (await db.GiftCards.AsNoTracking().SingleAsync(g => g.Id == gift.Id)).CurrentBalance;
    }
}
