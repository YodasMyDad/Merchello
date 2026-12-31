using System.Globalization;
using System.Text;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A payment got no clear answer, checkout then replaced the invoice, and the shopper retried with the same key. The
/// gateway derives its reference from the invoice, so it must be asked about the first payment, not for a second one.
/// </summary>
[Collection("Integration Tests")]
public class RetryOnNewInvoiceTests : IClassFixture<ServiceTestFixture>
{
    private const string ProviderAlias = "worldpay";
    private const string PaymentKey = "pay_retry";

    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _payments;
    private readonly Mock<IPaymentProvider> _gateway = new();
    private readonly Queue<Func<ProcessPaymentRequest, PaymentResult>> _answers = new();
    private readonly List<ProcessPaymentRequest> _requests = [];
    private int _events;

    public RetryOnNewInvoiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _payments = fixture.GetService<IPaymentService>();

        _gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata { Alias = ProviderAlias, DisplayName = "WorldPay" });
        _gateway.Setup(p => p.GetAvailablePaymentMethods()).Returns([]);
        _gateway
            .Setup(p => p.ValidateWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _gateway
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProcessPaymentRequest request, CancellationToken _) =>
            {
                _requests.Add(request);
                return _answers.Dequeue()(request);
            });
        _fixture.PaymentProviderManagerMock
            .Setup(m => m.GetProviderAsync(ProviderAlias, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisteredPaymentProvider(
                _gateway.Object,
                new PaymentProviderSetting { ProviderAlias = ProviderAlias, IsEnabled = true }));
    }

    [Theory]
    [InlineData(PaymentKey)]
    [InlineData(PaymentKey + "-3ds")] // The answer to the last 3D Secure step was the one that got lost
    [InlineData(PaymentKey + "-3ds-device")]
    public async Task Retry_AsksTheGatewayAboutTheFirstPayment_AndRecordsItOnTheNewInvoice(string unclearKey)
    {
        var (first, second) = await CreateInvoicesAsync();
        _answers.Enqueue(Unclear);
        _answers.Enqueue(Paid);

        (await PayAsync(first, unclearKey)).ResultObject!.PaymentResult!.IsTransientFailure.ShouldBeTrue();
        await SupersedeAsync(first);
        var retry = await PayAsync(second, PaymentKey);

        retry.Success.ShouldBeTrue(retry.Messages.FirstOrDefault()?.Message);
        retry.ResultObject!.InvoiceId.ShouldBe(second.Id);
        _requests.Select(r => r.InvoiceId).ShouldBe([first.Id, first.Id]);
        (await PaidAsync(second)).ShouldHaveSingleItem().TransactionId.ShouldBe($"link-{first.Id}");
        (await PaidAsync(first)).ShouldBeEmpty();

        await SendEventAsync(first, WebhookEventType.PaymentCompleted);

        (await PaidAsync(second)).ShouldHaveSingleItem();
        (await LoadAsync(first)).IsCancelled.ShouldBeTrue("the event is about the payment on the new invoice");
        (await PaidAsync(first)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnotherUnclearAnswer_LeavesTheNewInvoiceWaiting_AndTheEventPaysIt()
    {
        var (first, second) = await CreateInvoicesAsync();
        _answers.Enqueue(Unclear);
        _answers.Enqueue(Unclear);
        _answers.Enqueue(Paid);

        await PayAsync(first, PaymentKey);
        await SupersedeAsync(first);
        (await PayAsync(second, PaymentKey)).ResultObject!.PaymentResult!.IsTransientFailure.ShouldBeTrue();

        (await LoadAsync(second)).ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
        await SendEventAsync(first, WebhookEventType.PaymentCompleted);

        (await PaidAsync(second)).ShouldHaveSingleItem();
        (await PaidAsync(first)).ShouldBeEmpty();
        _requests.Select(r => r.InvoiceId).ShouldBe([first.Id, first.Id]);
    }

    [Fact]
    public async Task RefusedEvent_EndsTheWaitOnTheNewInvoice()
    {
        var (first, second) = await CreateInvoicesAsync();
        _answers.Enqueue(Unclear);
        _answers.Enqueue(Unclear);
        await PayAsync(first, PaymentKey);
        await SupersedeAsync(first);
        await PayAsync(second, PaymentKey);

        await SendEventAsync(first, WebhookEventType.PaymentFailed);

        (await LoadAsync(second)).ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc);
    }

    [Fact]
    public async Task Retry_AfterTheMoneyArrivedOnTheFirstInvoice_ChargesNothingAndIsNoDecline()
    {
        var (first, second) = await CreateInvoicesAsync();
        _answers.Enqueue(Unclear);
        await PayAsync(first, PaymentKey);
        await SupersedeAsync(first);
        await SendEventAsync(first, WebhookEventType.PaymentCompleted);

        var retry = await PayAsync(second, PaymentKey);

        retry.Success.ShouldBeFalse();
        retry.ResultObject!.PaymentResult!.IsTransientFailure.ShouldBeTrue();
        _requests.Count.ShouldBe(1);
        (await PaidAsync(first)).ShouldHaveSingleItem();
        (await PaidAsync(second)).ShouldBeEmpty();
    }

    /// <summary>
    /// The second payment of a basket with the same key is the same payment. With another basket it is a mistake.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeyOfARecordedPayment_IsOnlyUnclearWithinTheSameBasket(bool isSameBasket)
    {
        var (first, second) = await CreateInvoicesAsync(isSameBasket);
        _answers.Enqueue(Paid);
        (await PayAsync(first, PaymentKey)).Success.ShouldBeTrue();

        var retry = await PayAsync(second, PaymentKey);

        retry.Success.ShouldBeFalse();
        (retry.ResultObject?.PaymentResult?.IsTransientFailure == true).ShouldBe(isSameBasket);
        _requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnotherBasket_IsAnotherPayment()
    {
        var (first, second) = await CreateInvoicesAsync(isSameBasket: false);
        _answers.Enqueue(Unclear);
        _answers.Enqueue(Paid);

        await PayAsync(first, PaymentKey);
        await SupersedeAsync(first);
        (await PayAsync(second, PaymentKey)).Success.ShouldBeTrue();

        _requests.Select(r => r.InvoiceId).ShouldBe([first.Id, second.Id]);
    }

    /// <summary>
    /// The first payment may have been charged, although checkout has replaced its invoice. So another one has to wait until
    /// the shopper was warned and chose to pay again.
    /// </summary>
    [Fact]
    public async Task AnotherKey_IsAnotherPayment_OnceTheShopperWasWarned()
    {
        var (first, second) = await CreateInvoicesAsync();
        _answers.Enqueue(Unclear);
        _answers.Enqueue(Paid);

        await PayAsync(first, PaymentKey);
        await SupersedeAsync(first);
        (await PayAsync(second, "pay_other")).ResultObject!.PaymentResult!.WasNotSent.ShouldBeTrue();
        _requests.Count.ShouldBe(1);

        await PayAnotherWayAsync(first);
        (await PayAsync(second, "pay_other")).Success.ShouldBeTrue();

        _requests.Select(r => r.InvoiceId).ShouldBe([first.Id, second.Id]);
    }

    private static PaymentResult Unclear(ProcessPaymentRequest request) => new()
    {
        Success = false,
        Status = PaymentResultStatus.Failed,
        IsTransientFailure = true,
        ErrorMessage = "No answer",
        GatewayReference = Reference(request.InvoiceId)
    };

    private static PaymentResult Paid(ProcessPaymentRequest request) => new()
    {
        Success = true,
        Status = PaymentResultStatus.Completed,
        TransactionId = $"link-{request.InvoiceId}",
        GatewayReference = Reference(request.InvoiceId),
        Amount = request.Amount
    };

    private static string Reference(Guid invoiceId) => $"{invoiceId}-1";

    private async Task<(Invoice First, Invoice Second)> CreateInvoicesAsync(bool isSameBasket = true)
    {
        var builder = _fixture.CreateDataBuilder();
        var first = builder.CreateInvoice(total: 100m);
        var second = builder.CreateInvoice(total: 100m);
        first.BasketId = Guid.NewGuid();
        first.DateCreated = DateTime.UtcNow.AddMinutes(-20);
        second.BasketId = isSameBasket ? first.BasketId : Guid.NewGuid();
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (first, second);
    }

    /// <summary>
    /// What checkout does to the unpaid invoice when it creates the next one for the basket.
    /// </summary>
    private async Task SupersedeAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        var stored = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        stored.IsCancelled = true;
        stored.CancelledBy = "System";
        stored.CancellationReason = "Superseded by newer checkout invoice";
        await db.SaveChangesAsync();
    }

    private async Task PayAnotherWayAsync(Invoice invoice)
    {
        await using (var db = _fixture.CreateDbContext())
        {
            var stored = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
            stored.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] =
                DateTime.UtcNow.AddMinutes(-20).ToString("O", CultureInfo.InvariantCulture);
            await db.SaveChangesAsync();
        }

        var checkout = _fixture.GetService<IInvoiceService>().ShouldBeAssignableTo<ICheckoutInvoiceService>();
        (await checkout!.ReleasePaymentHoldAsync(invoice.BasketId!.Value)).ShouldBeNull();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Core.Shared.Models.CrudResult<Payment>> PayAsync(Invoice invoice, string key)
    {
        var result = await _payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoice.Id,
            ProviderAlias = ProviderAlias,
            Amount = 100m,
            IdempotencyKey = key
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task SendEventAsync(Invoice invoice, WebhookEventType eventType)
    {
        _gateway
            .Setup(p => p.ProcessWebhookAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WebhookProcessingResult
            {
                Success = true,
                EventType = eventType,
                EventId = $"evt-{++_events}",
                TransactionId = "payL-1",
                GatewayReference = Reference(invoice.Id),
                InvoiceId = invoice.Id,
                Amount = 100m,
                CurrencyCode = invoice.CurrencyCode
            });
        var security = new Mock<IWebhookSecurityService>();
        security
            .Setup(s => s.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
        var controller = new PaymentWebhookController(
            _fixture.PaymentProviderManagerMock.Object,
            _payments,
            _fixture.GetService<IInvoiceService>(),
            security.Object,
            NullLogger<PaymentWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        (await controller.HandleWebhook(ProviderAlias, CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<List<Payment>> PaidAsync(Invoice invoice) =>
        (await LoadAsync(invoice)).Payments!.Where(p => p.PaymentSuccess).ToList();

    private async Task<Invoice> LoadAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Payments).SingleAsync(i => i.Id == invoice.Id);
    }
}
