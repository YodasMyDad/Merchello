using Braintree;
using Braintree.Exceptions;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Braintree;
using Merchello.Core.Subscriptions.Providers.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Braintree has no idempotency key for subscriptions, so an order line always gets the same subscription ID.
/// </summary>
public class BraintreeSubscriptionTests
{
    private static readonly Guid LineId = Guid.NewGuid();

    private readonly BraintreePaymentProvider _provider = new(NullLogger<BraintreePaymentProvider>.Instance);
    private readonly Mock<ISubscriptionGateway> _subscriptions = new();
    private readonly List<SubscriptionRequest> _requests = [];

    public BraintreeSubscriptionTests()
    {
        var gateway = new Mock<IBraintreeGateway>();
        gateway.SetupGet(g => g.Subscription).Returns(_subscriptions.Object);
        _provider.SetGatewayForTesting(gateway.Object);
    }

    [Fact]
    public async Task Create_BillsTheWholeRenewal_UnderAnIdOfItsOwn()
    {
        Creates(request => new ResultImpl<Subscription>(Made(request.Id)));

        var result = await _provider.CreateSubscriptionAsync(Request());

        result.Success.ShouldBeTrue(result.ErrorMessage);
        var sent = _requests.ShouldHaveSingleItem();
        sent.Price.ShouldBe(24m); // 2 x 10.00 and 4.00 delivery
        sent.Id.ShouldBe(result.ProviderSubscriptionId);
        sent.Id.ShouldContain(LineId.ToString("N"));
        sent.Id.Length.ShouldBeLessThanOrEqualTo(36);
        sent.Options.DoNotInheritAddOnsOrDiscounts.ShouldBe(true);
    }

    [Fact]
    public async Task Create_AfterALostAnswer_FindsTheFirstOne()
    {
        Creates(_ => throw new TaskCanceledException("Timed out"));
        _subscriptions.Setup(s => s.FindAsync(It.IsAny<string>())).ReturnsAsync((string id) => Made(id));

        var result = await _provider.CreateSubscriptionAsync(Request());

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ProviderSubscriptionId.ShouldBe(_requests.ShouldHaveSingleItem().Id);
    }

    [Fact]
    public async Task Create_AfterALostAnswer_IsUnclearWhenNothingIsFoundYet()
    {
        Creates(_ => throw new TaskCanceledException("Timed out"));
        _subscriptions.Setup(s => s.FindAsync(It.IsAny<string>())).ThrowsAsync(new NotFoundException());

        var result = await _provider.CreateSubscriptionAsync(Request());

        result.Success.ShouldBeFalse();
        result.IsOutcomeUnknown.ShouldBeTrue();
    }

    [Fact]
    public async Task Create_Again_TakesTheSubscriptionThatExists()
    {
        Creates(_ => Refused("81902"));
        _subscriptions.Setup(s => s.FindAsync(It.IsAny<string>())).ReturnsAsync((string id) => Made(id));

        var result = await _provider.CreateSubscriptionAsync(Request(isRetry: true));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ProviderSubscriptionId.ShouldBe(_requests.ShouldHaveSingleItem().Id);
    }

    [Fact]
    public async Task Create_ThatIsRefused_IsAFailure_AndTheNextAttemptHasAnotherId()
    {
        Creates(_ => Refused("91903"));

        var first = await _provider.CreateSubscriptionAsync(Request());
        await _provider.CreateSubscriptionAsync(Request(isRetry: true, attempt: 2));

        first.Success.ShouldBeFalse();
        first.IsOutcomeUnknown.ShouldBeFalse();
        _requests[1].Id.ShouldNotBe(_requests[0].Id);
        _requests[1].Id.Length.ShouldBeLessThanOrEqualTo(36);
        _subscriptions.Verify(s => s.FindAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Create_WhenTheFirstOneWasCancelled_IsAFailure()
    {
        Creates(_ => Refused("81902"));
        _subscriptions
            .Setup(s => s.FindAsync(It.IsAny<string>()))
            .ReturnsAsync((string id) => Made(id, status: SubscriptionStatus.CANCELED));

        var result = await _provider.CreateSubscriptionAsync(Request(isRetry: true));

        result.Success.ShouldBeFalse();
        result.IsOutcomeUnknown.ShouldBeFalse();
    }

    [Fact]
    public async Task UpdateAmount_BillsTheWholeRenewal_FromTheNextOneOn()
    {
        SubscriptionRequest? sent = null;
        _subscriptions
            .Setup(s => s.UpdateAsync("sub_1", It.IsAny<SubscriptionRequest>()))
            .Callback((string _, SubscriptionRequest request) => sent = request)
            .ReturnsAsync(new ResultImpl<Subscription>(Made("sub_1")));

        (await _provider.UpdateSubscriptionRenewalAmountAsync(AmountRequest())).Success.ShouldBeTrue();

        sent!.Price.ShouldBe(34m);
        sent.Options.ProrateCharges.ShouldBe(false);
    }

    [Theory]
    [InlineData(34, true)]
    [InlineData(14, false)]
    public async Task UpdateAmount_AfterALostAnswer_ReadsWhatIsBilledNow(int price, bool isDone)
    {
        _subscriptions
            .Setup(s => s.UpdateAsync("sub_1", It.IsAny<SubscriptionRequest>()))
            .ThrowsAsync(new TaskCanceledException("Timed out"));
        _subscriptions.Setup(s => s.FindAsync("sub_1")).ReturnsAsync(Made("sub_1", price));

        var result = await _provider.UpdateSubscriptionRenewalAmountAsync(AmountRequest());

        result.Success.ShouldBe(isDone);
        result.IsOutcomeUnknown.ShouldBe(!isDone);
    }

    [Fact]
    public async Task UpdateQuantity_ChargesNothingForTheCurrentPeriod()
    {
        SubscriptionRequest? sent = null;
        _subscriptions.Setup(s => s.FindAsync("sub_1")).ReturnsAsync(Made("sub_1", 20m));
        _subscriptions
            .Setup(s => s.UpdateAsync("sub_1", It.IsAny<SubscriptionRequest>()))
            .Callback((string _, SubscriptionRequest request) => sent = request)
            .ReturnsAsync(new ResultImpl<Subscription>(Made("sub_1", 30m)));

        (await _provider.UpdateSubscriptionQuantityAsync("sub_1", 3, 10m)).Success.ShouldBeTrue();

        (sent!.Price, sent.Options.ProrateCharges).ShouldBe((30m, false));
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(20, false)]
    public async Task UpdateQuantity_AfterALostAnswer_ReadsWhatIsBilledNow(int price, bool isDone)
    {
        _subscriptions.SetupSequence(s => s.FindAsync("sub_1")).ReturnsAsync(Made("sub_1", 20m)).ReturnsAsync(Made("sub_1", price));
        _subscriptions
            .Setup(s => s.UpdateAsync("sub_1", It.IsAny<SubscriptionRequest>()))
            .ThrowsAsync(new TaskCanceledException("Timed out"));

        var result = await _provider.UpdateSubscriptionQuantityAsync("sub_1", 3, 10m);

        result.Success.ShouldBe(isDone);
        result.IsOutcomeUnknown.ShouldBe(!isDone);
    }

    [Fact]
    public async Task LookUp_ReportsTheWholePrice()
    {
        _subscriptions.Setup(s => s.FindAsync("sub_1")).ReturnsAsync(Made("sub_1", 20m));

        (await _provider.GetProviderSubscriptionAsync("sub_1")).RenewalTotal.ShouldBe(20m);
        _provider.SubscriptionCapabilities.ReportsRenewalTotal.ShouldBeTrue();
    }

    // The price is for all items together, and Merchello would take it for the price of one
    [Theory]
    [MemberData(nameof(LifecycleKinds))]
    public async Task AnEventWithoutACharge_ReportsNoAmount(WebhookKind kind)
    {
        var webhook = await _provider.ProcessBraintreeNotificationAsync(Notify(kind));

        webhook.SubscriptionData.ShouldNotBeNull().Amount.ShouldBeNull();
    }

    public static TheoryData<WebhookKind> LifecycleKinds =>
    [
        WebhookKind.SUBSCRIPTION_WENT_ACTIVE,
        WebhookKind.SUBSCRIPTION_CANCELED,
        WebhookKind.SUBSCRIPTION_EXPIRED,
        WebhookKind.SUBSCRIPTION_TRIAL_ENDED
    ];

    // A credit or a discount covers the period, so Braintree makes no transaction for it
    [Fact]
    public async Task ASkippedBilling_IsARegularRenewalForNothing_WithAnIdForEachPeriod()
    {
        var first = await _provider.ProcessBraintreeNotificationAsync(Notify(WebhookKind.SUBSCRIPTION_BILLING_SKIPPED, cycle: 2));
        var again = await _provider.ProcessBraintreeNotificationAsync(Notify(WebhookKind.SUBSCRIPTION_BILLING_SKIPPED, cycle: 2));
        var next = await _provider.ProcessBraintreeNotificationAsync(Notify(WebhookKind.SUBSCRIPTION_BILLING_SKIPPED, cycle: 3));

        first.EventType.ShouldBe(WebhookEventType.SubscriptionRenewed);
        (first.SubscriptionData!.Amount, first.SubscriptionData.IsRegularRenewal).ShouldBe((0m, true));
        first.SubscriptionData.ProviderInvoiceId.ShouldNotBeNullOrEmpty();
        again.SubscriptionData!.ProviderInvoiceId.ShouldBe(first.SubscriptionData.ProviderInvoiceId);
        next.SubscriptionData!.ProviderInvoiceId.ShouldNotBe(first.SubscriptionData.ProviderInvoiceId);
    }

    [Theory]
    [InlineData(-30, WebhookEventType.SubscriptionRenewed)]
    [InlineData(0, WebhookEventType.SubscriptionRenewed)]
    [InlineData(1, WebhookEventType.SubscriptionRenewed)] // Already the next day where the merchant is
    [InlineData(7, WebhookEventType.Unknown)]
    public async Task ASkippedBilling_BeforeTheFirstBillingDate_IsNoRenewal(int daysUntilFirstBilling, WebhookEventType expected)
    {
        var notification = Notify(WebhookKind.SUBSCRIPTION_BILLING_SKIPPED);
        Mock.Get(notification.Subscription).SetupGet(s => s.FirstBillingDate).Returns(DateTime.UtcNow.Date.AddDays(daysUntilFirstBilling));

        var result = await _provider.ProcessBraintreeNotificationAsync(notification);

        (result.Success, result.EventType).ShouldBe((true, expected));
    }

    private static WebhookNotification Notify(WebhookKind kind, int cycle = 1)
    {
        var subscription = Mock.Get(Made("sub_1", 20m));
        subscription.SetupGet(s => s.CurrentBillingCycle).Returns(cycle);
        subscription.SetupGet(s => s.BillingPeriodStartDate).Returns(new DateTime(2026, cycle, 1, 0, 0, 0, DateTimeKind.Utc));
        var notification = new Mock<WebhookNotification>();
        notification.SetupGet(n => n.Kind).Returns(kind);
        notification.SetupGet(n => n.Timestamp).Returns(DateTime.UtcNow);
        notification.SetupGet(n => n.Subscription).Returns(subscription.Object);
        return notification.Object;
    }

    private void Creates(Func<SubscriptionRequest, Result<Subscription>> answer) =>
        _subscriptions
            .Setup(s => s.CreateAsync(It.IsAny<SubscriptionRequest>()))
            .Returns((SubscriptionRequest request) =>
            {
                _requests.Add(request);
                return Task.Run(() => answer(request));
            });

    private static Subscription Made(string id, decimal price = 24m, SubscriptionStatus? status = null)
    {
        var subscription = new Mock<Subscription>();
        subscription.SetupGet(s => s.Id).Returns(id);
        subscription.SetupGet(s => s.PlanId).Returns("monthly");
        subscription.SetupGet(s => s.Price).Returns(price);
        subscription.SetupGet(s => s.Status).Returns(status ?? SubscriptionStatus.ACTIVE);
        return subscription.Object;
    }

    private static Result<Subscription> Refused(string code)
    {
        var errors = new ValidationErrors();
        errors.AddError("subscription", new ValidationError("id", code, "Refused."));
        return new ResultImpl<Subscription>(errors);
    }

    private static CreateProviderSubscriptionRequest Request(bool isRetry = false, int attempt = 1) => new()
    {
        CustomerId = Guid.NewGuid(),
        CustomerEmail = "shopper@example.com",
        ProviderPaymentMethodId = "token",
        ProductId = Guid.NewGuid(),
        PlanName = "Coffee",
        ProviderPlanId = "monthly",
        UnitAmount = 10m,
        Quantity = 2,
        ShippingAmount = 4m,
        CurrencyCode = "GBP",
        IsRetry = isRetry,
        Attempt = attempt,
        Metadata = new Dictionary<string, string> { ["initialLineItemId"] = LineId.ToString() }
    };

    private static UpdateProviderSubscriptionAmountRequest AmountRequest() => new()
    {
        ProviderSubscriptionId = "sub_1",
        ProductId = Guid.NewGuid(),
        PlanName = "Coffee",
        UnitAmount = 10m,
        Quantity = 3,
        ShippingAmount = 4m,
        CurrencyCode = "GBP"
    };
}
