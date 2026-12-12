using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Notifications.DraftOrder;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.DraftOrders;

/// <summary>
/// Post-audit regressions for draft orders:
/// C-06: the payment link's "paid / payment in progress" decision lives in the service (CalculatePaymentStatus +
/// the time-bounded pending-payment window), so a stale pending marker no longer reports an unpaid draft as paid.
/// CC-6: the post-commit "mark as paid" payment of ConvertToInvoiceAsync is non-cancellable and exception-isolated,
/// failures are surfaced as a warning, notifications are always published, and a retry records the payment once.
/// </summary>
[Collection("Integration Tests")]
public class PostAuditDraftOrderPaymentStateTests
{
    private const string AlreadyPaidMessage = "This draft order has already been paid.";
    private const string PaymentInProgressFragment = "being processed";

    private readonly ServiceTestFixture _fixture;

    public PostAuditDraftOrderPaymentStateTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
    }

    // =========================================================================
    // C-06: payment link state for the draft's converted checkout invoice
    // =========================================================================

    [Fact]
    public async Task C06_StalePendingPaymentMarker_PaymentLinkStaysUsable()
    {
        var setup = await CreateDraftWithCheckoutInvoiceAsync();
        // Older than the pending-async-payment window used by the unpaid invoice expiration job (14 days)
        await SetPendingPaymentMarkerAsync(setup.CheckoutInvoice.Id, DateTime.UtcNow.AddDays(-15));

        var preview = await CreateController().GetDraftPreview(setup.Token);
        preview.ShouldBeOfType<OkObjectResult>();

        // The shopper can start a new checkout and place it: the stale attempt is superseded
        var newInvoice = await CheckoutViaPaymentLinkAsync(setup.Token, setup.ShippingOptionId);
        newInvoice.Id.ShouldNotBe(setup.CheckoutInvoice.Id);

        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == setup.CheckoutInvoice.Id)).IsCancelled.ShouldBeTrue();
        (await db.DraftOrders.AsNoTracking().SingleAsync(d => d.Id == setup.Draft.Id)).ConvertedInvoiceId.ShouldBe(newInvoice.Id);
    }

    [Fact]
    public async Task C06_FreshPendingPaymentMarker_ReportsPaymentInProgress_NotPaid()
    {
        var setup = await CreateDraftWithCheckoutInvoiceAsync();
        await SetPendingPaymentMarkerAsync(setup.CheckoutInvoice.Id, DateTime.UtcNow.AddMinutes(-5));

        var preview = await CreateController().GetDraftPreview(setup.Token);
        var previewGone = preview.ShouldBeOfType<ObjectResult>();
        previewGone.StatusCode.ShouldBe(StatusCodes.Status410Gone);
        var previewError = ReadError(previewGone);
        previewError.ShouldContain(PaymentInProgressFragment);
        previewError.ShouldNotBe(AlreadyPaidMessage);

        var start = await CreateController().StartDraftCheckout(setup.Token);
        var startGone = start.ShouldBeOfType<ObjectResult>();
        startGone.StatusCode.ShouldBe(StatusCodes.Status410Gone);
        ReadError(startGone).ShouldContain(PaymentInProgressFragment);
    }

    [Fact]
    public async Task C06_FullyPaidConvertedInvoice_Returns410AlreadyPaid()
    {
        var setup = await CreateDraftWithCheckoutInvoiceAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            db.Payments.Add(_fixture.GetService<PaymentFactory>().CreateManualPayment(
                setup.CheckoutInvoice.Id,
                setup.CheckoutInvoice.Total,
                setup.CheckoutInvoice.CurrencyCode,
                setup.CheckoutInvoice.StoreCurrencyCode ?? setup.CheckoutInvoice.CurrencyCode,
                pricingExchangeRate: null,
                paymentMethod: "Bank Transfer"));
            await db.SaveChangesAsync();
        }

        var preview = await CreateController().GetDraftPreview(setup.Token);
        var previewGone = preview.ShouldBeOfType<ObjectResult>();
        previewGone.StatusCode.ShouldBe(StatusCodes.Status410Gone);
        ReadError(previewGone).ShouldBe(AlreadyPaidMessage);

        var start = await CreateController().StartDraftCheckout(setup.Token);
        var startGone = start.ShouldBeOfType<ObjectResult>();
        startGone.StatusCode.ShouldBe(StatusCodes.Status410Gone);
        ReadError(startGone).ShouldBe("This payment link is no longer active.");
    }

    // =========================================================================
    // CC-6: ConvertToInvoiceAsync "mark as paid" after the conversion commits
    // =========================================================================

    [Fact]
    public async Task CC6_MarkAsPaidPaymentFails_ConversionWarnsAndPublishes_RetryRecordsPaymentExactlyOnce()
    {
        var draft = await CreateConvertibleDraftAsync();
        var realPaymentService = _fixture.GetService<IPaymentService>();
        var recordAttempts = 0;
        var paymentService = CreatePaymentServiceMock(realPaymentService, (parameters, token) =>
        {
            if (Interlocked.Increment(ref recordAttempts) == 1)
            {
                var failed = new CrudResult<Payment>();
                failed.AddErrorMessage("Simulated payment store outage");
                return Task.FromResult(failed);
            }

            return realPaymentService.RecordPaymentAsync(parameters, token);
        });
        var publisher = new RecordingNotificationPublisher();
        var service = CreateDraftOrderService(paymentService.Object, publisher);
        var convert = new ConvertDraftOrderParameters { DraftOrderId = draft.Id, MarkAsPaid = true, PerformedBy = "Admin" };

        var first = await service.ConvertToInvoiceAsync(convert);

        first.Success.ShouldBeTrue(string.Join("; ", first.Messages.Select(m => m.Message)));
        var invoice = first.ResultObject.ShouldNotBeNull();
        first.Messages.ShouldContain(m =>
            m.ResultMessageType == ResultMessageType.Warning &&
            m.Message != null &&
            m.Message.Contains("payment could not be recorded", StringComparison.OrdinalIgnoreCase));
        publisher.Published.ShouldContain(n => n is InvoiceSavedNotification);
        publisher.Published.ShouldContain(n => n is OrderCreatedNotification);
        publisher.Published.ShouldContain(n => n is DraftOrderConvertedNotification);
        (await LoadPaymentsAsync(invoice.Id)).ShouldBeEmpty();

        // Retry: the draft is already completed, the missing payment is recorded (idempotently)
        var second = await service.ConvertToInvoiceAsync(convert);
        second.Success.ShouldBeTrue(string.Join("; ", second.Messages.Select(m => m.Message)));
        second.ResultObject!.Id.ShouldBe(invoice.Id);
        second.Messages.ShouldNotContain(m => m.ResultMessageType == ResultMessageType.Warning);

        var third = await service.ConvertToInvoiceAsync(convert);
        third.Success.ShouldBeTrue();
        third.ResultObject!.Id.ShouldBe(invoice.Id);

        var payments = await LoadPaymentsAsync(invoice.Id);
        var payment = payments.ShouldHaveSingleItem();
        payment.IdempotencyKey.ShouldBe($"draft-pay-{draft.Id:N}");
        payment.Amount.ShouldBe(invoice.Total);
        payment.CaptureStatus.ShouldBe(PaymentCaptureStatus.Captured);
    }

    [Fact]
    public async Task CC6_RequestCancelledAfterCommit_PaymentAndNotificationsStillComplete()
    {
        var draft = await CreateConvertibleDraftAsync();
        var realPaymentService = _fixture.GetService<IPaymentService>();
        using var requestAborted = new CancellationTokenSource();
        var paymentService = CreatePaymentServiceMock(realPaymentService, (parameters, token) =>
        {
            // The client disconnects right after the conversion committed
            requestAborted.Cancel();
            return realPaymentService.RecordPaymentAsync(parameters, token);
        });
        var publisher = new RecordingNotificationPublisher();
        var service = CreateDraftOrderService(paymentService.Object, publisher);

        var result = await service.ConvertToInvoiceAsync(
            new ConvertDraftOrderParameters { DraftOrderId = draft.Id, MarkAsPaid = true, PerformedBy = "Admin" },
            requestAborted.Token);

        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        var invoice = result.ResultObject.ShouldNotBeNull();
        (await LoadPaymentsAsync(invoice.Id)).ShouldHaveSingleItem().IdempotencyKey.ShouldBe($"draft-pay-{draft.Id:N}");
        publisher.Published.ShouldContain(n => n is InvoiceSavedNotification);
        publisher.Published.ShouldContain(n => n is OrderCreatedNotification);
        publisher.Published.ShouldContain(n => n is DraftOrderConvertedNotification);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private sealed record DraftCheckoutSetup(string Token, DraftOrder Draft, Invoice CheckoutInvoice, Guid ShippingOptionId);

    private async Task<DraftCheckoutSetup> CreateDraftWithCheckoutInvoiceAsync()
    {
        var draftService = _fixture.GetService<IDraftOrderService>();
        var (draft, shippingOptionId) = await CreateDraftAsync(draftService, "c06-buyer@test.com");

        var link = await draftService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
        {
            DraftOrderId = draft.Id,
            BaseOriginUrl = "https://shop.test"
        });
        link.Success.ShouldBeTrue(string.Join("; ", link.Messages.Select(m => m.Message)));
        var token = link.ResultObject!.Token;

        var checkoutInvoice = await CheckoutViaPaymentLinkAsync(token, shippingOptionId);
        return new DraftCheckoutSetup(token, draft, checkoutInvoice, shippingOptionId);
    }

    private async Task<DraftOrder> CreateConvertibleDraftAsync()
    {
        var (draft, _) = await CreateDraftAsync(_fixture.GetService<IDraftOrderService>(), "cc6-buyer@test.com");
        return draft;
    }

    private async Task<(DraftOrder Draft, Guid ShippingOptionId)> CreateDraftAsync(IDraftOrderService draftService, string email)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Quote Warehouse", "US");
        var shippingOption = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        shippingOption.SetShippingCosts([new ShippingCost { CountryCode = "US", Cost = 5m }]);
        var customer = builder.CreateCustomer(email);
        var root = builder.CreateProductRoot("Quote Unit");
        var product = builder.CreateProduct("Quote Unit", root, price: 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 0, trackStock: true);
        await builder.SaveChangesAsync();

        var created = await draftService.CreateAsync(new CreateDraftOrderDto
        {
            CustomerId = customer.Id,
            CustomerEmail = customer.Email,
            CurrencyCode = "USD",
            BillingAddress = new AddressDto
            {
                Name = "Quote Buyer",
                AddressOne = "10 Corp Way",
                TownCity = "Boston",
                PostalCode = "02110",
                CountryCode = "US",
                Email = customer.Email
            },
            ShippingSameAsBilling = true,
            SelectedShippingOptionId = shippingOption.Id,
            ShippingAmount = 5m,
            ReserveInventory = false,
            LineItems =
            [
                new CreateDraftOrderLineItemDto
                {
                    ProductId = product.Id,
                    WarehouseId = warehouse.Id,
                    Sku = product.Sku,
                    Name = "Quote Unit",
                    Quantity = 1,
                    UnitPrice = 100m,
                    IsTaxable = false
                }
            ]
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        return (created.ResultObject!, shippingOption.Id);
    }

    private async Task<Invoice> CheckoutViaPaymentLinkAsync(string token, Guid shippingOptionId)
    {
        var checkoutService = _fixture.GetService<ICheckoutService>();
        var checkoutSessionService = _fixture.GetService<ICheckoutSessionService>();

        var start = await CreateController().StartDraftCheckout(token);
        var ok = start.ShouldBeOfType<OkObjectResult>();
        var basketId = (Guid)ok.Value!.GetType().GetProperty("basketId")!.GetValue(ok.Value)!;

        var basket = (await checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }))!;
        var session = await checkoutSessionService.GetSessionAsync(basket.Id);
        var groups = await checkoutService.GetOrderGroupsAsync(new GetOrderGroupsParameters { Basket = basket, Session = session });
        groups.Success.ShouldBeTrue(string.Join("; ", groups.Errors));
        session.SelectedShippingOptions = new Dictionary<Guid, string>
        {
            [groups.Groups[0].GroupId] = $"so:{shippingOptionId}"
        };

        var created = await _fixture.GetService<IInvoiceService>().CreateOrderFromBasketAsync(basket, session);
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        return created.ResultObject!;
    }

    private DraftOrderCheckoutController CreateController()
    {
        var controller = new DraftOrderCheckoutController(
            _fixture.GetService<IDraftOrderService>(),
            _fixture.GetService<ICheckoutService>(),
            _fixture.GetService<ICheckoutSessionService>(),
            _fixture.GetService<LineItemFactory>(),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { StoreCurrencyCode = "USD", EnableCheckout = true }),
            invoiceService: _fixture.GetService<IInvoiceService>());
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private async Task SetPendingPaymentMarkerAsync(Guid invoiceId, DateTime initiatedUtc)
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using var scope = scopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync(async db =>
        {
            var tracked = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
            tracked.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = initiatedUtc.ToString("O");
            await db.SaveChangesAsync();
            return true;
        });
        scope.Complete();
    }

    private static string ReadError(ObjectResult result) =>
        result.Value!.GetType().GetProperty("error")!.GetValue(result.Value)!.ToString()!;

    private DraftOrderService CreateDraftOrderService(IPaymentService paymentService, IMerchelloNotificationPublisher publisher) =>
        ActivatorUtilities.CreateInstance<DraftOrderService>(
            _fixture.GetService<IServiceProvider>(),
            paymentService,
            publisher);

    /// <summary>
    /// Payment service whose RecordPaymentAsync is scripted by the test; payment status calculation stays the real one.
    /// </summary>
    private static Mock<IPaymentService> CreatePaymentServiceMock(
        IPaymentService realPaymentService,
        Func<RecordPaymentParameters, CancellationToken, Task<CrudResult<Payment>>> recordPayment)
    {
        var mock = new Mock<IPaymentService>(MockBehavior.Strict);
        mock.Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns<CalculatePaymentStatusParameters>(realPaymentService.CalculatePaymentStatus);
        mock.Setup(p => p.RecordPaymentAsync(It.IsAny<RecordPaymentParameters>(), It.IsAny<CancellationToken>()))
            .Returns(recordPayment);
        return mock;
    }

    private async Task<List<Payment>> LoadPaymentsAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoiceId).ToListAsync();
    }

    /// <summary>
    /// Records published notifications and, like the real handler pipeline, honours the cancellation token.
    /// </summary>
    private sealed class RecordingNotificationPublisher : IMerchelloNotificationPublisher
    {
        public List<INotification> Published { get; } = [];

        public Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification
        {
            cancellationToken.ThrowIfCancellationRequested();
            Published.Add(notification);
            return Task.CompletedTask;
        }

        public Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : ICancelableNotification
        {
            cancellationToken.ThrowIfCancellationRequested();
            Published.Add(notification);
            return Task.FromResult(true);
        }
    }
}
