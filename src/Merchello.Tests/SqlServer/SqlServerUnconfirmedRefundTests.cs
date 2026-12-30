using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Returns;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>A refund whose answer was lost, while somebody else has an older copy of the order open.</summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerUnconfirmedRefundTests(SqlServerFixture server)
{
    private readonly ServiceTestFixture _fixture = server.ResetServices();

    /// <summary>
    /// The tax handler and the reminders save the whole extended data of an invoice that they read a while ago, without
    /// waiting for anyone. The refund that was sent in between must still be there. A write scope on SQLite keeps every
    /// other writer out, so nobody has an older copy there.
    /// </summary>
    [SqlServerFact]
    public async Task WhoSavesAnOlderCopyOfTheOrder_DoesNotForgetTheRefund()
    {
        var gateway = FakeRefundGateway.Register(_fixture, "card", supportsRefundIdempotency: false);
        var data = _fixture.CreateDataBuilder();
        var order = data.CreateInvoice(total: 100m);
        order.StoreCurrencyCode = order.CurrencyCode;
        var payment = data.CreatePayment(order, 100m, currencyCode: order.CurrencyCode);
        payment.PaymentProviderAlias = "card";
        payment.TransactionId = $"card_{Guid.NewGuid():N}";
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await using var db = _fixture.CreateDbContext();
        var olderCopy = await db.Invoices.SingleAsync(i => i.Id == order.Id);
        gateway.Answers.Enqueue(FakeRefundAnswer.LostAfterRefund);
        await RefundAsync(payment.Id, "first");

        olderCopy.ExtendedData = new Dictionary<string, object>(olderCopy.ExtendedData) { ["TaxProviderTransactionId"] = "tax_1" };
        await db.SaveChangesAsync();

        await using var fresh = _fixture.CreateDbContext();
        var invoice = await fresh.Invoices.SingleAsync(i => i.Id == order.Id);
        RefundAttempts.GetOpen(invoice).ShouldHaveSingleItem().Amount.ShouldBe(40m);
        invoice.ExtendedData.ShouldContainKey("TaxProviderTransactionId");
        (await RefundAsync(payment.Id, "second")).Success.ShouldBeFalse();
    }

    private async Task<CrudResult<Payment>> RefundAsync(Guid paymentId, string key) =>
        await _fixture.GetService<IPaymentService>().ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = paymentId,
            Amount = 40m,
            Reason = "Damaged",
            IdempotencyKey = key
        });
}
