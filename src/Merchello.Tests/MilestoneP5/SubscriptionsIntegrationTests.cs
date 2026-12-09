using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Xunit;

namespace Merchello.Tests.MilestoneP5;

[Collection("Integration Tests")]
public class SubscriptionsIntegrationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionsIntegrationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task CreatePauseResumeCancelAndMetrics_RoundTripOnRealSqlite()
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer($"sub-{Guid.NewGuid():N}@example.com", "Ada", "Lovelace");
        var root = data.CreateProductRoot("Coffee Subscription");
        root.IsSubscriptionProduct = true;
        root.SubscriptionBillingInterval = BillingInterval.Monthly;
        root.SubscriptionBillingIntervalCount = 1;
        var product = data.CreateProduct("Monthly Roast", root, price: 30m);
        await data.SaveChangesAsync();

        var subService = _fixture.GetService<ISubscriptionService>();

        var createRes = await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Monthly Roast",
            UnitAmount = 30m,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 2
        });

        createRes.Success.ShouldBeTrue(string.Join("; ", createRes.Messages.Select(m => m.Message)));
        var created = createRes.ResultObject!;
        created.Status.ShouldBe(SubscriptionStatus.Active);
        created.Amount.ShouldBe(30m);
        created.Quantity.ShouldBe(2);

        // Metrics MRR = 30 * 2 = 60
        var metrics = await subService.GetMetricsAsync();
        metrics.ActiveCount.ShouldBe(1);
        metrics.MonthlyRecurringRevenueInStoreCurrency.ShouldBe(60m);

        // Pause
        var paused = await subService.PauseAsync(created.Id, DateTime.UtcNow.AddDays(14));
        paused.Success.ShouldBeTrue();
        paused.ResultObject!.Status.ShouldBe(SubscriptionStatus.Paused);
        paused.ResultObject.IsPaused.ShouldBeTrue();

        // Resume
        var resumed = await subService.ResumeAsync(created.Id);
        resumed.Success.ShouldBeTrue();
        resumed.ResultObject!.Status.ShouldBe(SubscriptionStatus.Active);
        resumed.ResultObject.IsPaused.ShouldBeFalse();

        // Quantity update
        var qtyRes = await subService.UpdateQuantityAsync(created.Id, 3);
        qtyRes.Success.ShouldBeTrue();
        qtyRes.ResultObject!.Quantity.ShouldBe(3);

        // Cancel at period end
        var cancelEnd = await subService.CancelAsync(created.Id, cancelAtPeriodEnd: true, reason: "Too much coffee");
        cancelEnd.Success.ShouldBeTrue();
        cancelEnd.ResultObject!.CancelAtPeriodEnd.ShouldBeTrue();

        // Immediate cancel
        var cancelNow = await subService.CancelAsync(created.Id, cancelAtPeriodEnd: false, reason: "Immediate");
        cancelNow.Success.ShouldBeTrue();
        cancelNow.ResultObject!.Status.ShouldBe(SubscriptionStatus.Cancelled);
    }

    [Fact]
    public async Task RenewalWebhook_CreatesInvoiceAndPaymentOnce_IdempotentOnDuplicateEvent()
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer($"renew-{Guid.NewGuid():N}@example.com", "Grace", "Hopper");
        var root = data.CreateProductRoot("SaaS Seat");
        var product = data.CreateProduct("Pro Plan", root, price: 49m);
        await data.SaveChangesAsync();

        var subService = _fixture.GetService<ISubscriptionService>();
        var created = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Pro Plan",
            UnitAmount = 49m,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 1
        })).ResultObject!;

        var webhook = new SubscriptionWebhookData
        {
            ProviderSubscriptionId = created.ProviderSubscriptionId,
            ProviderInvoiceId = "in_stripe_001",
            Amount = 49m,
            CurrencyCode = "USD",
            CurrentPeriodStartUtc = DateTime.UtcNow,
            CurrentPeriodEndUtc = DateTime.UtcNow.AddMonths(1)
        };

        // First renewal creates invoice + payment + SubscriptionInvoice link
        var first = await subService.ProcessRenewalWebhookAsync("manual", webhook, transactionId: "ch_001");
        first.Success.ShouldBeTrue(string.Join("; ", first.Messages.Select(m => m.Message)));

        var linkedCount1 = await _fixture.DbContext.SubscriptionInvoices
            .AsNoTracking()
            .CountAsync(si => si.SubscriptionId == created.Id);
        linkedCount1.ShouldBe(1);

        // Duplicate webhook with identical ProviderInvoiceId MUST be idempotent (no 2nd invoice!)
        var duplicate = await subService.ProcessRenewalWebhookAsync("manual", webhook, transactionId: "ch_001");
        duplicate.Success.ShouldBeTrue();

        var linkedCount2 = await _fixture.DbContext.SubscriptionInvoices
            .AsNoTracking()
            .CountAsync(si => si.SubscriptionId == created.Id);
        linkedCount2.ShouldBe(1);

        // Payment failed transitions subscription to PastDue
        var failed = await subService.ProcessPaymentFailedWebhookAsync(
            "manual",
            new SubscriptionWebhookData { ProviderSubscriptionId = created.ProviderSubscriptionId },
            reason: "Insufficient funds");
        failed.Success.ShouldBeTrue();
        failed.ResultObject!.Status.ShouldBe(SubscriptionStatus.PastDue);
    }

    [Fact]
    public async Task GdprErasure_BlocksActiveSubscription_AndCustomerMergeTransfersSubscriptions()
    {
        var data = _fixture.CreateDataBuilder();
        var customerA = data.CreateCustomer($"gdpr-a-{Guid.NewGuid():N}@example.com", "Alice", "Smith");
        var customerB = data.CreateCustomer($"gdpr-b-{Guid.NewGuid():N}@example.com", "Bob", "Jones");
        var root = data.CreateProductRoot("Box Plan");
        var product = data.CreateProduct("Box Monthly", root, price: 25m);
        await data.SaveChangesAsync();

        var subService = _fixture.GetService<ISubscriptionService>();
        var privacyService = _fixture.GetService<ICustomerPrivacyService>();
        var mergeService = _fixture.GetService<ICustomerMergeService>();

        var sub = (await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customerA.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "manual",
            PlanName = "Box Monthly",
            UnitAmount = 25m,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1
        })).ResultObject!;

        // Active subscription MUST block GDPR erasure
        var blockedErase = await privacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customerA.Id,
            Reason = "Test erase"
        });
        blockedErase.Success.ShouldBeFalse();

        // Merge customerA into customerB transfers the subscription cleanly
        var mergeRes = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = customerA.Id,
            TargetCustomerId = customerB.Id
        });
        mergeRes.Success.ShouldBeTrue(string.Join("; ", mergeRes.Messages.Select(m => m.Message)));

        var movedSub = await subService.GetByIdAsync(sub.Id);
        movedSub.ShouldNotBeNull();
        movedSub.CustomerId.ShouldBe(customerB.Id);
    }

    [Fact]
    public async Task SearchSubscriptionsTool_EnforcesOrdersReadRbac_AndReturnsMatchingSubscriptions()
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer($"ai-sub-{Guid.NewGuid():N}@example.com", "AI", "Buyer");
        var root = data.CreateProductRoot("AI Coffee");
        var product = data.CreateProduct("AI Roast", root, price: 19m);
        await data.SaveChangesAsync();

        var subService = _fixture.GetService<ISubscriptionService>();
        await subService.CreateSubscriptionAsync(new CreateSubscriptionParameters
        {
            CustomerId = customer.Id,
            ProductId = product.Id,
            PaymentProviderAlias = "stripe",
            PlanName = "AI Roast",
            UnitAmount = 19m,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1
        });

        // Denied RBAC path
        var denyAuth = new Mock<IMerchelloAIToolAuthorizer>();
        denyAuth.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(false);

        var denyServices = new ServiceCollection();
        denyServices.AddScoped(_ => subService);
        denyServices.AddScoped(_ => denyAuth.Object);
        using var denySp = denyServices.BuildServiceProvider();

        IAITool deniedTool = new SearchSubscriptionsTool(denySp.GetRequiredService<IServiceScopeFactory>());
        var deniedResult = await deniedTool.ExecuteAsync(new SearchSubscriptionsArgs { Search = "AI Roast" }, CancellationToken.None);
        deniedResult.ShouldNotBeNull();
        System.Text.Json.JsonSerializer.Serialize(deniedResult).ShouldContain("Merchello.Orders.Read");

        // Allowed RBAC path
        var allowAuth = new Mock<IMerchelloAIToolAuthorizer>();
        allowAuth.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(true);

        var allowServices = new ServiceCollection();
        allowServices.AddScoped(_ => subService);
        allowServices.AddScoped(_ => allowAuth.Object);
        using var allowSp = allowServices.BuildServiceProvider();

        IAITool allowedTool = new SearchSubscriptionsTool(allowSp.GetRequiredService<IServiceScopeFactory>());
        var allowedResult = await allowedTool.ExecuteAsync(new SearchSubscriptionsArgs { Search = "AI Roast" }, CancellationToken.None);
        allowedResult.ShouldNotBeNull();
        System.Text.Json.JsonSerializer.Serialize(allowedResult).ShouldContain("AI Roast");
    }

    [Fact]
    public void AutomateSubscriptionBridgeNotification_CarriesStoreContextFields()
    {
        var storeId = Guid.NewGuid();
        var subId = Guid.NewGuid();
        var custId = Guid.NewGuid();
        var prodId = Guid.NewGuid();

        var notif = new MerchelloAutomateSubscriptionCreatedNotification
        {
            StoreId = storeId,
            StoreKey = "uk-store",
            SubscriptionId = subId,
            CustomerId = custId,
            ProductId = prodId,
            PlanName = "UK Box",
            PaymentProviderAlias = "stripe",
            Status = "Active",
            BillingInterval = "Monthly",
            BillingIntervalCount = 1,
            Amount = 25m,
            CurrencyCode = "GBP",
            Quantity = 1,
            NextBillingDateUtc = DateTime.UtcNow.AddMonths(1),
            DateCreatedUtc = DateTime.UtcNow
        };

        notif.StoreId.ShouldBe(storeId);
        notif.StoreKey.ShouldBe("uk-store");
        notif.PlanName.ShouldBe("UK Box");
        MerchelloAIConstants.Tools.SearchSubscriptions.ShouldBe("merchello_search_subscriptions");
    }
}
