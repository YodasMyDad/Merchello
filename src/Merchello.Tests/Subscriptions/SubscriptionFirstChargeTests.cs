using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Services;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// A basket with a subscription and a one-off product, also with a trial and a discount code: what checkout shows is what
/// is charged first, and what the provider charges on every renewal.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionFirstChargeTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, 0, false, null)]
    [InlineData(true, 0, false, MixedTaxBasisStore.PercentageCode)]
    [InlineData(true, 14, false, null)]
    [InlineData(true, 14, false, MixedTaxBasisStore.PercentageCode)]
    [InlineData(true, 14, true, null)]
    [InlineData(true, 14, true, MixedTaxBasisStore.PercentageCode)]
    [InlineData(false, 0, false, null)]
    [InlineData(false, 0, false, MixedTaxBasisStore.PercentageCode)]
    [InlineData(false, 14, false, null)]
    [InlineData(false, 14, false, MixedTaxBasisStore.PercentageCode)]
    [InlineData(false, 14, true, null)]
    [InlineData(false, 14, true, MixedTaxBasisStore.PercentageCode)]
    public async Task WhatCheckoutShows_IsTheFirstCharge_AndEveryRenewal(
        bool pricesIncludeTax, int trialDays, bool isFreeUntilThen, string? discountCode)
    {
        using var store = await MixedTaxBasisStore.CreateAsync(
            fixture, "GBP", pricesIncludeTax, pricesIncludeTax, listPrice: 12.35m, storePrice: 7.77m, delivery: 5m);
        var settings = fixture.GetService<IOptions<MerchelloSettings>>().Value;
        var site = new SubscriptionRenewalTestHost(fixture, settings);
        var plan = await CreatePlanAsync(store.ListProduct.ProductRootId, trialDays, isFreeUntilThen);

        var checkout = fixture.GetService<ICheckoutService>();
        var basket = checkout.CreateBasket("GBP");
        basket.CustomerId = store.Buyer.Id;
        basket.BillingAddress = MixedTaxBasisStore.CreateAddress(store.Buyer.Email);
        basket.ShippingAddress = MixedTaxBasisStore.CreateAddress(store.Buyer.Email);
        var subscribed = checkout.CreateLineItem(store.ListProduct, 2);
        subscribed.ApplyResolvedSellingPlanMetadata(new ResolvedProductSellingPlan
        {
            IsSubscription = true,
            SellingPlanId = plan.Id,
            SellingPlanName = plan.Name,
            BillingInterval = plan.BillingInterval,
            PricingAdjustmentType = plan.PricingAdjustmentType,
            PricingAdjustmentValue = plan.PricingAdjustmentValue,
            TrialDays = trialDays,
            IsZeroUpfrontTrial = isFreeUntilThen
        });
        await checkout.AddToBasketAsync(basket, subscribed, "GB");
        await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(store.StoreProduct, 3), "GB");
        if (discountCode != null)
        {
            await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
            var discounted = await fixture.GetService<ICheckoutDiscountService>().ApplyDiscountCodeAsync(basket, discountCode, "GB");
            discounted.Success.ShouldBeTrue(string.Join("; ", discounted.Messages.Select(m => m.Message)));
            basket = discounted.ResultObject!;
        }

        await store.CalculateAsync(basket, delivery: 5m);
        await store.SaveAsync(basket);

        var sessions = new Mock<ICheckoutSessionService>();
        sessions.Setup(s => s.GetSessionAsync(basket.Id, It.IsAny<CancellationToken>())).ReturnsAsync(store.CreateSession(basket));
        var shown = await new CheckoutDtoMapper(
            fixture.GetService<IStorefrontContextService>(),
            fixture.GetService<ICurrencyService>(),
            fixture.GetService<IOptions<MerchelloSettings>>(),
            checkoutService: checkout,
            checkoutSessionService: sessions.Object,
            renewalQuoteService: site.Quotes).MapBasketToDtoAsync(
                basket,
                new StorefrontDisplayContext("GBP", "£", 2, 1m, "GBP", pricesIncludeTax, "GB", null, true, 20m, ShippingTaxMode.FixedRate));

        var invoiceId = (await store.CheckOutAsync(basket)).Id;
        await using (var db = fixture.CreateDbContext())
        {
            var saved = await db.Invoices.Include(i => i.Orders!).ThenInclude(o => o.LineItems).AsSplitQuery().SingleAsync(i => i.Id == invoiceId);
            await site.Quotes.RecordOnInvoiceAsync(saved);
            await db.SaveChangesAsync();
        }

        var invoice = await site.LoadInvoiceAsync(invoiceId);
        invoice.Total.ShouldBe(shown.Total);
        var subscription = await site.SubscribeAsync(invoice);

        var row = shown.LineItems.Single(li => li.IsSubscription);
        var renewalTotal = row.RenewalTotal.ShouldNotBeNull();
        // 12.35 less 10% for two, and 5.00 delivery with 20% tax. The code and the other product are for the first order only.
        renewalTotal.ShouldBe(pricesIncludeTax ? 22.24m + 6m : (13.34m * 2) + 6m);
        site.BilledAtProvider.ShouldBe(renewalTotal);
        (site.Created.Single().TrialDays ?? 0).ShouldBe(trialDays);
        (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!.RenewalTotal.ShouldBe(renewalTotal);

        var renewal = await site.RenewAsync(subscription, renewalTotal);
        renewal.Total.ShouldBe(renewalTotal);
        var order = renewal.Orders!.Single();
        order.Status.ShouldBe(OrderStatus.ReadyToFulfill);
        order.LineItems!.Single().Quantity.ShouldBe(2);
    }

    private async Task<SellingPlan> CreatePlanAsync(Guid productRootId, int trialDays, bool isFreeUntilThen)
    {
        var group = new SellingPlanGroup { Id = Guid.NewGuid(), Name = "Plans" };
        var plan = new SellingPlan
        {
            Id = Guid.NewGuid(),
            SellingPlanGroupId = group.Id,
            Name = "Every month",
            BillingInterval = BillingInterval.Monthly,
            PricingAdjustmentType = SellingPlanDiscountType.Percentage,
            PricingAdjustmentValue = 10m,
            TrialDays = trialDays,
            IsZeroUpfrontTrial = isFreeUntilThen
        };
        await using var db = fixture.CreateDbContext();
        db.SellingPlanGroups.Add(group);
        db.SellingPlans.Add(plan);
        db.ProductRootSellingPlanGroups.Add(new ProductRootSellingPlanGroup { ProductRootId = productRootId, SellingPlanGroupId = group.Id });
        await db.SaveChangesAsync();
        return plan;
    }
}
