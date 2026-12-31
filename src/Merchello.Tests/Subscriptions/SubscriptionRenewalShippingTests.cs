using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// A renewal charges what the shopper was shown: the product and its delivery, also after a change of quantity or address.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionRenewalShippingTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionRenewalShippingTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        SetShippingTax(ShippingTaxConfigurationResult.Proportional());
    }

    [Fact]
    public async Task ProvisionPhysicalSubscription_ProviderRequest_IncludesRecurringShipping()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var invoice = await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, quantity: 2);

        var subscription = await site.SubscribeAsync(invoice);

        var request = site.Created.ShouldHaveSingleItem();
        request.UnitAmount.ShouldBe(10m);
        request.Quantity.ShouldBe(2);
        request.ShippingAmount.ShouldBe(4m);
        request.RenewalTotal.ShouldBe(24m);
        subscription.GetRenewalShipping()!.Amount.ShouldBe(4m);
        await ShouldShowAsync(site, subscription, total: 24m, shipping: 4m, isFree: false);
    }

    [Fact]
    public async Task ProvisionPhysicalSubscription_PlanWithFreeRenewalShipping_ChargesNoShipping()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var invoice = await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, hasFreeRenewalShipping: true);

        var subscription = await site.SubscribeAsync(invoice);

        var request = site.Created.ShouldHaveSingleItem();
        request.ShippingAmount.ShouldBeNull();
        request.RenewalTotal.ShouldBe(10m);
        await ShouldShowAsync(site, subscription, total: 10m, shipping: null, isFree: true);
    }

    [Fact]
    public async Task APriceManagedAtTheProvider_NeverGetsShippingOnTop()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var invoice = await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, stripePriceId: "price_1");

        var subscription = await site.SubscribeAsync(invoice);

        var request = site.Created.ShouldHaveSingleItem();
        request.ProviderPlanId.ShouldBe("price_1");
        request.ShippingAmount.ShouldBeNull();
        request.UnitAmount.ShouldBe(10m);
        await ShouldShowAsync(site, subscription, total: 10m, shipping: null, isFree: false);
    }

    [Fact]
    public async Task AProviderThatDoesNotKnowShipping_GetsTheWholeRenewalAsItsPrice_AndNeverALaterChangeItCannotBill()
    {
        var site = new SubscriptionRenewalTestHost(_fixture)
        {
            Capabilities = new SubscriptionProviderCapabilities { SupportsSubscriptions = true, SupportsQuantityChange = true }
        };
        var invoice = await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, quantity: 2);

        var subscription = await site.SubscribeAsync(invoice);

        var request = site.Created.ShouldHaveSingleItem();
        request.UnitAmount.ShouldBe(24m);
        request.Quantity.ShouldBe(1);
        request.ShippingAmount.ShouldBeNull();
        subscription.Amount.ShouldBe(10m);
        subscription.Quantity.ShouldBe(2);

        var change = await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3);
        change.Success.ShouldBeFalse();
        (await site.GetSubscriptionAsync(invoice)).Quantity.ShouldBe(2);
        await ShouldShowAsync(site, subscription, total: 24m, shipping: 4m, isFree: false);
    }

    /// <summary>
    /// One amount everywhere, in every kind of store. The expected amounts are worked out by hand.
    /// </summary>
    [Theory]
    // Prices with tax: 12.00 contains 2.00, delivery 6.00 contains 1.00
    [InlineData(true, true, false, null, 12, 6, 18, 3)]
    // Net prices: 10.00 + 2.00, delivery 5.00 + 1.00
    [InlineData(false, false, false, null, 10, 5, 18, 3)]
    // Net prices with delivery prices that include tax
    [InlineData(false, true, false, null, 10, 6, 18, 3)]
    // Tax exempt: 12.00 / 1.2, delivery 6.00 / 1.2
    [InlineData(true, true, true, null, 12, 6, 15, 0)]
    [InlineData(false, false, true, null, 10, 5, 15, 0)]
    // 1 EUR = 0.80 GBP: delivery 5.00 GBP = 6.25 EUR, with tax 7.50
    [InlineData(false, false, false, 0.8, 10, 5, 19.5, 3.25)]
    public async Task WhatIsShownChargedAndInvoiced_IsTheSame(
        bool pricesIncludeTax,
        bool shippingIncludesTax,
        bool isTaxExempt,
        double? exchangeRate,
        double price,
        double deliveryCost,
        double expectedTotal,
        double expectedTax)
    {
        SetShippingTax(ShippingTaxConfigurationResult.FixedRate(20m));
        var site = new SubscriptionRenewalTestHost(_fixture, new MerchelloSettings
        {
            PricesIncludeTax = pricesIncludeTax,
            ShippingPricesIncludeTax = shippingIncludesTax
        });
        if (exchangeRate.HasValue)
        {
            _fixture.SetExchangeRate("EUR", "GBP", (decimal)exchangeRate.Value);
        }

        var invoice = await site.CreateOrderAsync(
            price: (decimal)price,
            deliveryCost: (decimal)deliveryCost,
            taxRate: 20m,
            isTaxExempt: isTaxExempt,
            currency: exchangeRate.HasValue ? "EUR" : "GBP",
            pricingExchangeRate: (decimal?)exchangeRate);
        var subscription = await site.SubscribeAsync(invoice);

        var detail = await site.Subscriptions.GetDetailByIdAsync(subscription.Id);
        detail!.RenewalTotal.ShouldBe((decimal)expectedTotal);
        site.BilledAtProvider.ShouldBe((decimal)expectedTotal);
        foreach (var charged in new[] { site.BilledAtProvider, (decimal?)null })
        {
            var renewal = await site.RenewAsync(subscription, charged, quantity: 1);
            renewal.Total.ShouldBe((decimal)expectedTotal);
            renewal.Tax.ShouldBe((decimal)expectedTax);
            var order = renewal.Orders!.Single();
            var isGross = renewal.PricesIncludeTax;
            (order.LineItems!.Sum(li => li.Amount * li.Quantity) + order.ShippingCost + (isGross ? 0m : renewal.Tax)).ShouldBe(renewal.Total);
        }
    }

    [Fact]
    public async Task ShippingSharedWithOtherProducts_ChargesOnlyTheSubscribedProduct()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var invoice = await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, otherProductPrice: 50m, otherShippingCost: 9m);

        await site.SubscribeAsync(invoice);

        // The flat rate for the renewal parcel, not the 13.00 of the whole first order
        site.Created.ShouldHaveSingleItem().ShippingAmount.ShouldBe(4m);
    }

    [Fact]
    public async Task AnOrderFromBeforeTheTermsWereKept_NeverChargesShippingOnRenewal()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var invoice = await site.CreateOrderAsync(price: 10m, deliveryCost: 4m);
        await RemoveTermsAsync(invoice.Id);

        var subscription = await site.SubscribeAsync(invoice);

        site.Created.ShouldHaveSingleItem().RenewalTotal.ShouldBe(10m);
        subscription.GetRenewalShipping().ShouldBeNull();
        await ShouldShowAsync(site, subscription, total: 10m, shipping: null, isFree: false);

        // Its quantity still changes at the provider as before
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeTrue();
        site.QuantityUpdates.ShouldBe([3]);
        site.AmountUpdates.ShouldBeEmpty();
        (await site.RenewAsync(subscription, 30m, quantity: 3)).Total.ShouldBe(30m);
    }

    [Fact]
    public async Task AChangeOfQuantity_ChangesTheAmountAtTheProvider()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));

        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeTrue();

        site.QuantityUpdates.ShouldBeEmpty();
        site.AmountUpdates.ShouldHaveSingleItem().RenewalTotal.ShouldBe(34m);
        await ShouldShowAsync(site, subscription, total: 34m, shipping: 4m, isFree: false);

        // The provider bills one amount, so its quantity of 1 says nothing
        var renewal = await site.RenewAsync(subscription, 34m, quantity: 1);
        renewal.Orders!.Single().LineItems!.Single().Quantity.ShouldBe(3);
        await ShouldShowAsync(site, subscription, total: 34m, shipping: 4m, isFree: false);
    }

    [Fact]
    public async Task AChangeTheProviderRefuses_ChangesNothing()
    {
        var site = new SubscriptionRenewalTestHost(_fixture) { OnUpdateAmount = _ => ProviderSubscriptionResult.Failed("No") };
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));

        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeFalse();

        await ShouldShowAsync(site, subscription, total: 14m, shipping: 4m, isFree: false);
    }

    [Fact]
    public async Task AChangeWithoutAClearAnswer_CountsOnceTheNewAmountIsCharged()
    {
        var site = new SubscriptionRenewalTestHost(_fixture) { OnUpdateAmount = _ => ProviderSubscriptionResult.Unknown("No answer.") };
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));

        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeFalse();

        // It is not known, so the old amount stays, and nobody is asked to approve anything
        await ShouldShowAsync(site, subscription, total: 14m, shipping: 4m, isFree: false);
        await StatusAsync(site, subscription, "P-1");
        await ShouldShowAsync(site, subscription, total: 14m, shipping: 4m, isFree: false);

        (await site.RenewAsync(subscription, 34m, quantity: 1)).Orders!.Single().LineItems!.Single().Quantity.ShouldBe(3);
        await ShouldShowAsync(site, subscription, total: 34m, shipping: 4m, isFree: false);
    }

    [Fact]
    public async Task ChangingBackAfterAnUnclearAnswer_TellsTheProviderTheOldAmount()
    {
        var site = new SubscriptionRenewalTestHost(_fixture) { OnUpdateAmount = _ => ProviderSubscriptionResult.Unknown("No answer.") };
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3);

        site.OnUpdateAmount = request => ProviderSubscriptionResult.Succeeded(request.ProviderSubscriptionId, SubscriptionStatus.Active);
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 1)).Success.ShouldBeTrue();

        site.AmountUpdates.Select(u => u.RenewalTotal).ShouldBe([34m, 14m]);
        await ShouldShowAsync(site, subscription, total: 14m, shipping: 4m, isFree: false);
    }

    [Fact]
    public async Task AnAddressWithAnotherRate_ChangesTheAmountAtTheProvider()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await SetCostAsync(site, "FR", 9m);

        var result = await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR"), confirmedTotal: 19m);

        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        site.AmountUpdates.ShouldHaveSingleItem().RenewalTotal.ShouldBe(19m);
        await ShouldShowAsync(site, subscription, total: 19m, shipping: 9m, isFree: false);
    }

    // Yen have no decimals
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACurrencyWithoutDecimals_IsWholeEverywhere(bool pricesIncludeTax)
    {
        SetShippingTax(ShippingTaxConfigurationResult.FixedRate(10m));
        var site = new SubscriptionRenewalTestHost(
            _fixture, new MerchelloSettings { PricesIncludeTax = pricesIncludeTax, ShippingPricesIncludeTax = pricesIncludeTax });
        _fixture.SetExchangeRate("JPY", "GBP", 0.0053m);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(
            price: 1999m, deliveryCost: 4.99m, taxRate: 10m, quantity: 3, currency: "JPY", pricingExchangeRate: 0.0053m, total: 7000m));

        var billed = site.BilledAtProvider;
        billed.ShouldBe(decimal.Truncate(billed));
        (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!.RenewalTotal.ShouldBe(billed);
        var renewal = await site.RenewAsync(subscription, billed);
        renewal.Total.ShouldBe(billed);
        renewal.Tax.ShouldBe(decimal.Truncate(renewal.Tax));
        var order = renewal.Orders!.Single();
        (order.LineItems!.Sum(li => li.Amount * li.Quantity) + order.ShippingCost + (renewal.PricesIncludeTax ? 0m : renewal.Tax))
            .ShouldBe(renewal.Total);
    }

    [Fact]
    public async Task ACorrectedStreet_NeverChangesThePrice_AlsoWhenTheStoreRaisedItsRates()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await SetCostAsync(site, "GB", 8m);

        (await site.Subscriptions.UpdateShippingAddressAsync(subscription.Id, SubscriptionRenewalTestHost.Address())).Success.ShouldBeTrue();

        site.AmountUpdates.ShouldBeEmpty();
        await ShouldShowAsync(site, subscription, total: 14m, shipping: 4m, isFree: false);
        (await site.GetAllSubscriptionsAsync()).Single().ShippingAddress!.AddressOne.ShouldBe("2 New Street");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeTheBuyerMustApprove_CountsOnlyOnceTheProviderReportsOrChargesIt(bool isReported)
    {
        var site = new SubscriptionRenewalTestHost(_fixture)
        {
            OnUpdateAmount = r => ProviderSubscriptionResult.Succeeded(
                r.ProviderSubscriptionId, SubscriptionStatus.Active, providerPlanId: "P-NEW", approvalRedirectUrl: "https://www.paypal.com/approve")
        };
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));
        await SetCostAsync(site, "FR", 9m);

        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR"), confirmedTotal: 19m)).Success.ShouldBeTrue();

        // Until then the old amount is charged and the parcel goes to the old address
        await ShouldShowAsync(site, subscription, total: 14m, shipping: 4m, isFree: false, pendingTotal: 19m);
        (await site.RenewAsync(subscription, 14m)).ShippingAddress.CountryCode.ShouldBe("GB");
        await StatusAsync(site, subscription, "P-OLD");
        await ShouldShowAsync(site, subscription, total: 14m, shipping: 4m, isFree: false, pendingTotal: 19m);

        if (isReported)
        {
            await StatusAsync(site, subscription, "P-NEW");
            await ShouldShowAsync(site, subscription, total: 19m, shipping: 9m, isFree: false);
        }

        var renewal = await site.RenewAsync(subscription, 19m);
        renewal.ShippingAddress.CountryCode.ShouldBe("FR");
        renewal.Orders!.Single().ShippingCost.ShouldBe(9m);
        await ShouldShowAsync(site, subscription, total: 19m, shipping: 9m, isFree: false);
    }

    [Fact]
    public async Task AnUpdateEvent_DoesNotEndADunningState()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync());
        await site.Subscriptions.ProcessPaymentFailedWebhookAsync(
            SubscriptionRenewalTestHost.ProviderAlias,
            new SubscriptionWebhookData { ProviderSubscriptionId = subscription.ProviderSubscriptionId });

        await StatusAsync(site, subscription, "P-1");

        (await site.GetAllSubscriptionsAsync()).Single().Status.ShouldBe(SubscriptionStatus.PastDue);
    }

    [Fact]
    public void ARealSite_KeepsTheTermsWithEveryNewOrder() =>
        StartupSourceReader.ReadAllRegistrationSources().ShouldContain(
            "builder.AddNotificationAsyncHandler<InvoiceSavingNotification, Core.Subscriptions.Handlers.SubscriptionRenewalQuoteHandler>();");

    private static async Task StatusAsync(SubscriptionRenewalTestHost site, Subscription subscription, string planId) =>
        (await site.Subscriptions.ProcessStatusWebhookAsync(
            SubscriptionRenewalTestHost.ProviderAlias,
            new SubscriptionWebhookData
            {
                ProviderSubscriptionId = subscription.ProviderSubscriptionId,
                ProviderPlanId = planId,
                Quantity = 1,
                KeepsStatus = true
            },
            SubscriptionStatus.Active)).Success.ShouldBeTrue();

    private static async Task ShouldShowAsync(
        SubscriptionRenewalTestHost site,
        Subscription subscription,
        decimal total,
        decimal? shipping,
        bool isFree,
        decimal? pendingTotal = null)
    {
        var shown = (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!;
        shown.RenewalTotal.ShouldBe(total);
        (await site.GetAllSubscriptionsAsync()).Single(s => s.Id == subscription.Id).GetRenewalTotal().ShouldBe(total); // In the emails
        shown.EstimatedShippingCost.ShouldBe(shipping);
        shown.HasFreeRenewalShipping.ShouldBe(isFree);
        shown.PendingRenewalTotal.ShouldBe(pendingTotal);
    }

    private async Task SetCostAsync(SubscriptionRenewalTestHost site, string countryCode, decimal cost)
    {
        await using var db = _fixture.CreateDbContext();
        var option = await db.ShippingOptions.FindAsync(site.Delivery.Id);
        option!.SetShippingCosts([.. option.ShippingCosts, new() { CountryCode = countryCode, Cost = cost }]);
        await db.SaveChangesAsync();
    }

    private async Task RemoveTermsAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        foreach (var line in db.LineItems.Where(li => li.Order!.InvoiceId == invoiceId))
        {
            line.ExtendedData = new Dictionary<string, object>(line.ExtendedData);
            line.ExtendedData.Remove(Constants.ExtendedDataKeys.SubscriptionRenewalShipping);
        }

        await db.SaveChangesAsync();
    }

    private void SetShippingTax(ShippingTaxConfigurationResult configuration) =>
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(configuration);
}
