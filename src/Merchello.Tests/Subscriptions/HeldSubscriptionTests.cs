using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Subscriptions.Handlers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Subscriptions.Services.Parameters;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// An order held for a late or second payment starts no subscription until staff release it, and then exactly one.
/// </summary>
[Collection("Integration Tests")]
public class HeldSubscriptionTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IInvoiceService _invoices;
    private readonly IPaymentService _payments;
    private readonly SubscriptionCheckoutHandler _handler;
    private readonly List<CreateSubscriptionParameters> _started = [];

    public HeldSubscriptionTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _invoices = fixture.GetService<IInvoiceService>();
        _payments = fixture.GetService<IPaymentService>();
        var subscriptions = new Mock<ISubscriptionService>();
        subscriptions
            .Setup(s => s.CreateSubscriptionAsync(It.IsAny<CreateSubscriptionParameters>(), It.IsAny<CancellationToken>()))
            .Returns((CreateSubscriptionParameters p, CancellationToken _) => StartAsync(p));
        _handler = new SubscriptionCheckoutHandler(
            _invoices,
            subscriptions.Object,
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            NullLogger<SubscriptionCheckoutHandler>.Instance,
            currencyService: fixture.GetService<ICurrencyService>());
    }

    [Fact]
    public async Task ABasketPaidTwice_StartsNothing_UntilStaffReleaseAnOrder()
    {
        var (late, newer) = await SeedAsync();
        await PayAsync(late, "pi_late");
        await PayAsync(newer, "pi_newer");
        (await LoadAsync(late.Id)).Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
        (await LoadAsync(newer.Id)).Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
        _started.ShouldBeEmpty();

        await ChangeStatusAsync(newer.Id, OrderStatus.ReadyToFulfill);
        _started.ShouldHaveSingleItem().InitialInvoiceId.ShouldBe(newer.Id);

        // The other order is cancelled, so its subscription never starts
        await ChangeStatusAsync(late.Id, OrderStatus.Cancelled);
        _started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ReleasingTheOrder_StartsTheSubscriptionOnce_HoweverOftenItsStatusChanges()
    {
        var (late, _) = await SeedAsync();
        await PayAsync(late, "pi_late");

        var release = await ChangeStatusAsync(late.Id, OrderStatus.ReadyToFulfill);
        await _handler.HandleAsync(release, CancellationToken.None);
        await ChangeStatusAsync(late.Id, OrderStatus.OnHold);
        await ChangeStatusAsync(late.Id, OrderStatus.ReadyToFulfill);
        await ChangeStatusAsync(late.Id, OrderStatus.Processing);

        _started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AReleaseAndASecondPaymentAtTheSameMoment_StartOneSubscription()
    {
        var (late, _) = await SeedAsync();
        await PayAsync(late, "pi_late", 28m);
        var release = await ChangeStatusAsync(late.Id, OrderStatus.ReadyToFulfill, isHandled: false);
        var rest = await RecordAsync(late, "pi_rest", 20m);
        _started.ShouldBeEmpty();

        await Task.WhenAll(
            _handler.HandleAsync(release, CancellationToken.None),
            _handler.HandleAsync(new PaymentCreatedNotification(rest), CancellationToken.None));

        _started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheCardSavedWithTheHeldPayment_IsTheOneTheSubscriptionCharges()
    {
        var (late, _) = await SeedAsync();
        await PayAsync(late, "pi_late", vaulted: new VaultConfirmResult { Success = true, ProviderMethodId = "pm_new", ProviderCustomerId = "cus_new" });
        (await LoadAsync(late.Id)).ExtendedData.ShouldContainKey("HeldSubscriptionPaymentMethod");

        await ChangeStatusAsync(late.Id, OrderStatus.ReadyToFulfill);
        (await LoadAsync(late.Id)).ExtendedData.ShouldNotContainKey("HeldSubscriptionPaymentMethod");

        var started = _started.ShouldHaveSingleItem();
        started.ProviderPaymentMethodId.ShouldBe("pm_new");
        started.ProviderCustomerId.ShouldBe("cus_new");
    }

    /// <summary>
    /// The late payment opens no post-purchase offer window, but a window that an earlier version opened for it can still
    /// be open after the upgrade. Ending that window must not release the staff-review hold, and must not start the
    /// subscription.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithTheOfferWindowOpen_OnlyStaffReleaseTheOrder_AndTheSubscriptionStartsOnce(bool isWindowOpenDuringRelease)
    {
        var (late, _) = await SeedAsync(hasPostPurchaseOffer: true);
        await PayAsync(late, "pi_late");
        (await LoadAsync(late.Id)).ExtendedData.ShouldNotContainKey("PostPurchaseEligible");
        await OpenWindowLikeAnEarlierVersionAsync(late.Id);
        (await LoadAsync(late.Id)).ExtendedData.ShouldContainKey("PostPurchaseEligible");
        if (!isWindowOpenDuringRelease)
        {
            await EndWindowAsync(late.Id, OrderStatus.OnHold);
            _started.ShouldBeEmpty();
        }

        await ChangeStatusAsync(late.Id, OrderStatus.ReadyToFulfill);
        _started.Count.ShouldBe(1);
        if (isWindowOpenDuringRelease)
        {
            await EndWindowAsync(late.Id, OrderStatus.ReadyToFulfill);
        }

        await ChangeStatusAsync(late.Id, OrderStatus.OnHold);
        await EndWindowAsync(late.Id, OrderStatus.OnHold);
        await ChangeStatusAsync(late.Id, OrderStatus.ReadyToFulfill);

        _started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnOfferWindowThatOpensAfterTheRelease_EndsItsOwnHold_AndStartsNothingAgain()
    {
        var (late, _) = await SeedAsync(hasPostPurchaseOffer: true);
        await PayAsync(late, "pi_late");
        await EndWindowAsync(late.Id, OrderStatus.OnHold);
        await ChangeStatusAsync(late.Id, OrderStatus.ReadyToFulfill);

        (await _fixture.GetService<IPostPurchaseUpsellService>().InitializePostPurchaseAsync(
            new InitializePostPurchaseParameters { InvoiceId = late.Id, ProviderAlias = "stripe" })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        (await LoadAsync(late.Id)).Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
        await EndWindowAsync(late.Id, OrderStatus.ReadyToFulfill);

        _started.Count.ShouldBe(1);
    }

    /// <summary>Control: an ordinary order that staff hold and release already has its subscription.</summary>
    [Fact]
    public async Task Control_AnOrdinaryPayment_StartsTheSubscriptionAtOnce_AndAHoldChangesNothing()
    {
        var (_, newer) = await SeedAsync();
        await PayAsync(newer, "pi_newer");
        _started.Count.ShouldBe(1);

        await ChangeStatusAsync(newer.Id, OrderStatus.OnHold);
        await ChangeStatusAsync(newer.Id, OrderStatus.ReadyToFulfill);

        _started.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(nameof(PaymentCreatedNotification))]
    [InlineData(nameof(PaymentCapturedNotification))]
    [InlineData(nameof(OrderStatusChangedNotification))]
    public void ARealSite_RegistersTheHandlerAtStartup(string notification) =>
        StartupSourceReader.ReadAllRegistrationSources().ShouldContain(
            $"\n        builder.AddNotificationAsyncHandler<{notification}, Core.Subscriptions.Handlers.SubscriptionCheckoutHandler>();");

    private async Task OpenWindowLikeAnEarlierVersionAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        var invoice = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
        var savedMethod = await db.SavedPaymentMethods.SingleAsync(m => m.CustomerId == invoice.CustomerId);
        invoice.ExtendedData = new Dictionary<string, object>(invoice.ExtendedData)
        {
            ["PostPurchaseWindowStartUtc"] = DateTime.UtcNow.ToString("O"),
            ["PostPurchaseWindowEndsUtc"] = DateTime.UtcNow.AddMinutes(5).ToString("O"),
            ["PostPurchaseProviderAlias"] = "stripe",
            ["PostPurchaseSavedMethodId"] = savedMethod.Id.ToString(),
            ["PostPurchaseEligible"] = true
        };
        await db.SaveChangesAsync();
    }

    /// <summary>The shopper declines the offer. The handler hears about the release, as it does on a site.</summary>
    private async Task EndWindowAsync(Guid invoiceId, OrderStatus expected)
    {
        var before = (await LoadAsync(invoiceId)).Orders!.Single().Status;
        (await _fixture.GetService<IPostPurchaseUpsellService>().SkipUpsellsAsync(invoiceId)).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        var after = (await LoadAsync(invoiceId)).Orders!.Single();
        after.Status.ShouldBe(expected);
        if (after.Status != before)
        {
            await _handler.HandleAsync(new OrderStatusChangedNotification(after, before, after.Status), CancellationToken.None);
        }
    }

    private async Task CreatePostPurchaseOfferAsync(Guid triggerRootId, Guid offeredRootId)
    {
        var upsells = _fixture.GetService<IUpsellService>();
        var rule = await upsells.CreateAsync(new CreateUpsellParameters
        {
            Name = "Offer",
            Heading = "Add this to your order",
            DisplayLocation = UpsellDisplayLocation.Confirmation,
            CheckoutMode = CheckoutUpsellMode.PostPurchase,
            TriggerRules = [new CreateUpsellTriggerRuleParameters { TriggerType = UpsellTriggerType.SpecificProducts, TriggerIds = [triggerRootId] }],
            RecommendationRules =
            [
                new CreateUpsellRecommendationRuleParameters { RecommendationType = UpsellRecommendationType.SpecificProducts, RecommendationIds = [offeredRootId] }
            ]
        });
        rule.Success.ShouldBeTrue();
        (await upsells.ActivateAsync(rule.ResultObject!.Id)).Success.ShouldBeTrue();
    }

    private async Task<(Invoice Late, Invoice Newer)> SeedAsync(bool hasPostPurchaseOffer = false)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var option = builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Coffee", builder.CreateTaxGroup("Zero", 0m));
        var product = builder.CreateProduct("Coffee", root, 48m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10, trackStock: true);
        var offeredRoot = builder.CreateProductRoot("Mug", root.TaxGroup);
        var offered = builder.CreateProduct("Mug", offeredRoot, 12m);
        builder.AddWarehouseToProductRoot(offeredRoot, warehouse);
        builder.CreateProductWarehouse(offered, warehouse, stock: 10, trackStock: true);
        var customer = builder.CreateCustomer("late@example.com");
        builder.CreateSavedPaymentMethod(customer, expiryYear: DateTime.UtcNow.Year + 2, isDefault: true);
        var basketId = Guid.NewGuid();

        Invoice Create(OrderStatus status)
        {
            var invoice = builder.CreateInvoice(customer.Email, 48m, customer);
            invoice.BasketId = basketId;
            var order = builder.CreateOrder(invoice, warehouse, option, status);
            var line = builder.CreateLineItem(order, product, name: "Coffee", quantity: 1, amount: 48m, taxRate: 0m);
            line.ExtendedData[Constants.ExtendedDataKeys.IsSubscription] = true;
            line.ExtendedData[Constants.ExtendedDataKeys.SubscriptionBillingInterval] = BillingInterval.Monthly.ToString();
            return invoice;
        }

        var late = Create(OrderStatus.Cancelled);
        late.IsCancelled = true;
        late.DateCancelled = DateTime.UtcNow;
        late.CancelledBy = "System";
        late.CancellationReason = "Superseded by newer checkout invoice INV-2";
        var newer = Create(OrderStatus.Pending);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        if (hasPostPurchaseOffer)
        {
            await CreatePostPurchaseOfferAsync(root.Id, offeredRoot.Id);
        }

        return (late, newer);
    }

    private async Task PayAsync(Invoice invoice, string transactionId, decimal? amount = null, VaultConfirmResult? vaulted = null)
    {
        var payment = await RecordAsync(invoice, transactionId, amount);
        payment.PaymentResult = vaulted == null ? null : new PaymentResult { Success = true, VaultedMethodDetails = vaulted };
        await _handler.HandleAsync(new PaymentCreatedNotification(payment), CancellationToken.None);
    }

    private async Task<Payment> RecordAsync(Invoice invoice, string transactionId, decimal? amount = null)
    {
        var result = await _payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = transactionId,
            Amount = amount ?? invoice.Total
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }

    private async Task<OrderStatusChangedNotification> ChangeStatusAsync(Guid invoiceId, OrderStatus status, bool isHandled = true)
    {
        var before = (await LoadAsync(invoiceId)).Orders!.Single();
        var result = await _invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = before.Id, NewStatus = status, Reason = "Checked" });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        var after = (await LoadAsync(invoiceId)).Orders!.Single();
        after.Status.ShouldBe(status);
        var notification = new OrderStatusChangedNotification(after, before.Status, status);
        if (isHandled)
        {
            await _handler.HandleAsync(notification, CancellationToken.None);
        }

        return notification;
    }

    private async Task<Invoice> LoadAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Orders).SingleAsync(i => i.Id == id);
    }

    private async Task<CrudResult<Subscription>> StartAsync(CreateSubscriptionParameters parameters)
    {
        lock (_started)
        {
            _started.Add(parameters);
        }

        var factory = _fixture.GetService<SubscriptionFactory>();
        var subscription = factory.Create(
            customerId: parameters.CustomerId,
            productId: parameters.ProductId,
            planName: parameters.PlanName ?? "Plan",
            paymentProviderAlias: parameters.PaymentProviderAlias,
            providerSubscriptionId: $"sub_{Guid.NewGuid():N}",
            billingInterval: BillingInterval.Monthly,
            billingIntervalCount: 1,
            amount: parameters.UnitAmount ?? 48m,
            currencyCode: parameters.CurrencyCode ?? "GBP",
            quantity: parameters.Quantity);
        subscription.ExtendedData[Constants.ExtendedDataKeys.SubscriptionInitialLineItemId] = parameters.InitialLineItemId!.Value.ToString();
        await using var db = _fixture.CreateDbContext();
        db.Subscriptions.Add(subscription);
        db.SubscriptionInvoices.Add(factory.CreateSubscriptionInvoice(subscription.Id, parameters.InitialInvoiceId!.Value, DateTime.UtcNow, DateTime.UtcNow.AddMonths(1)));
        await db.SaveChangesAsync();
        return new CrudResult<Subscription> { ResultObject = subscription };
    }
}
