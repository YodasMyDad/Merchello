using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Returns;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// What was saved about the refunds of an order can't be read. Money may have gone back, so nothing else is refunded.
/// </summary>
[Collection("Integration Tests")]
public class UnreadableRefundTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly FakeRefundGateway _gateway;

    public UnreadableRefundTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _gateway = FakeRefundGateway.Register(_fixture, "card");
    }

    [Fact]
    public async Task NothingIsRefunded()
    {
        var payment = await PayAsync();

        (await RefundAsync(payment)).Success.ShouldBeFalse();

        _gateway.Requests.ShouldBeEmpty();
        (await PreviewAsync(payment)).ShouldNotBeNull("the refund window still opens");
    }

    /// <summary>What the gateway itself reports is recorded all the same.</summary>
    [Fact]
    public async Task ARefundThatTheGatewayReports_IsRecorded()
    {
        var payment = await PayAsync();

        var reported = await _fixture.GetService<IPaymentService>().RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = "card",
            RefundTransactionId = "re_1",
            OriginalTransactionId = payment.TransactionId,
            Amount = 40m,
            CurrencyCode = payment.CurrencyCode,
            WebhookEventId = "evt_1"
        });

        reported.Success.ShouldBeTrue(Text(reported.Messages.Select(m => m.Message)));
        (await PreviewAsync(payment)).RefundableAmount.ShouldBe(60m);
        (await RefundAsync(payment)).Success.ShouldBeFalse("the older refund is still unknown");
    }

    private async Task<Payment> PayAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 100m);
        invoice.StoreCurrencyCode = invoice.CurrencyCode;
        invoice.ExtendedData[RefundAttempts.Key] = "[{\"Id\":\"5f0c1e5e-9d0b-4c0e-8a51-0f6f0c5d7a10\",\"Amo[Redacted]\":40}]";
        var payment = data.CreatePayment(invoice, 100m, currencyCode: invoice.CurrencyCode);
        payment.PaymentProviderAlias = "card";
        payment.TransactionId = "card_1";
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return payment;
    }

    private async Task<CrudResult<Payment>> RefundAsync(Payment payment) =>
        await _fixture.GetService<IPaymentService>().ProcessRefundAsync(new ProcessRefundParameters { PaymentId = payment.Id, Amount = 40m, Reason = "Damaged" });

    private async Task<RefundPreviewDto> PreviewAsync(Payment payment) =>
        (await _fixture.GetService<IPaymentService>().PreviewRefundAsync(new PreviewRefundParameters { PaymentId = payment.Id })).ResultObject!;

    private static string Text(IEnumerable<string?> messages) => string.Join(" ", messages);
}
