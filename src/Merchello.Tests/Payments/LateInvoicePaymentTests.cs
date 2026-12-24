using System.Data.Common;
using System.Net;
using System.Text;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A shopper's payment can be confirmed after checkout already cancelled the invoice it was for. The money must
/// always be recorded and shown to staff, and must never ship or oversell anything on its own.
/// </summary>
[Collection("Integration Tests")]
public class LateInvoicePaymentTests : IClassFixture<ServiceTestFixture>
{
    private const string Email = "late@example.com";

    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkout;
    private readonly ICheckoutSessionService _sessions;
    private readonly IInvoiceService _invoices;
    private readonly IPaymentService _payments;
    private Product _product = null!;
    private Guid _warehouseId;

    public LateInvoicePaymentTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.MockHttpContext.ClearSession();
        _checkout = fixture.GetService<ICheckoutService>();
        _sessions = fixture.GetService<ICheckoutSessionService>();
        _invoices = fixture.GetService<IInvoiceService>();
        _payments = fixture.GetService<IPaymentService>();
    }

    [Theory]
    [InlineData("SW1A 1AA", Email, false)]
    [InlineData("SW1A 2AA", Email, true)]
    [InlineData("SW1A 1AA", "corrected@example.com", true)]
    public async Task PaymentConfirmedAfterTheShopperCorrectedTheirDetails_IsRecordedAndTheOrderIsHeld(
        string postcode, string email, bool wasCancelled)
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var invoice = await CheckOutAsync(basket, session);
        await _sessions.SetInvoiceIdAsync(basket.Id, invoice.Id);
        await SaveAddressesAsync(basket, postcode, email);
        (await LoadAsync(invoice.Id)).IsCancelled.ShouldBe(wasCancelled);

        var status = await PostPaidWebhookAsync(invoice, "pi_1", "evt_1");

        status.ShouldBe(200);
        var stored = await LoadAsync(invoice.Id);
        stored.Payments!.Count(p => p.PaymentSuccess).ShouldBe(1);
        stored.IsCancelled.ShouldBeFalse();
        if (wasCancelled)
        {
            stored.Orders!.ShouldAllBe(o => o.Status == OrderStatus.OnHold);
            stored.Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("pi_1") && n.Description.Contains("on hold"));
        }
    }

    [Fact]
    public async Task PaymentForASupersededInvoice_ReinstatesItOnHoldAndClaimsItsStockAgain()
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        var second = await CheckOutAgainAsync(basket, session);
        (await LoadAsync(first.Id)).IsCancelled.ShouldBeTrue();
        (await ReservedAsync()).ShouldBe(1);

        (await RecordLateAsync(first, "pi_1")).Success.ShouldBeTrue();

        var stored = await LoadAsync(first.Id);
        stored.IsCancelled.ShouldBeFalse();
        stored.Orders!.ShouldAllBe(o => o.Status == OrderStatus.OnHold);
        (await ReservedAsync()).ShouldBe(2);

        // The shopper cannot pay for the same basket a second time
        (await _invoices.GetPaidInvoiceForBasketAsync(basket.Id))!.Id.ShouldBe(first.Id);
        var third = await CreateOrderAsync(basket, session);
        third.Success.ShouldBeFalse();
        (await LoadAsync(second.Id)).Payments.ShouldBeEmpty();
    }

    /// <summary>A 3PL that once held the order must not be able to end the hold that waits for staff.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOldHoldRecord_NeverOwnsTheHoldOfALatePayment(bool isRecordLeftOnTheCancelledOrder)
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        await HoldForProviderAsync(first.Id);
        await CheckOutAgainAsync(basket, session);
        var cancelled = (await LoadAsync(first.Id)).Orders!.Single();
        cancelled.Status.ShouldBe(OrderStatus.Cancelled);
        (cancelled.ProtectedExtendedDataJson ?? "").ShouldNotContain(OrderHoldState.PlacedByKey);
        if (isRecordLeftOnTheCancelledOrder)
        {
            await HoldForProviderAsync(first.Id, OrderStatus.Cancelled); // As older versions left it
        }

        await PostPaidWebhookAsync(first, "pi_1", "evt_1");

        await using var db = _fixture.CreateDbContext();
        var held = await db.Orders.Include(o => o.Invoice).SingleAsync(o => o.InvoiceId == first.Id);
        held.Status.ShouldBe(OrderStatus.OnHold);
        (await OrderHoldState.GetOwnerAsync(db, held, CancellationToken.None)).ShouldBe(OrderHoldOwner.Staff);
        (await OrderHoldState.CanReleaseAsync(db, held, OrderHoldOwner.FulfilmentProvider, CancellationToken.None)).ShouldBeFalse();
    }

    private async Task HoldForProviderAsync(Guid invoiceId, OrderStatus status = OrderStatus.OnHold)
    {
        await using var db = _fixture.CreateDbContext();
        var order = await db.Orders.SingleAsync(o => o.InvoiceId == invoiceId);
        OrderHoldState.SetStatus(order, OrderStatus.OnHold, OrderHoldOwner.FulfilmentProvider);
        order.Status = status;
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task PaymentForASupersededInvoice_WhenTheLastUnitIsGone_NeverOversellsAndTellsStaff()
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 1);
        var first = await CheckOutAsync(basket, session);
        await CheckOutAgainAsync(basket, session);

        (await RecordLateAsync(first, "pi_1")).Success.ShouldBeTrue();

        var stored = await LoadAsync(first.Id);
        stored.Orders!.ShouldAllBe(o => o.Status == OrderStatus.OnHold);
        stored.Notes.ShouldContain(n => n.Description!.Contains("Not enough stock") && n.Description.Contains("Jacket"));
        (await ReservedAsync()).ShouldBe(1);

        // Cancelling the held order hands back exactly what it claimed
        (await _invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = first.Id, Reason = "Refunding", AuthorName = "Staff" }))
            .Success.ShouldBeTrue();
        (await ReservedAsync()).ShouldBe(1);
    }

    /// <summary>
    /// Stock is reserved after the payment is committed. If the server stops in between, staff must still know.
    /// </summary>
    [Fact]
    public async Task ReopenedOrder_SaysItsStockIsNotReserved_UntilItIs()
    {
        const string NotReserved = "Stock is not reserved for the reopened order: Jacket x 1";
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        await CheckOutAgainAsync(basket, session);
        var payment = new Payment
        {
            Id = Guid.NewGuid(),
            InvoiceId = first.Id,
            Amount = first.Total,
            CurrencyCode = first.CurrencyCode,
            PaymentProviderAlias = "stripe",
            TransactionId = "pi_1",
            PaymentSuccess = true,
            DateCreated = DateTime.UtcNow
        };

        // What RecordPaymentAsync commits with the payment, and then the crash
        await using (var db = _fixture.CreateDbContext())
        {
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
            (await LatePaymentHandler.ApplyAsync(db, first.Id, payment, NullLogger.Instance, CancellationToken.None)).ShouldNotBeEmpty();
            await db.SaveChangesAsync();
        }

        var stopped = await LoadAsync(first.Id);
        stopped.Orders!.ShouldAllBe(o => o.Status == OrderStatus.OnHold);
        stopped.Notes.ShouldContain(n => n.Description!.StartsWith(NotReserved) && !n.VisibleToCustomer);

        await using (var db = _fixture.CreateDbContext())
        {
            await LatePaymentHandler.SaveUnclaimedStockAsync(db, first.Id, new Dictionary<Guid, string>(), CancellationToken.None);
        }

        (await LoadAsync(first.Id)).Notes.ShouldNotContain(n => n.Description!.StartsWith("Stock is not reserved"));
    }

    /// <summary>
    /// The stock is reserved after the payment is saved. A cancellation in between cannot give it back, because it is not
    /// reserved yet.
    /// </summary>
    [Fact]
    public async Task ReopenedOrder_CancelledWhileItsStockIsBeingReserved_KeepsNoStock()
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        await CheckOutAgainAsync(basket, session);
        (await ReservedAsync()).ShouldBe(1);
        var inventory = _fixture.GetService<IInventoryService>();
        var slowInventory = new Mock<IInventoryService>();
        slowInventory
            .Setup(i => i.ReserveStockDetailedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid productId, Guid warehouseId, int quantity, Guid? lineItemId, CancellationToken ct) =>
            {
                (await _invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = first.Id, Reason = "Fraud", AuthorName = "Staff" }))
                    .Success.ShouldBeTrue();
                return await inventory.ReserveStockDetailedAsync(productId, warehouseId, quantity, lineItemId, ct);
            });
        slowInventory
            .Setup(i => i.ReleaseReservationAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((Guid productId, Guid warehouseId, int quantity, CancellationToken ct) =>
                inventory.ReleaseReservationAsync(productId, warehouseId, quantity, ct));
        using var scope = _fixture.CreateScope();
        var payments = ActivatorUtilities.CreateInstance<PaymentService>(scope.ServiceProvider, slowInventory.Object);

        (await payments.RecordPaymentAsync(Late(first, "pi_1"))).Success.ShouldBeTrue();

        (await LoadAsync(first.Id)).Orders!.ShouldAllBe(o => o.Status == OrderStatus.Cancelled);
        (await ReservedAsync()).ShouldBe(1);
    }

    /// <summary>
    /// SQL Server may end any transaction to solve a deadlock. The gateway has the money, so the whole recording runs again.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public async Task ADeadlockWhileRecording_NeitherLosesNorRepeatsThePayment(int deadlocks, bool isWrapped)
    {
        var isRecorded = deadlocks < 5;
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        await CheckOutAgainAsync(basket, session);
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        var interceptor = new PaymentDeadlockInterceptor(deadlocks, isWrapped);
        using var scope = _fixture.CreateScope();
        var payments = ActivatorUtilities.CreateInstance<PaymentService>(
            scope.ServiceProvider,
            InterceptedScopeProviderFactory.Create(_fixture, interceptor),
            publisher.Object);

        var recording = payments.RecordPaymentAsync(Late(first, "pi_1"));

        if (isRecorded)
        {
            (await recording).Success.ShouldBeTrue();
        }
        else
        {
            await Should.ThrowAsync<Exception>(recording);
        }

        interceptor.Attempts.ShouldBe(Math.Min(deadlocks + 1, 5));
        var stored = await LoadAsync(first.Id);
        stored.Payments!.Count.ShouldBe(isRecorded ? 1 : 0);
        stored.IsCancelled.ShouldBe(!isRecorded);
        stored.Notes.Count(n => n.Description!.Contains("pi_1")).ShouldBe(isRecorded ? 1 : 0);
        (await ReservedAsync()).ShouldBe(isRecorded ? 2 : 1);
        publisher.Verify(p => p.PublishCancelableAsync(It.IsAny<PaymentCreatingNotification>(), It.IsAny<CancellationToken>()), Times.Once);
        publisher.Invocations.Count(i => i.Arguments[0] is PaymentCreatedNotification).ShouldBe(isRecorded ? 1 : 0);

        // The gateway sends it again
        (await RecordLateAsync(first, "pi_1")).Success.ShouldBeTrue();
        (await LoadAsync(first.Id)).Payments!.Count.ShouldBe(1);
    }

    [Fact]
    public async Task PaymentForAnInvoiceStaffCancelled_IsRecordedButTheInvoiceStaysCancelled()
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var invoice = await CheckOutAsync(basket, session);
        (await _invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Fraud check failed", AuthorName = "Staff" }))
            .Success.ShouldBeTrue();

        (await PostPaidWebhookAsync(invoice, "pi_1", "evt_1")).ShouldBe(200);

        var stored = await LoadAsync(invoice.Id);
        stored.IsCancelled.ShouldBeTrue();
        stored.CancellationReason.ShouldBe("Fraud check failed");
        stored.Orders!.ShouldAllBe(o => o.Status == OrderStatus.Cancelled);
        stored.Payments!.Single().PaymentSuccess.ShouldBeTrue();
        stored.Notes.ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("pi_1") && n.Description.Contains("Refund"));
        (await ReservedAsync()).ShouldBe(0);

        // Nothing is owed a second time while the store still holds this money
        var retry = await CreateOrderAsync(basket, session);
        retry.Success.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoInvoicesForOneBasketBothPaid_OnlyTheFirstPaidCanShip(bool supersededPaysFirst)
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        var second = await CheckOutAgainAsync(basket, session);
        var (paidFirst, paidSecond) = supersededPaysFirst ? (first, second) : (second, first);

        (await RecordLateAsync(paidFirst, "pi_a")).Success.ShouldBeTrue();
        (await RecordLateAsync(paidSecond, "pi_b")).Success.ShouldBeTrue();

        var storedFirst = await LoadAsync(paidFirst.Id);
        var storedSecond = await LoadAsync(paidSecond.Id);
        storedFirst.Payments!.Single().TransactionId.ShouldBe("pi_a");
        storedSecond.Payments!.Single().TransactionId.ShouldBe("pi_b");
        storedSecond.Orders!.ShouldAllBe(o => o.Status == OrderStatus.OnHold || o.Status == OrderStatus.Cancelled);
        storedFirst.Notes.ShouldContain(n => n.Description!.Contains("paid twice") && n.Description.Contains(storedSecond.InvoiceNumber));
        storedSecond.Notes.ShouldContain(n => n.Description!.Contains("paid twice") && n.Description.Contains(storedFirst.InvoiceNumber));
    }

    [Fact]
    public async Task RetriedConfirmations_AddOnePaymentOneNoteAndOneStockClaim()
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        await CheckOutAgainAsync(basket, session);

        (await PostPaidWebhookAsync(first, "pi_1", "evt_1")).ShouldBe(200);
        (await PostPaidWebhookAsync(first, "pi_1", "evt_1")).ShouldBe(200);
        (await PostPaidWebhookAsync(first, "pi_1", "evt_2")).ShouldBe(200);

        var stored = await LoadAsync(first.Id);
        stored.Payments!.Count.ShouldBe(1);
        stored.Notes.Count(n => n.Description!.Contains("pi_1") && n.Description.Contains("on hold")).ShouldBe(1);
        (await ReservedAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task GiftCardPayment_IsStillRefusedOnACancelledInvoice()
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        await CheckOutAgainAsync(basket, session);

        var result = await _payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = first.Id,
            ProviderAlias = Constants.PaymentProviders.Aliases.GiftCard,
            TransactionId = $"gc:{Guid.NewGuid():N}:{Guid.NewGuid():N}",
            Amount = first.Total,
            AllowRecordOnExpiredInvoice = true
        });

        result.Success.ShouldBeFalse();
        (await LoadAsync(first.Id)).IsCancelled.ShouldBeTrue();
    }

    [Fact]
    public async Task ChargeThatFinishesAfterTheInvoiceWasCancelled_IsRecorded()
    {
        var (basket, session) = await SeedCheckoutAsync(stock: 5);
        var first = await CheckOutAsync(basket, session);
        var provider = new Mock<IPaymentProvider>();
        provider.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "worldpay", DisplayName = "WorldPay" });
        provider
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                // The shopper waited long enough and chose to pay another way
                await using (var db = _fixture.CreateDbContext())
                {
                    var invoice = await db.Invoices.SingleAsync(i => i.Id == first.Id);
                    invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc).ShouldBeTrue();
                    await db.SaveChangesAsync();
                }

                _fixture.DbContext.ChangeTracker.Clear();
                await CheckOutAgainAsync(basket, session);
                return PaymentResult.Completed("wp_1", first.Total);
            });
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync("worldpay", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(provider.Object, new PaymentProviderSetting { ProviderAlias = "worldpay", IsEnabled = true }));

        var result = await _payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = first.Id,
            ProviderAlias = "worldpay",
            Amount = first.Total,
            PaymentMethodToken = "tok_1"
        });

        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        var stored = await LoadAsync(first.Id);
        stored.Payments!.Single().TransactionId.ShouldBe("wp_1");
        stored.Orders!.ShouldAllBe(o => o.Status == OrderStatus.OnHold);
    }

    private async Task<(Basket Basket, CheckoutSession Session)> SeedCheckoutAsync(int stock)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Jacket", builder.CreateTaxGroup("Zero", 0m));
        _product = builder.CreateProduct("Jacket", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(_product, warehouse, stock: stock, trackStock: true);
        await builder.SaveChangesAsync();
        _warehouseId = warehouse.Id;

        var basket = _checkout.CreateBasket("USD", "$");
        basket.BillingAddress = builder.CreateTestAddress(email: Email, countryCode: "GB");
        basket.ShippingAddress = builder.CreateTestAddress(email: Email, countryCode: "GB");
        await _checkout.AddToBasketAsync(basket, _checkout.CreateLineItem(_product, 1), "GB");
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var initialized = await _checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters
        {
            Basket = basket,
            CountryCode = "GB",
            AutoSelectShipping = true,
            Email = Email
        });
        initialized.Success.ShouldBeTrue();
        var ready = initialized.ResultObject!.Basket;
        _fixture.DbContext.ChangeTracker.Clear();
        return (ready, new CheckoutSession
        {
            BasketId = ready.Id,
            BillingAddress = ready.BillingAddress,
            ShippingAddress = ready.ShippingAddress,
            SelectedShippingOptions = initialized.ResultObject.GroupingResult.Groups.ToDictionary(
                g => g.GroupId,
                g => g.AvailableShippingOptions.First().SelectionKey)
        });
    }

    private Task<CrudResult<Invoice>> CreateOrderAsync(Basket basket, CheckoutSession session) =>
        _invoices.CreateOrderFromBasketAsync(basket, session, suppressNotifications: true);

    private async Task<Invoice> CheckOutAsync(Basket basket, CheckoutSession session)
    {
        var result = await CreateOrderAsync(basket, session);
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }

    private async Task<Invoice> CheckOutAgainAsync(Basket basket, CheckoutSession session)
    {
        basket.DateUpdated = DateTime.UtcNow.AddMinutes(1);
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        return await CheckOutAsync(basket, session);
    }

    private async Task SaveAddressesAsync(Basket basket, string postcode, string email)
    {
        var address = new AddressDto
        {
            Name = "Late Buyer",
            AddressOne = "124 Test Street",
            TownCity = "London",
            PostalCode = postcode,
            Country = "United Kingdom",
            CountryCode = "GB",
            Email = email
        };
        (await _checkout.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = email,
            BillingAddress = address,
            ShippingAddress = address,
            ShippingSameAsBilling = true
        })).ResultObject.ShouldNotBeNull();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Task<CrudResult<Payment>> RecordLateAsync(Invoice invoice, string transactionId) =>
        _payments.RecordPaymentAsync(Late(invoice, transactionId));

    private static RecordPaymentParameters Late(Invoice invoice, string transactionId) => new()
    {
        InvoiceId = invoice.Id,
        ProviderAlias = "stripe",
        TransactionId = transactionId,
        Amount = invoice.Total,
        CurrencyCode = invoice.CurrencyCode,
        AllowRecordOnExpiredInvoice = true
    };

    private async Task<int> PostPaidWebhookAsync(Invoice invoice, string transactionId, string eventId)
    {
        var stripe = new Mock<IPaymentProvider>();
        stripe.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = "stripe", DisplayName = "Stripe" });
        stripe
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        stripe
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = WebhookEventType.PaymentCompleted,
                EventId = eventId,
                TransactionId = transactionId,
                InvoiceId = invoice.Id,
                Amount = invoice.Total,
                CurrencyCode = invoice.CurrencyCode
            });
        var providers = new Mock<IPaymentProviderManager>();
        providers
            .Setup(m => m.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(stripe.Object, new PaymentProviderSetting { ProviderAlias = "stripe", IsEnabled = true }));
        var security = new Mock<IWebhookSecurityService>();
        security.Setup(s => s.IsRateLimited(It.IsAny<string>(), It.IsAny<string?>())).Returns(false);
        security
            .Setup(s => s.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.20");
        http.Request.Method = "POST";
        http.Request.ContentType = "application/json";
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        var controller = new PaymentWebhookController(
            providers.Object,
            _payments,
            _invoices,
            security.Object,
            NullLogger<PaymentWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var response = await controller.HandleWebhook("stripe", CancellationToken.None);
        _fixture.DbContext.ChangeTracker.Clear();
        return response switch
        {
            ObjectResult o => o.StatusCode ?? 200,
            StatusCodeResult s => s.StatusCode,
            _ => 0
        };
    }

    private async Task<Invoice> LoadAsync(Guid invoiceId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .Include(i => i.Orders)
            .SingleAsync(i => i.Id == invoiceId);
    }

    private async Task<int> ReservedAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.ProductWarehouses
            .AsNoTracking()
            .Where(pw => pw.ProductId == _product.Id && pw.WarehouseId == _warehouseId)
            .Select(pw => pw.ReservedStock)
            .SingleAsync();
    }

    /// <summary>
    /// Fails the first inserts of a payment, bare or wrapped the way EF Core does it on SQL Server.
    /// </summary>
    private sealed class PaymentDeadlockInterceptor(int deadlocks, bool isWrapped) : DbCommandInterceptor
    {
        public int Attempts { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            FailWhenDue(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            FailWhenDue(command);
            return ValueTask.FromResult(result);
        }

        private void FailWhenDue(DbCommand command)
        {
            if (!command.CommandText.Replace('[', '"').Replace(']', '"').Contains("INSERT INTO \"merchelloPayments\"") ||
                ++Attempts > deadlocks)
            {
                return;
            }

            var deadlock = SqlServerDeadlock.CreateException();
            throw isWrapped ? new InvalidOperationException("An exception has been raised that is likely due to a transient failure.", deadlock) : deadlock;
        }
    }
}
