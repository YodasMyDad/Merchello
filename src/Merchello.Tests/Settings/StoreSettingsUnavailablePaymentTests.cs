using System.Text;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// No money moves while the store settings cannot be read, and money that did move is always recorded.
/// </summary>
[Collection("Integration Tests")]
public class StoreSettingsUnavailablePaymentTests : IClassFixture<ServiceTestFixture>
{
    private const string ProviderAlias = "test-gateway";

    private readonly ServiceTestFixture _fixture;
    private readonly Mock<IPaymentProvider> _gateway = new();
    private readonly Mock<IMerchelloStoreSettingsService> _settings = new();
    private bool _isUnavailable = true;
    private int _charges;

    public StoreSettingsUnavailablePaymentTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _settings
            .Setup(x => x.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Read);
        _settings.Setup(x => x.GetRuntimeSettings()).Returns(Read);

        _gateway.SetupGet(x => x.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = ProviderAlias, DisplayName = "Test gateway", SupportsVaultedPayments = true
        });
        _gateway.Setup(x => x.GetAvailablePaymentMethods()).Returns([]);
        _gateway
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Charge);
        _gateway
            .Setup(x => x.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Charge);
        _fixture.PaymentProviderManagerMock
            .Setup(x => x.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                _gateway.Object,
                new PaymentProviderSetting { ProviderAlias = ProviderAlias, IsEnabled = true, IsVaultingEnabled = true }));
    }

    [Fact]
    public async Task Payment_IsNotSentToTheGateway_AndCanBeTriedAgain()
    {
        var invoice = await CreateInvoiceAsync();
        var payments = Create<PaymentService>(_settings.Object);

        var failed = await ProcessAsync(payments, invoice.Id);

        failed.Success.ShouldBeFalse();
        // Not a decline: the shopper may be back from a payment page that already took the money
        failed.ResultObject!.PaymentResult!.IsTransientFailure.ShouldBeTrue();
        _charges.ShouldBe(0);

        _isUnavailable = false;
        (await ProcessAsync(payments, invoice.Id)).Success.ShouldBeTrue();
        _charges.ShouldBe(1);
        (await LoadPaymentsAsync(invoice.Id)).ShouldHaveSingleItem().Amount.ShouldBe(100m);
    }

    [Fact]
    public async Task SavedCard_IsNotCharged()
    {
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer("saved@example.com");
        var invoice = data.CreateInvoice(total: 100m, customer: customer);
        var savedCard = data.CreateSavedPaymentMethod(customer, providerAlias: ProviderAlias, expiryYear: DateTime.UtcNow.Year + 2);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var service = Create<SavedPaymentMethodService>(_settings.Object);
        var parameters = new ChargeSavedMethodParameters { InvoiceId = invoice.Id, SavedPaymentMethodId = savedCard.Id, IdempotencyKey = "key-1" };

        (await service.ChargeAsync(parameters)).ResultObject!.IsTransientFailure.ShouldBeTrue();
        _charges.ShouldBe(0);

        _isUnavailable = false;
        (await service.ChargeAsync(parameters)).ResultObject!.Success.ShouldBeTrue();
        _charges.ShouldBe(1);
    }

    [Fact]
    public async Task Webhook_AsksTheGatewayToSendItAgain_AndThenRecordsTheMoney()
    {
        var invoice = await CreateInvoiceAsync();

        (await SendPaidWebhookAsync(invoice.Id)).ShouldBeOfType<ObjectResult>()
            .StatusCode.ShouldBe(StatusCodes.Status500InternalServerError);
        (await LoadPaymentsAsync(invoice.Id)).ShouldBeEmpty();

        _isUnavailable = false;
        (await SendPaidWebhookAsync(invoice.Id)).ShouldBeOfType<OkObjectResult>();
        (await LoadPaymentsAsync(invoice.Id)).ShouldHaveSingleItem().Amount.ShouldBe(100m);
    }

    [Fact]
    public async Task ReturnFromThePaymentPage_ForACancelledOrder_StaysOpenUntilTheMoneyCanBeRecorded()
    {
        var shopper = new CheckoutPaymentTestDriver(_fixture, _settings.Object);
        _isUnavailable = false;
        await shopper.StartCheckoutAsync();
        var invoice = await shopper.OpenPaymentFormForInvoiceAsync();
        await shopper.SaveAddressAsync(postcode: "SW1A 2AA");
        shopper.GatewayAnswers(PaymentResult.Completed("pi_1", invoice.Total));

        _isUnavailable = true;
        var early = await shopper.ReturnAsync(invoice.Id, "pi_1");
        early.Success.ShouldBeTrue();
        early.PaymentId.ShouldBeNull();
        (await LoadPaymentsAsync(invoice.Id)).ShouldBeEmpty();

        _isUnavailable = false;
        (await shopper.ReturnAsync(invoice.Id, "pi_1")).Success.ShouldBeTrue();
        (await LoadPaymentsAsync(invoice.Id)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task CardConfirmedInTheBrowser_WaitsOnTheReturnPageUntilTheMoneyCanBeRecorded()
    {
        var shopper = new CheckoutPaymentTestDriver(_fixture, _settings.Object);
        _isUnavailable = false;
        await shopper.StartCheckoutAsync();
        var invoice = await shopper.OpenPaymentFormForInvoiceAsync();
        shopper.GatewayAnswers(PaymentResult.Completed("pi_1", invoice.Total));

        _isUnavailable = true;
        var early = await shopper.SubmitConfirmedPaymentAsync(invoice.Id, "pi_1");
        early.Success.ShouldBeTrue();
        early.Status.ShouldBe("pending");
        early.RedirectUrl.ShouldNotBeNull().ShouldContain("payment_intent=pi_1");
        (await LoadPaymentsAsync(invoice.Id)).ShouldBeEmpty();

        _isUnavailable = false;
        (await shopper.ReturnAsync(invoice.Id, "pi_1")).Success.ShouldBeTrue();
        (await LoadPaymentsAsync(invoice.Id)).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ManualPaymentAndVoid_ChangeNothing()
    {
        var invoice = await CreateInvoiceAsync();
        var payments = Create<PaymentService>(_settings.Object);
        var manual = new RecordManualPaymentParameters { InvoiceId = invoice.Id, Amount = 100m, PaymentMethod = "Bank transfer" };

        await Should.ThrowAsync<StoreSettingsUnavailableException>(() => payments.RecordManualPaymentAsync(manual));
        await Should.ThrowAsync<StoreSettingsUnavailableException>(() => payments.BatchMarkAsPaidAsync(
            new BatchMarkAsPaidParameters { InvoiceIds = [invoice.Id], PaymentMethod = "Bank transfer" }));
        (await LoadPaymentsAsync(invoice.Id)).ShouldBeEmpty();

        _isUnavailable = false;
        (await payments.RecordManualPaymentAsync(manual)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task OrderStatus_DoesNotChange_WhenItsTaxAndSubscriptionsCouldNotFollow()
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        var order = data.CreateOrder(invoice, status: OrderStatus.OnHold);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var invoices = Create<Merchello.Core.Accounting.Services.InvoiceService>(_settings.Object);
        var release = new Merchello.Core.Accounting.Services.Parameters.UpdateOrderStatusParameters
        {
            OrderId = order.Id, NewStatus = OrderStatus.ReadyToFulfill
        };

        await Should.ThrowAsync<StoreSettingsUnavailableException>(() => invoices.UpdateOrderStatusAsync(release));
        await Should.ThrowAsync<StoreSettingsUnavailableException>(() => invoices.CancelOrderAsync(order.Id, "Test"));
        await Should.ThrowAsync<StoreSettingsUnavailableException>(() => invoices.CancelInvoiceAsync(
            new Merchello.Core.Accounting.Services.Parameters.CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Test" }));
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(x => x.Id == order.Id)).Status.ShouldBe(OrderStatus.OnHold);

        _isUnavailable = false;
        (await invoices.UpdateOrderStatusAsync(release)).Success.ShouldBeTrue();
    }

    [Fact]
    public async Task DatabaseFailsDuringThePayment_TheRestStillUsesTheSettingsOfTheStore()
    {
        var storeKey = $"store-{Guid.NewGuid():N}";
        await SeedStoreAsync(storeKey);
        var settingsTable = new FailingReadInterceptor("merchelloStores");
        var server = new StoreSettingsTestServer(_fixture, storeKey, settingsTable);
        _gateway
            .Setup(x => x.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await server.Cache.RemoveByTagAsync(Merchello.Core.Constants.CacheTags.StoreSettings);
                Merchello.Core.Settings.Services.MerchelloStoreSettingsService.ClearRuntimeSnapshotCache();
                settingsTable.Error = () => new TimeoutException("Execution Timeout Expired.");
                return Charge();
            });
        Merchello.Core.Shared.Models.MerchelloSettings? seenByHandlers = null;
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher
            .Setup(x => x.PublishAsync(It.IsAny<PaymentCreatedNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async () => seenByHandlers = (await server.Service.GetRuntimeSettingsAsync()).Merchello);
        var invoice = await CreateInvoiceAsync();

        var result = await ProcessAsync(Create<PaymentService>(server.Service, publisher.Object), invoice.Id);

        result.Success.ShouldBeTrue();
        (await LoadPaymentsAsync(invoice.Id)).ShouldHaveSingleItem();
        settingsTable.Failures.ShouldBeGreaterThan(0);
        seenByHandlers.ShouldNotBeNull().StoreCurrencyCode.ShouldBe("GBP");
        seenByHandlers.PricesIncludeTax.ShouldBeTrue();
    }

    [Fact]
    public async Task Discount_IsNotCalculatedInTheWrongCurrency()
    {
        var basket = new Basket { Id = Guid.NewGuid() };
        var discounts = Create<CheckoutDiscountService>(_settings.Object);

        await Should.ThrowAsync<StoreSettingsUnavailableException>(() => discounts.AddDiscountToBasketAsync(
            new AddDiscountToBasketParameters { Basket = basket, Amount = 10m, DiscountValueType = DiscountValueType.FixedAmount }));
        basket.LineItems.ShouldBeEmpty();
    }

    [Fact]
    public async Task NewBasket_UsesTheCurrencyOfTheStore_OrFails()
    {
        var storeKey = $"store-{Guid.NewGuid():N}";
        await SeedStoreAsync(storeKey);
        var settingsTable = new FailingReadInterceptor("merchelloStores") { Error = () => new TimeoutException() };
        var server = new StoreSettingsTestServer(_fixture, storeKey, settingsTable);
        var checkout = Create<CheckoutService>(server.Service);

        Should.Throw<StoreSettingsUnavailableException>(() => checkout.CreateBasket());
        settingsTable.Error = null;
        checkout.CreateBasket().Currency.ShouldBe("GBP");
    }

    private MerchelloStoreRuntimeSettings Read() => _isUnavailable
        ? throw new StoreSettingsUnavailableException("default", new TimeoutException())
        : _fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettings();

    private PaymentResult Charge()
    {
        _charges++;
        return PaymentResult.Completed("txn-1", 100m);
    }

    private T Create<T>(params object[] services) =>
        ActivatorUtilities.CreateInstance<T>(_fixture.GetService<IServiceProvider>(), services);

    private static Task<Merchello.Core.Shared.Models.CrudResult<Payment>> ProcessAsync(IPaymentService payments, Guid invoiceId) =>
        payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId, ProviderAlias = ProviderAlias, Amount = 100m, IdempotencyKey = "key-1"
        });

    private async Task<Invoice> CreateInvoiceAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private Task<List<Payment>> LoadPaymentsAsync(Guid invoiceId) =>
        _fixture.DbContext.Payments.AsNoTracking().Where(x => x.InvoiceId == invoiceId && x.PaymentSuccess).ToListAsync();

    private async Task SeedStoreAsync(string storeKey)
    {
        _fixture.DbContext.MerchelloStores.Add(new MerchelloStore
        {
            StoreKey = storeKey,
            DisplayName = "UK",
            StoreName = "UK",
            StoreCurrencyCode = "GBP",
            PricesIncludeTax = true,
            SetupCompleted = true
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<IActionResult> SendPaidWebhookAsync(Guid invoiceId)
    {
        _gateway
            .Setup(x => x.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _gateway
            .Setup(x => x.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WebhookProcessingResult.Successful(
                WebhookEventType.PaymentCompleted,
                transactionId: "txn-webhook",
                invoiceId: invoiceId,
                amount: 100m,
                eventId: "evt-1"));
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        var controller = new PaymentWebhookController(
            _fixture.PaymentProviderManagerMock.Object,
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<IInvoiceService>(),
            Create<WebhookSecurityService>(),
            NullLogger<PaymentWebhookController>.Instance,
            storeSettingsService: _settings.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        return await controller.HandleWebhook(ProviderAlias, CancellationToken.None);
    }
}
