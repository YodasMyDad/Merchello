using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Handlers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Handlers;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Handlers;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.GiftCards;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// Staff can lower an order to what was already paid. No payment comes in then, but everything that waits for the payment
/// must start, once.
/// </summary>
[Collection("Integration Tests")]
public class InvoicePaidByEditTests(ServiceTestFixture fixture) : PurchasedGiftCardTestBase(fixture), IClassFixture<ServiceTestFixture>
{
    [Fact]
    public async Task RemovedLineMakesTheInvoicePaid_CardWebhookAndEmailFollow_Once()
    {
        await ListenAsync();
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
        await PayAsync(invoice, 50m);
        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        (await CountInvoicePaidAsync()).ShouldBe((0, 0));

        await RemoveAsync(invoice, "Jacket");

        await ShouldHaveStartedOnceAsync(invoice);

        // Saved again without a change of the total
        await EditAsync(invoice, new EditInvoiceDto { EditReason = "Nothing" });
        await ShouldHaveStartedOnceAsync(invoice);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvoiceThatWasPaidBefore_StartsNothingAgain(bool wasPaidByEdit)
    {
        await ListenAsync();
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
        await PayAsync(invoice, wasPaidByEdit ? 50m : 80m);
        if (wasPaidByEdit)
        {
            await RemoveAsync(invoice, "Jacket");
        }

        await ShouldHaveStartedOnceAsync(invoice);

        await EditAsync(invoice, new EditInvoiceDto { EditReason = "More", CustomItems = [new AddCustomItemDto { Name = "Scarf", Sku = "SCARF", Price = 20m, IsPhysicalProduct = false }] });
        (await GetStatusAsync(invoice)).ShouldBe(InvoicePaymentStatus.PartiallyPaid);
        await RemoveAsync(invoice, "Scarf");

        (await GetStatusAsync(invoice)).ShouldBe(InvoicePaymentStatus.Paid);
        await ShouldHaveStartedOnceAsync(invoice);
    }

    [Fact]
    public async Task InvoiceThatIsLoweredWhilePaid_StartsNothing()
    {
        await ListenAsync();
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
        await PayAsync(invoice);
        await ShouldHaveStartedOnceAsync(invoice);

        await RemoveAsync(invoice, "Jacket");

        await ShouldHaveStartedOnceAsync(invoice);
    }

    [Theory]
    [InlineData(40, 0)] // still 10 to pay
    [InlineData(60, 10)] // nothing to pay, but a part was refunded
    public async Task InvoiceThatIsNotPaidAfterTheEdit_StartsNothing(int paid, int refunded)
    {
        await ListenAsync();
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
        await PayAsync(invoice, paid);
        if (refunded > 0)
        {
            await RefundAsync(invoice, refunded);
        }

        await RemoveAsync(invoice, "Jacket");

        (await GetCardsAsync(invoice)).ShouldBeEmpty();
        (await CountInvoicePaidAsync()).ShouldBe((0, 0));
    }

    [Fact]
    public async Task HeldOrder_GetsItsCardWhenItIsReleased()
    {
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
        await HoldAsync(invoice);
        await PayAsync(invoice, 50m);

        await RemoveAsync(invoice, "Jacket");
        (await GetStatusAsync(invoice)).ShouldBe(InvoicePaymentStatus.Paid);
        (await GetCardsAsync(invoice)).ShouldBeEmpty();

        await ReleaseAsync(invoice);
        (await GetCardsAsync(invoice)).ShouldHaveSingleItem().Status.ShouldBe(GiftCardStatus.Active);
    }

    [Fact]
    public async Task DiscountMakesTheInvoicePaid_CardIsIssued()
    {
        await ListenAsync();
        var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
        await PayAsync(invoice, 50m);
        var discount = new Discount
        {
            Name = "Goodwill",
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Automatic,
            Status = DiscountStatus.Active,
            ValueType = DiscountValueType.FixedAmount,
            Value = 30m,
            StartsAt = DateTime.UtcNow.AddDays(-1)
        };
        Fixture.DbContext.Discounts.Add(discount);
        await Fixture.DbContext.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();

        var applied = await Fixture.GetService<IInvoiceService>().ApplyPromotionalDiscountAsync(
            new ApplyPromotionalDiscountParameters { InvoiceId = invoice.Id, DiscountId = discount.Id, AuthorName = "Staff" });

        applied.Success.ShouldBeTrue(string.Join("; ", applied.Messages.Select(m => m.Message)));
        Fixture.DbContext.ChangeTracker.Clear();
        (await GetStatusAsync(invoice)).ShouldBe(InvoicePaymentStatus.Paid);
        await ShouldHaveStartedOnceAsync(invoice);
    }

    [Fact]
    public async Task DownloadsAreMade()
    {
        var builder = Fixture.CreateDataBuilder();
        var root = builder.CreateProductRoot("E-book", builder.CreateTaxGroup("None", 0m));
        root.IsDigitalProduct = true;
        root.SetDigitalDeliveryMethod(DigitalDeliveryMethod.InstantDownload);
        root.SetDigitalFileIds([Guid.NewGuid().ToString()]);
        var product = builder.CreateProduct("E-book", root, price: 50m);
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var invoice = builder.CreateInvoice(total: 80m, customer: builder.CreateCustomer("reader@example.com"));
        invoice.SubTotal = invoice.AdjustedSubTotal = 80m;
        invoice.Tax = 0m;
        var order = builder.CreateOrder(invoice, warehouse, builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m), OrderStatus.Pending);
        builder.CreateLineItem(order, product: product, quantity: 1, amount: 50m, taxRate: 0m);
        builder.CreateLineItem(order, null, name: "Jacket", quantity: 1, amount: 30m, taxRate: 0m);
        await builder.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        await PayAsync(invoice, 50m);
        (await CountLinksAsync()).ShouldBe(0);

        await RemoveAsync(invoice, "Jacket");

        (await CountLinksAsync()).ShouldBe(1);

        async Task<int> CountLinksAsync()
        {
            await using var db = Fixture.CreateDbContext();
            return await db.DownloadLinks.CountAsync(l => l.InvoiceId == invoice.Id);
        }
    }

    /// <summary>The payment that completes the invoice can come in at the same moment as the edit.</summary>
    [Fact]
    public async Task PaymentAndEditAtOnce_IssueOneCard()
    {
        for (var round = 0; round < 4; round++)
        {
            Fixture.ResetDatabase();
            var invoice = await SeedAsync(OrderStatus.ReadyToFulfill, 1, jacketPrice: 30m);
            var request = await GetRemovalAsync(invoice, "Jacket");
            await Task.WhenAll(
                Task.Run(async () =>
                {
                    using var scope = Fixture.CreateScope();
                    (await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(new()
                    {
                        InvoiceId = invoice.Id,
                        ProviderAlias = "stripe",
                        TransactionId = "pi_race",
                        Amount = 50m
                    })).Success.ShouldBeTrue();
                }),
                Task.Run(async () =>
                {
                    using var scope = Fixture.CreateScope();
                    var saved = await scope.ServiceProvider.GetRequiredService<IInvoiceEditService>().EditInvoiceAsync(CreateEdit(invoice, request));
                    saved.Success.ShouldBeTrue(saved.ErrorMessage);
                }));
            Fixture.DbContext.ChangeTracker.Clear();

            (await GetStatusAsync(invoice)).ShouldBe(InvoicePaymentStatus.Paid);
            (await GetCardsAsync(invoice)).ShouldHaveSingleItem();
        }
    }

    // The handlers that the test site does not run, or whose work needs a gateway or a warehouse

    [Fact]
    public async Task FulfilmentHandler_SubmitsTheOrders()
    {
        var (notification, payments) = CreateNotification();
        var invoices = new Mock<IInvoiceService>();
        invoices.Setup(s => s.GetInvoiceAsync(notification.Invoice.Id, It.IsAny<CancellationToken>())).ReturnsAsync(notification.Invoice);
        var submissions = new Mock<IFulfilmentSubmissionService>();
        submissions.Setup(s => s.SubmitOrderAsync(It.IsAny<SubmitFulfilmentOrderParameters>(), It.IsAny<CancellationToken>())).ReturnsAsync(new CrudResult<Order>());

        await new FulfilmentOrderSubmissionHandler(invoices.Object, payments.Object, submissions.Object, NullLogger<FulfilmentOrderSubmissionHandler>.Instance)
            .HandleAsync(notification, CancellationToken.None);

        var orderId = notification.Invoice.Orders!.Single().Id;
        submissions.Verify(s => s.SubmitOrderAsync(
            It.Is<SubmitFulfilmentOrderParameters>(p => p.OrderId == orderId && p.Source == FulfilmentSubmissionSource.PaymentCreated),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SubscriptionHandler_StartsTheSubscriptions()
    {
        var (notification, payments) = CreateNotification();
        var setUp = new Mock<ISubscriptionSetUpService>();

        await new SubscriptionCheckoutHandler(
                new Mock<IInvoiceService>().Object,
                new Mock<ISubscriptionService>().Object,
                Fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                NullLogger<SubscriptionCheckoutHandler>.Instance,
                paymentService: payments.Object,
                subscriptionSetUpService: setUp.Object)
            .HandleAsync(notification, CancellationToken.None);

        setUp.Verify(s => s.SetUpForPaymentAsync(notification.Payment!, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PaymentLinkHandler_ClosesTheLink()
    {
        var (notification, payments) = CreateNotification();
        var links = new Mock<IPaymentLinkService>();
        links.Setup(s => s.GetPaymentLinkForInvoiceAsync(notification.Invoice.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentLinkInfo { PaymentUrl = "https://pay.example/1", ProviderAlias = "stripe", ProviderLinkId = "plink_1" });

        await new PaymentLinkLifecycleHandler(links.Object, payments.Object, NullLogger<PaymentLinkLifecycleHandler>.Instance)
            .HandleAsync(notification, CancellationToken.None);

        links.Verify(s => s.DeactivatePaymentLinkAsync(notification.Invoice.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task ReviewHandler_LooksAtAnInvoiceThatWasNotPaidBefore(bool wasPaidBefore, int looks)
    {
        var (notification, payments) = CreateNotification(wasPaidBefore, InvoicePaymentStatus.PartiallyPaid);

        await new ReviewInvitationTriggerHandler(
                Fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                Fixture.GetService<IMerchelloStoreSettingsService>(),
                Fixture.GetService<IReviewProviderManager>(),
                Fixture.GetService<ReviewFactory>(),
                Fixture.GetService<IMediaUrlResolver>(),
                NullLogger<ReviewInvitationTriggerHandler>.Instance,
                payments.Object)
            .HandleAsync(notification, CancellationToken.None);

        payments.Verify(p => p.GetInvoicePaymentStatusAsync(notification.Invoice.Id, It.IsAny<CancellationToken>()), Times.Exactly(looks));
    }

    private static (InvoicePaidByEditNotification Notification, Mock<IPaymentService> Payments) CreateNotification(
        bool wasPaidBefore = false,
        InvoicePaymentStatus status = InvoicePaymentStatus.Paid)
    {
        var invoice = new Invoice { Id = Guid.NewGuid(), Total = 50m, CurrencyCode = "GBP" };
        invoice.Orders = [new Order { Id = Guid.NewGuid(), InvoiceId = invoice.Id }];
        var payment = new Payment { Id = Guid.NewGuid(), InvoiceId = invoice.Id, Invoice = invoice, Amount = 50m, PaymentSuccess = true, PaymentType = PaymentType.Payment };
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetInvoicePaymentStatusAsync(invoice.Id, It.IsAny<CancellationToken>())).ReturnsAsync(status);
        return (new InvoicePaidByEditNotification(invoice, payment) { WasPaidBefore = wasPaidBefore }, payments);
    }

    /// <summary>Adds a webhook and an email for a paid invoice.</summary>
    private async Task ListenAsync()
    {
        Fixture.DbContext.WebhookSubscriptions.Add(new WebhookSubscription
        {
            Name = "Paid",
            Topic = Constants.WebhookTopics.InvoicePaid,
            TargetUrl = "https://example.com/webhook",
            Secret = "test-secret",
            IsActive = true
        });
        await Fixture.DbContext.SaveChangesAsync();
        Fixture.DbContext.ChangeTracker.Clear();
        (await Fixture.GetService<IEmailConfigurationService>().CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = "Paid",
            Topic = Constants.EmailTopics.InvoicePaid,
            TemplatePath = "/Views/Emails/InvoicePaid.cshtml",
            ToExpression = "customer@example.com",
            SubjectExpression = "Thank you",
            Enabled = true
        })).Success.ShouldBeTrue();
    }

    private async Task<(int Webhooks, int Emails)> CountInvoicePaidAsync()
    {
        await using var db = Fixture.CreateDbContext();
        var deliveries = await db.OutboundDeliveries.AsNoTracking().Where(d => d.Topic == Constants.WebhookTopics.InvoicePaid).ToListAsync();
        return (deliveries.Count(d => d.DeliveryType == OutboundDeliveryType.Webhook), deliveries.Count(d => d.DeliveryType == OutboundDeliveryType.Email));
    }

    private async Task ShouldHaveStartedOnceAsync(Invoice invoice)
    {
        (await GetStatusAsync(invoice)).ShouldBe(InvoicePaymentStatus.Paid);
        (await GetCardsAsync(invoice)).ShouldHaveSingleItem().Status.ShouldBe(GiftCardStatus.Active);
        (await CountInvoicePaidAsync()).ShouldBe((1, 1));
    }

    private async Task RemoveAsync(Invoice invoice, string name) => await EditAsync(invoice, await GetRemovalAsync(invoice, name));

    private async Task<EditInvoiceDto> GetRemovalAsync(Invoice invoice, string name)
    {
        var line = (await GetOrdersAsync(invoice)).SelectMany(o => o.LineItems!).Single(l => l.Name == name);
        return new EditInvoiceDto { EditReason = "Not in stock", RemovedLineItems = [new RemoveLineItemDto { Id = line.Id }] };
    }

    private async Task EditAsync(Invoice invoice, EditInvoiceDto request)
    {
        var saved = await Fixture.GetService<IInvoiceEditService>().EditInvoiceAsync(CreateEdit(invoice, request));
        saved.Success.ShouldBeTrue(saved.ErrorMessage);
        Fixture.DbContext.ChangeTracker.Clear();
    }

    private static EditInvoiceParameters CreateEdit(Invoice invoice, EditInvoiceDto request) =>
        new() { InvoiceId = invoice.Id, AuthorId = Guid.NewGuid(), AuthorName = "Staff", Request = request };

    private Task<InvoicePaymentStatus> GetStatusAsync(Invoice invoice) =>
        Fixture.GetService<IPaymentService>().GetInvoicePaymentStatusAsync(invoice.Id);
}
