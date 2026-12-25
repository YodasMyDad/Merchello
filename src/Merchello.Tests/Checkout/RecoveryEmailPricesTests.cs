using System.Globalization;
using Merchello.Core;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A reminder about a forgotten cart shows the prices of the checkout, and its rows lead to the total.
/// </summary>
[Collection("Integration Tests")]
public class RecoveryEmailPricesTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, false, false, "GBP", new[] { 24.00, 10.50 }, "Subtotal,Discount,Shipping", 37.05)]
    [InlineData(false, false, false, "GBP", new[] { 20.00, 10.00 }, "Subtotal,Discount,Shipping,Tax", 37.05)]
    [InlineData(false, true, false, "GBP", new[] { 20.00, 10.00 }, "Subtotal,Discount,Shipping", 32.00)]
    [InlineData(true, false, true, "GBP", new[] { 20.00, 10.00 }, "Subtotal,Discount,Shipping", 32.00)]
    [InlineData(true, false, false, "EUR", new[] { 72.00, 21.00 }, "Subtotal,Discount,Shipping", 95.70)]
    public async Task Rows_AreThoseOfTheCheckout_AndAddUp(
        bool showsTax, bool isGross, bool isExempt, string currency, double[] lines, string rows, double total)
    {
        var notification = await SendAsync(showsTax, isGross, isExempt, currency, MixedTaxBasisStore.PercentageCode, delivery: 5m);

        notification.LineItems.Select(l => Read(l.FormattedLineTotal)).ShouldBe(lines.Select(l => (decimal)l), ignoreOrder: true);
        notification.LineItems.ShouldAllBe(l => l.LineTotal == Read(l.FormattedLineTotal) && l.UnitPrice * l.Quantity == l.LineTotal);
        string.Join(',', notification.TotalRows.Select(r => r.Label)).ShouldBe(rows);
        Read(notification.TotalRows[0].FormattedAmount).ShouldBe(notification.LineItems.Sum(l => l.LineTotal));
        notification.TotalRows.Sum(r => Read(r.FormattedAmount)).ShouldBe((decimal)total);
        Read(notification.FormattedTotal).ShouldBe((decimal)total);
        notification.BasketTotal.ShouldBe((decimal)total);
    }

    [Fact]
    public async Task ItemsThatAreTheTotal_NeedNoRows()
    {
        var notification = await SendAsync(showsTax: true, isGross: false, isExempt: false, "GBP", code: null, delivery: 0m);

        notification.TotalRows.ShouldBeEmpty();
        notification.LineItems.Sum(l => l.LineTotal).ShouldBe(34.50m);
        Read(notification.FormattedTotal).ShouldBe(34.50m);
    }

    [Theory]
    [InlineData(false, 31.05)]
    [InlineData(true, 34.50)]
    public async Task CodeIsTheLastStep_TheTotalIsThatOfTheCart(bool isRemovedAgain, double total)
    {
        var notification = await SendAsync(
            showsTax: true, isGross: false, isExempt: false, "GBP", code: null, delivery: 0m,
            lastStep: async basket =>
            {
                var discounts = fixture.GetService<ICheckoutDiscountService>();
                var changed = await discounts.ApplyDiscountCodeAsync(basket, MixedTaxBasisStore.PercentageCode, "GB");
                changed.Success.ShouldBeTrue();
                if (isRemovedAgain)
                {
                    await SaveAsync(changed.ResultObject!);
                    var discount = await fixture.DbContext.Discounts.AsNoTracking().SingleAsync(d => d.Code == MixedTaxBasisStore.PercentageCode);
                    changed = await discounts.RemovePromotionalDiscountAsync(changed.ResultObject!, discount.Id, "GB");
                    changed.Success.ShouldBeTrue();
                }

                await SaveAsync(changed.ResultObject!);
            });

        notification.BasketTotal.ShouldBe((decimal)total);
        Read(notification.FormattedTotal).ShouldBe((decimal)total);
        (notification.LineItems.Sum(l => l.LineTotal) + notification.TotalRows.Skip(1).Sum(r => Read(r.FormattedAmount))).ShouldBe((decimal)total);
    }

    /// <summary>What the checkout does after a change of the cart.</summary>
    private async Task SaveAsync(Basket basket)
    {
        await fixture.GetService<ICheckoutService>().SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<CheckoutAbandonedFirstNotification> SendAsync(
        bool showsTax, bool isGross, bool isExempt, string currency, string? code, decimal delivery, Func<Basket, Task>? lastStep = null)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(fixture, "GBP", isGross, listPricesIncludeTax: null, listPrice: 10m, storePrice: 10m, delivery: delivery);
        var settings = fixture.GetService<IOptions<MerchelloSettings>>();
        var before = settings.Value.DisplayPricesIncTax;
        settings.Value.DisplayPricesIncTax = showsTax;
        try
        {
            fixture.SetExchangeRate("GBP", "EUR", 2m);
            fixture.SetExchangeRate("EUR", "GBP", 0.5m);
            store.SetShippingPricesIncludeTax(isGross);
            var basket = await store.FillBasketAsync(isExempt ? store.ExemptBuyer : store.Buyer, 2, 1, code, delivery, currency);
            await store.SaveAsync(basket);
            CheckoutAbandonedFirstNotification? sent = null;
            var publisher = new Mock<IMerchelloNotificationPublisher>();
            publisher.Setup(x => x.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()))
                .Callback<CheckoutAbandonedFirstNotification, CancellationToken>((n, _) => sent = n)
                .Returns(Task.CompletedTask);
            var service = new AbandonedCheckoutService(
                fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                publisher.Object,
                Options.Create(new AbandonedCheckoutSettings()),
                settings,
                NullLogger<AbandonedCheckoutService>.Instance,
                currencyService: fixture.GetService<ICurrencyService>(),
                exchangeRateCache: fixture.GetService<IExchangeRateCache>(),
                taxProviderManager: fixture.TaxProviderManagerMock.Object);
            await service.TrackCheckoutActivityAsync(basket, "trade@example.com");
            if (lastStep != null)
            {
                await lastStep(basket);
            }

            await fixture.DbContext.AbandonedCheckouts.ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, AbandonedCheckoutStatus.Abandoned)
                .SetProperty(c => c.DateAbandoned, DateTime.UtcNow.AddDays(-1)));

            await service.SendScheduledRecoveryEmailsAsync();

            return sent.ShouldNotBeNull();
        }
        finally
        {
            settings.Value.DisplayPricesIncTax = before;
        }
    }

    /// <summary>Reads "£24.00" and "24,00 €".</summary>
    private static decimal Read(string amount) =>
        decimal.Parse(string.Concat(amount.Replace(',', '.').Where(c => char.IsAsciiDigit(c) || c is '.' or '-')), CultureInfo.InvariantCulture);
}
