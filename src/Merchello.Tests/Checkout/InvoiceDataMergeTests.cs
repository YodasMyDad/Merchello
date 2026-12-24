using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The merge of invoice ExtendedData in MerchelloDbContext.SaveChangesAsync.
/// Run with MERCHELLO_TEST_DATABASE=sqlserver; on SQLite there is no merge and the tests do nothing.
/// </summary>
[Collection("Integration Tests")]
public class InvoiceDataMergeTests(ServiceTestFixture fixture, ITestOutputHelper output) : IClassFixture<ServiceTestFixture>
{
    private static bool IsSqlServer => Environment.GetEnvironmentVariable(ServiceTestFixture.DatabaseVariable) == "sqlserver";

    private async Task<Guid> SeedAsync(params (string Key, object Value)[] data)
    {
        var shopper = new CheckoutPaymentTestDriver(fixture);
        await shopper.StartCheckoutAsync();
        var id = (await shopper.OpenPaymentFormForInvoiceAsync()).Id;
        await using var db = fixture.CreateDbContext();
        var invoice = await db.Invoices.SingleAsync(i => i.Id == id);
        invoice.ExtendedData = data.ToDictionary(d => d.Key, d => d.Value);
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<Dictionary<string, object>> ReadAsync(Guid id)
    {
        await using var db = fixture.CreateDbContext();
        return (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == id)).ExtendedData;
    }

    private async Task ChangeAsync(Guid id, Action<Invoice> change)
    {
        await using var db = fixture.CreateDbContext();
        change(await db.Invoices.SingleAsync(i => i.Id == id));
        await db.SaveChangesAsync();
    }

    /// <summary>The erasure removed a key while somebody else had the invoice open. Their save must not bring it back.</summary>
    [Fact]
    public async Task ErasedKeys_DoNotComeBack_ThroughAStaleSave()
    {
        if (!IsSqlServer) return;
        var id = await SeedAsync(("GiftMessage", "to Jane"), ("Nested", new Dictionary<string, object> { ["name"] = "Jane", ["n"] = 1 }), ("Other", "1"));
        await using var db = fixture.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var stale = await db.Invoices.SingleAsync(i => i.Id == id);

        await ChangeAsync(id, i => i.ExtendedData = new Dictionary<string, object> { ["Nested"] = new Dictionary<string, object> { ["n"] = 1 }, ["Other"] = "1" });
        stale.ExtendedData["Other"] = "2";
        await db.SaveChangesAsync();
        stale.ExtendedData["Later"] = "3";
        stale.DateUpdated = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        var saved = await ReadAsync(id);
        output.WriteLine(JsonSerializer.Serialize(saved));
        JsonSerializer.Serialize(saved).ShouldNotContain("Jane");
        saved.Keys.Order().ShouldBe(["Later", "Nested", "Other"]);
    }

    /// <summary>The erasure is the stale one. What the payment wrote stays, what the erasure removed is gone.</summary>
    [Fact]
    public async Task StaleErasure_KeepsThePaymentAttempt_AndErases()
    {
        if (!IsSqlServer) return;
        var id = await SeedAsync(("GiftMessage", "to Jane"));
        await using var db = fixture.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var stale = await db.Invoices.SingleAsync(i => i.Id == id);
        await ChangeAsync(id, i => i.ExtendedData["PaymentAttempts"] = "[]");
        stale.ExtendedData = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        (await ReadAsync(id)).Keys.ShouldBe(["PaymentAttempts"]);
    }

    [Fact]
    public async Task SameKeyEditedTwice_NestedChange_AndClearedValue()
    {
        if (!IsSqlServer) return;
        var id = await SeedAsync(("A", "0"), ("List", new List<string> { "x" }), ("Released", "yes"));
        await using var db = fixture.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var mine = await db.Invoices.SingleAsync(i => i.Id == id);
        await ChangeAsync(id, i => { i.ExtendedData["A"] = "other"; i.ExtendedData.Remove("Released"); i.ExtendedData["B"] = "other"; });
        mine.ExtendedData["A"] = "mine";
        mine.ExtendedData["List"] = new List<string> { "x", "y" };
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        var saved = await ReadAsync(id);
        saved["A"].ToString().ShouldBe("mine");
        saved["B"].ToString().ShouldBe("other");
        saved.ShouldNotContainKey("Released");
        JsonSerializer.Serialize(saved["List"]).ShouldBe("[\"x\",\"y\"]");
    }

    /// <summary>A retry with the same context, and a save that does not accept its changes, must not undo a later removal.</summary>
    [Fact]
    public async Task SaveWithoutAccepting_ThenAgain_DoesNotBringBackWhatOthersRemoved()
    {
        if (!IsSqlServer) return;
        var id = await SeedAsync(("A", "0"));
        await using var db = fixture.CreateDbContext();
        var mine = await db.Invoices.SingleAsync(i => i.Id == id);
        await ChangeAsync(id, i => i.ExtendedData["Personal"] = "Jane");
        mine.ExtendedData["A"] = "1";
        await db.SaveChangesAsync(acceptAllChangesOnSuccess: false);
        await ChangeAsync(id, i => i.ExtendedData.Remove("Personal"));
        await db.SaveChangesAsync();
        var saved = await ReadAsync(id);
        output.WriteLine(JsonSerializer.Serialize(saved));
        saved.ShouldNotContainKey("Personal");
    }

    /// <summary>Many servers read the same invoice, then all save something of their own.</summary>
    [Fact]
    public async Task ManyWriters_NothingIsLost_AndNoDeadlock()
    {
        if (!IsSqlServer) return;
        const int writers = 24;
        var id = await SeedAsync(("A", "0"));
        var ready = new CountdownEvent(writers);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var work = Enumerable.Range(0, writers).Select(n => Task.Run(async () =>
        {
            await using var db = fixture.CreateDbContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var invoice = await db.Invoices.SingleAsync(i => i.Id == id);
            ready.Signal();
            await go.Task;
            invoice.ExtendedData[$"K{n}"] = n.ToString();
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        })).ToList();
        ready.Wait(TimeSpan.FromSeconds(60)).ShouldBeTrue();
        go.SetResult();
        await Task.WhenAll(work);
        output.WriteLine($"{writers} writers in {watch.ElapsedMilliseconds} ms");
        (await ReadAsync(id)).Count.ShouldBe(writers + 1);
    }
}
