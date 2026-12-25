using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// The extended data and the notes of an order are each saved as one value. What another server put in there since it was
/// read stays.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class EntriesOfOthersTests(SqlServerFixture server)
{
    [SqlServerFact]
    public async Task AShipmentThatIsMarkedAsShipped_KeepsWhatTheSubmissionSaved()
    {
        var fixture = server.ResetServices();
        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var root = data.CreateProductRoot("Mug");
        var product = data.CreateProduct("Mug", root, price: 10m);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 2);
        var order = data.CreateOrder(
            data.CreateInvoice(total: 20m), warehouse, data.CreateShippingOption("Free", warehouse, fixedCost: 0m), OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = data.CreateFulfilmentProviderConfiguration().Id;
        order.ExtendedData["Fulfilment:SubmissionAttempt"] = "a1";
        var line = data.CreateLineItem(order, product: product, name: "Mug", quantity: 2, amount: 10m);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var hook = new BeforeCommand("[merchelloOrders]", () => ChangeAsync(fixture, async db =>
        {
            await OrderRowLock.AcquireAsync(db, order.Id, CancellationToken.None);
            var submitted = await db.Orders.SingleAsync(o => o.Id == order.Id);
            submitted.FulfilmentProviderReference = "3PL-1";
            submitted.ExtendedData.Remove("Fulfilment:SubmissionAttempt");
            submitted.ExtendedData["Fulfilment:BundleContents"] = "{}";
        }));
        using var scope = fixture.CreateScope();
        var shipments = ActivatorUtilities.CreateInstance<ShipmentService>(scope.ServiceProvider, InterceptedScopeProviderFactory.Create(fixture, hook));

        var result = await shipments.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { [line.Id] = 2 },
            MarkAsShipped = true
        });

        await hook.Other;
        hook.Runs.ShouldBe(1);
        result.Success.ShouldBeTrue();
        await using var db = fixture.CreateDbContext();
        var saved = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        saved.Status.ShouldBe(OrderStatus.Shipped);
        saved.FulfilmentProviderReference.ShouldBe("3PL-1");
        saved.ExtendedData.Keys.ShouldBe(["Fulfilment:SeenBeforeSent", "Fulfilment:BundleContents"], ignoreOrder: true);
    }

    [SqlServerFact]
    public async Task ASave_AddsItsEntries_AndTakesAwayNone()
    {
        var fixture = server.ResetServices();
        var (invoiceId, orderId, _) = await AddOrderAsync(fixture);

        await ChangeAsync(fixture, async db =>
        {
            var invoice = await db.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == invoiceId);
            await ChangeAsync(fixture, async other =>
            {
                Add(await other.Invoices.Include(i => i.Orders).SingleAsync(i => i.Id == invoiceId), "theirs");
            });
            Add(invoice, "ours");
        });

        await using var read = fixture.CreateDbContext();
        var saved = await read.Invoices.AsNoTracking().Include(i => i.Orders).SingleAsync(i => i.Id == invoiceId);
        saved.Notes.Select(n => n.Description).ShouldBe(["first", "theirs", "ours"]);
        saved.ExtendedData.Keys.ShouldBe(["theirs", "ours"], ignoreOrder: true);
        saved.Orders!.Single(o => o.Id == orderId).ExtendedData.Keys.ShouldBe(["theirs", "ours"], ignoreOrder: true);

        static void Add(Invoice invoice, string text)
        {
            invoice.Notes.Add(new InvoiceNote { Description = text });
            invoice.ExtendedData[text] = "1";
            invoice.Orders!.Single().ExtendedData[text] = "1";
        }
    }

    /// <summary>A save that began before the erasure has the old note in memory. It must not bring it back.</summary>
    [SqlServerFact]
    public async Task ANoteThatIsAddedAfterAnErasure_BringsNoPersonalDataBack()
    {
        var fixture = server.ResetServices();
        var (invoiceId, _, customerId) = await AddOrderAsync(fixture, "Called jane@example.com");

        await ChangeAsync(fixture, async db =>
        {
            var invoice = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
            (await fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
            {
                CustomerId = customerId,
                Reason = "Asked for it",
                ConfirmationEmail = "jane@example.com"
            })).Success.ShouldBeTrue();
            invoice.Notes.Add(new InvoiceNote { Description = "ours" });
        });

        await using var read = fixture.CreateDbContext();
        var notes = (await read.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId)).Notes.Select(n => n.Description).ToList();
        notes.ShouldContain("ours");
        notes.ShouldAllBe(note => !note!.Contains("jane@example.com"));
    }

    /// <summary>Other columns are not merged. There the row locks of the erasure keep the change of the other server.</summary>
    [SqlServerFact]
    public async Task AnInternalNoteThatIsSavedDuringAnErasure_Stays()
    {
        var fixture = server.ResetServices();
        var (_, orderId, customerId) = await AddOrderAsync(fixture);
        await ChangeAsync(fixture, async db => (await db.Orders.SingleAsync(o => o.Id == orderId)).InternalNotes = "Called jane@example.com.");
        var hook = new BeforeCommand("[merchelloAbandonedCheckouts]", () => ChangeAsync(fixture, async db =>
        {
            await OrderRowLock.AcquireAsync(db, orderId, CancellationToken.None);
            (await db.Orders.SingleAsync(o => o.Id == orderId)).InternalNotes += " Shipped late.";
        }), "SELECT");
        using var scope = fixture.CreateScope();
        var privacy = (ICustomerPrivacyService)ActivatorUtilities.CreateInstance(
            scope.ServiceProvider,
            scope.ServiceProvider.GetRequiredService<ICustomerPrivacyService>().GetType(),
            InterceptedScopeProviderFactory.Create(fixture, hook));

        var erased = await privacy.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customerId,
            Reason = "Asked for it",
            ConfirmationEmail = "jane@example.com",
            ScrubInvoiceStaffNotes = false
        });

        erased.Success.ShouldBeTrue(string.Join("; ", erased.Messages.Select(m => m.Message)));
        await hook.Other;
        hook.Runs.ShouldBe(1);
        await using var read = fixture.CreateDbContext();
        var note = (await read.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).InternalNotes!;
        note.ShouldEndWith(" Shipped late.");
        note.ShouldNotContain("jane@example.com");
    }

    private static async Task<(Guid InvoiceId, Guid OrderId, Guid CustomerId)> AddOrderAsync(ServiceTestFixture fixture, string note = "first")
    {
        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var invoice = data.CreateInvoice("jane@example.com", total: 10m);
        invoice.Notes = [new InvoiceNote { Description = note }];
        invoice.ExtendedData = [];
        var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Free", warehouse, fixedCost: 0m), OrderStatus.Completed);
        order.ExtendedData = [];
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return (invoice.Id, order.Id, invoice.CustomerId);
    }

    private static async Task ChangeAsync(ServiceTestFixture fixture, Func<MerchelloDbContext, Task> change)
    {
        await using var db = fixture.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await change(db);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }
}
