using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// Klarna names a decline by its order, which is not the session the page was opened with. When the shopper opened a
/// second page, nobody can say which of the two was declined, so the wait for the newer payment goes on.
/// </summary>
[Collection("Integration Tests")]
public class LateDeclineDuringWaitTests : IClassFixture<ServiceTestFixture>
{
    private const string Klarna = "klarna";
    private const string UnknownOrder = "3f7f2a11-late";
    private const string WaitText = "asks the customer to wait";

    private readonly ServiceTestFixture _fixture;
    private readonly IPaymentService _payments;
    private readonly DateTime _startedUtc = DateTime.UtcNow.AddMinutes(-3);

    public LateDeclineDuringWaitTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _payments = fixture.GetService<IPaymentService>();
    }

    [Fact]
    public async Task DeclineThatCanBeOfTheOlderPage_KeepsTheWaitAndTellsStaff()
    {
        var invoice = await CreateWaitingInvoiceAsync(null, "session-1", "session-2");
        var started = Started(invoice);

        await DeclineAsync(invoice, UnknownOrder, "evt-1");
        await DeclineAsync(invoice, UnknownOrder, "evt-2");

        var stored = await LoadAsync(invoice);
        Started(stored).ShouldBe(started, "a repeated decline must not make the shopper wait longer");
        var note = stored.Notes.Where(n => n.Description!.Contains(WaitText)).ShouldHaveSingleItem();
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description!.ShouldContain(UnknownOrder);
        InFlightPayment.ResolveReturn(stored, Klarna, DateTime.UtcNow).ShouldBeTrue();
        InFlightPayment.IsOlderThan(stored, TimeSpan.FromMinutes(15), _startedUtc.AddMinutes(15)).ShouldBeTrue();
    }

    [Theory]
    [InlineData("the newest page", "session-2", null)]
    [InlineData("the awaited payment", "order-2", "order-2")]
    public async Task DeclineOfTheAwaitedPayment_EndsTheWait(string because, string reference, string? awaited)
    {
        var invoice = await CreateWaitingInvoiceAsync(awaited, "session-1", "session-2");

        await DeclineAsync(invoice, reference, "evt-1");

        Started(await LoadAsync(invoice)).ShouldBeNull(because);
    }

    [Theory]
    [InlineData("session-1")]
    [InlineData(null)] // Opened by a version that kept no list of sessions
    public async Task DeclineWithAnUnknownReference_EndsTheWait_WhenOnlyOnePageWasOpened(string? session)
    {
        var invoice = await CreateWaitingInvoiceAsync(null, session == null ? [] : [session]);

        await DeclineAsync(invoice, UnknownOrder, "evt-1");

        var stored = await LoadAsync(invoice);
        Started(stored).ShouldBeNull();
        stored.Notes.ShouldNotContain(n => n.Description!.Contains(WaitText));
    }

    [Fact]
    public async Task PageOfAnotherGateway_DoesNotMakeTheDeclineUnclear()
    {
        var invoice = await CreateWaitingInvoiceAsync(null, "session-1");
        await ChangeAsync(invoice, i => i.ExtendedData["PaymentSessions"] = JsonSerializer.Serialize(new[] { "stripe:pi_1", "klarna:session-1" }));

        await DeclineAsync(invoice, UnknownOrder, "evt-1");

        Started(await LoadAsync(invoice)).ShouldBeNull();
    }

    private async Task<Invoice> CreateWaitingInvoiceAsync(string? awaitedReference, params string[] sessions)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        await builder.SaveChangesAsync();
        await ChangeAsync(invoice, i =>
        {
            foreach (var session in sessions)
            {
                InFlightPayment.StartSession(i, Klarna, session);
            }

            InFlightPayment.Mark(i, Klarna, awaitedReference, _startedUtc);
        });
        return await LoadAsync(invoice);
    }

    private async Task ChangeAsync(Invoice invoice, Action<Invoice> change)
    {
        await using var db = _fixture.CreateDbContext();
        var tracked = await db.Invoices.SingleAsync(i => i.Id == invoice.Id);
        change(tracked);
        db.Entry(tracked).Property(i => i.ExtendedData).IsModified = true;
        await db.SaveChangesAsync();
    }

    private async Task DeclineAsync(Invoice invoice, string reference, string eventId)
    {
        var result = await _payments.RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            ProviderAlias = Klarna,
            TransactionId = reference,
            InvoiceId = invoice.Id,
            WebhookEventId = eventId
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private static string? Started(Invoice invoice) =>
        invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc, out var value) ? value.ToString() : null;

    private async Task<Invoice> LoadAsync(Invoice invoice)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
    }
}
