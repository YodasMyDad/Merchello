using System.Text.Json.Nodes;
using Merchello.Core.Subscriptions.Providers.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// What Stripe is asked to bill for each renewal, and that a repeat never makes a second subscription.
/// </summary>
public class StripeSubscriptionTests
{
    private readonly FakeStripeApi _stripe = new() { NextStatus = "active" };

    [Theory]
    [InlineData("GBP", 10, 4, 2400)]
    [InlineData("JPY", 1000, 400, 2400)] // Has no smaller unit
    public async Task Create_WithDelivery_BillsOneAmount(string currency, int price, int shipping, long expected)
    {
        var provider = await _stripe.CreateProviderAsync();

        (await provider.CreateSubscriptionAsync(Request(price, shipping, currency))).Success.ShouldBeTrue();

        BilledPerRenewal().ShouldBe((expected, 1));
    }

    [Fact]
    public async Task Create_WithoutDelivery_StillBillsByQuantity()
    {
        var provider = await _stripe.CreateProviderAsync();

        (await provider.CreateSubscriptionAsync(Request(10m, shipping: null))).Success.ShouldBeTrue();

        BilledPerRenewal().ShouldBe((1000, 2));
    }

    /// <summary>Stripe forgets a key after a day, so the key alone does not protect a later retry.</summary>
    [Fact]
    public async Task Create_ADayLater_FindsTheFirstOne()
    {
        var provider = await _stripe.CreateProviderAsync();
        var first = await provider.CreateSubscriptionAsync(Request(10m, 4m));
        _stripe.ForgetsKeys();

        var second = await provider.CreateSubscriptionAsync(Request(10m, 4m, isRetry: true));

        second.ProviderSubscriptionId.ShouldBe(first.ProviderSubscriptionId);
        _stripe.Subscriptions.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Create_ADayLater_SendsNothing_WhenTheFirstOneCannotBeLookedUp()
    {
        var provider = await _stripe.CreateProviderAsync();
        await provider.CreateSubscriptionAsync(Request(10m, 4m));
        _stripe.ForgetsKeys();
        _stripe.OnLookup = () => throw new HttpRequestException("Connection refused");

        var second = await provider.CreateSubscriptionAsync(Request(10m, 4m, isRetry: true));

        second.Success.ShouldBeFalse();
        second.IsOutcomeUnknown.ShouldBeTrue();
        _stripe.Subscriptions.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Create_WithoutAnyAnswer_IsUnclear()
    {
        var provider = await _stripe.CreateProviderAsync();
        _stripe.LosesAnswers = true;
        _stripe.HidesObjects = true;

        var result = await provider.CreateSubscriptionAsync(Request(10m, shipping: null, planId: "price_1"));

        result.Success.ShouldBeFalse();
        result.IsOutcomeUnknown.ShouldBeTrue();
    }

    [Fact]
    public async Task Create_WhenTheFirstOneWasCancelled_IsAFailure()
    {
        var provider = await _stripe.CreateProviderAsync();
        await provider.CreateSubscriptionAsync(Request(10m, 4m));
        _stripe.Subscriptions[0]["status"] = "canceled";

        var result = await provider.CreateSubscriptionAsync(Request(10m, 4m, isRetry: true));

        result.Success.ShouldBeFalse();
        result.IsOutcomeUnknown.ShouldBeFalse();
        _stripe.Subscriptions.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task UpdateAmount_BillsTheNewAmount_FromTheNextRenewalOn()
    {
        var provider = await _stripe.CreateProviderAsync();
        var created = await provider.CreateSubscriptionAsync(Request(10m, 4m));

        var result = await provider.UpdateSubscriptionRenewalAmountAsync(AmountRequest(created.ProviderSubscriptionId!));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        BilledPerRenewal().ShouldBe((3400, 1));
        _stripe.LastSubscriptionUpdate!["proration_behavior"].ShouldBe("none");
        _stripe.LastSubscriptionUpdate["items[0][price_data][product]"].ShouldBe(_stripe.Subscriptions[0]["items"]!["data"]![0]!["price"]!["product"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAmount_AfterALostAnswer_ReadsWhatIsBilledNow(bool canBeRead)
    {
        var provider = await _stripe.CreateProviderAsync();
        var created = await provider.CreateSubscriptionAsync(Request(10m, 4m));
        var requests = 0;
        _stripe.OnRequest = () =>
        {
            requests++;
            _stripe.TimesOutAtTheProxy = true;
            _stripe.HidesObjects = requests > 1 && !canBeRead;
        };

        var result = await provider.UpdateSubscriptionRenewalAmountAsync(AmountRequest(created.ProviderSubscriptionId!));

        result.Success.ShouldBe(canBeRead);
        result.IsOutcomeUnknown.ShouldBe(!canBeRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateQuantity_AfterALostAnswer_ReadsWhatIsBilledNow(bool canBeRead)
    {
        var provider = await _stripe.CreateProviderAsync();
        var created = await provider.CreateSubscriptionAsync(Request(10m, null));
        var requests = 0;
        _stripe.OnRequest = () =>
        {
            requests++;
            _stripe.TimesOutAtTheProxy = requests > 1;
            _stripe.HidesObjects = requests > 2 && !canBeRead;
        };

        var result = await provider.UpdateSubscriptionQuantityAsync(created.ProviderSubscriptionId!, 3);

        result.Success.ShouldBe(canBeRead, result.ErrorMessage);
        result.IsOutcomeUnknown.ShouldBe(!canBeRead);
    }

    private (long Amount, long Quantity) BilledPerRenewal()
    {
        JsonNode item = _stripe.Subscriptions.ShouldHaveSingleItem()["items"]!["data"]![0]!;
        return (item["price"]!["unit_amount"]!.GetValue<long>(), item["quantity"]!.GetValue<long>());
    }

    private static readonly Guid ProductId = Guid.NewGuid();

    private static CreateProviderSubscriptionRequest Request(decimal price, decimal? shipping, string currency = "GBP", bool isRetry = false, string? planId = null) => new()
    {
        CustomerId = Guid.NewGuid(),
        CustomerEmail = "shopper@example.com",
        ProviderCustomerId = "cus_1",
        ProviderPaymentMethodId = "pm_1",
        ProductId = ProductId,
        PlanName = "Coffee",
        ProviderPlanId = planId,
        UnitAmount = price,
        Quantity = 2,
        ShippingAmount = shipping,
        CurrencyCode = currency,
        IsRetry = isRetry,
        Metadata = new Dictionary<string, string> { ["idempotencyKey"] = "sub-create-1" }
    };

    private static UpdateProviderSubscriptionAmountRequest AmountRequest(string subscriptionId) => new()
    {
        ProviderSubscriptionId = subscriptionId,
        ProductId = ProductId,
        PlanName = "Coffee",
        UnitAmount = 10m,
        Quantity = 3,
        ShippingAmount = 4m,
        CurrencyCode = "GBP"
    };
}
