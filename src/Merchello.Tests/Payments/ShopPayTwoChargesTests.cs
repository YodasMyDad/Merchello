using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Two real charges of 50.00 for an order of 100.00. Each payment must keep the ID of its own charge for a refund. A webhook
/// has the checkout token as its transaction and the Shopify order as its reference. The answer to a charge only knows the
/// order with an Admin API token.
/// </summary>
[Collection("Integration Tests")]
public class ShopPayTwoChargesTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ShopPayTwoChargesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    // The answer to the first charge was lost, so only its webhook is known
    [Fact]
    public async Task TheAnswerToASecondCharge_IsNotTakenForTheFirst()
    {
        var invoice = await CreateInvoiceAsync();
        await RecordAsync(invoice, "chk_1", isWebhook: true);
        await RecordAsync(invoice, "rcpt_2", isWebhook: false);

        (await DescribeAsync(invoice)).ShouldBe("chk_1 50, rcpt_2 50");
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).Notes
            .ShouldContain(note => !note.VisibleToCustomer && note.Description!.Contains("chk_1") && note.Description.Contains("rcpt_2"));
    }

    [Fact]
    public async Task BothWebhooksCameFirst_TheAnswerBelongsToTheLatest()
    {
        var invoice = await CreateInvoiceAsync();
        await RecordAsync(invoice, "chk_1", isWebhook: true);
        await RecordAsync(invoice, "chk_2", isWebhook: true);
        await RecordAsync(invoice, "rcpt_2", isWebhook: false, order: OrderOf("chk_2"));

        (await DescribeAsync(invoice)).ShouldBe("chk_1 50, rcpt_2 50");
    }

    [Fact]
    public async Task TheWebhookOfTheSecondCharge_FindsItsPayment()
    {
        var invoice = await CreateInvoiceAsync();
        await RecordAsync(invoice, "chk_1", isWebhook: true);
        await RecordAsync(invoice, "rcpt_2", isWebhook: false);
        await RecordAsync(invoice, "chk_2", isWebhook: true);

        (await DescribeAsync(invoice)).ShouldBe("chk_1 50, rcpt_2 50");
    }

    [Theory]
    [InlineData("chk_1", 100)]
    [InlineData("chk_1", 50)]
    [InlineData("9001002001", 100)] // A webhook without a checkout token
    public async Task OneCharge_WhoseWebhookCameFirst_HasANoteForStaff(string webhookTransaction, int amount)
    {
        var invoice = await CreateInvoiceAsync();
        await RecordAsync(invoice, webhookTransaction, isWebhook: true, amount: amount);
        await RecordAsync(invoice, "rcpt_1", isWebhook: false, amount: amount);

        await using var db = _fixture.CreateDbContext();
        var notes = (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).Notes;
        var note = notes.Where(n => n.Description!.Contains("one charge that was reported twice")).ShouldHaveSingleItem();
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description!.ShouldContain($"{webhookTransaction} and rcpt_1");
        notes.ShouldNotContain(n => n.Description!.Contains("took another payment")); // Which tells staff to refund one
    }

    private async Task<Invoice> CreateInvoiceAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        await builder.SaveChangesAsync();
        return invoice;
    }

    private static string OrderOf(string webhookTransaction) => $"gid://shopify/Order/900100200{webhookTransaction[^1]}";

    private async Task RecordAsync(Invoice invoice, string transactionId, bool isWebhook, string? order = null, decimal amount = 50m)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var result = await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "shoppay",
            TransactionId = transactionId,
            GatewayReference = order ?? (isWebhook ? OrderOf(transactionId) : null),
            WebhookEventId = isWebhook ? $"evt-{Guid.NewGuid()}" : null,
            IdempotencyKey = isWebhook ? null : $"key-{transactionId}",
            Amount = amount,
            CurrencyCode = invoice.CurrencyCode
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
    }

    private async Task<string> DescribeAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        var payments = await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id).OrderBy(p => p.DateCreated).ToListAsync();
        return string.Join(", ", payments.Select(p => $"{p.TransactionId} {p.Amount:0}"));
    }
}
