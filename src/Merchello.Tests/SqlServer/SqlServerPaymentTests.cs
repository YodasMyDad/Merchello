using System.Collections.Concurrent;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Payments on SQL Server, where locks are per row: a taken payment is always recorded, once, whatever else happens to
/// its basket or to other baskets at that moment.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerPaymentTests(SqlServerFixture fixture, ITestOutputHelper output)
{
    private const decimal Price = 100m;

    /// <summary>
    /// Two operations that hold locks and wait for each other's invoices deadlock, so each may touch only the invoices of
    /// its own basket. In a table this small, SQL Server reads every row unless the query asks for one ID.
    /// </summary>
    [SqlServerTheory]
    [InlineData("pay")]
    [InlineData("pay late")]
    [InlineData("release hold")]
    public async Task WorkOnOneBasket_NeverWaitsForAnUnrelatedInvoice(string operation)
    {
        var services = fixture.ResetServices();
        var baskets = await SeedAsync(services, 2);
        var (mine, other) = (baskets[0], baskets[1]);
        await using var db = services.CreateDbContext();
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var hold = new SqlCommand("UPDATE merchelloInvoices SET DateUpdated = SYSUTCDATETIME() WHERE Id = @id", connection, transaction))
        {
            hold.Parameters.AddWithValue("@id", other.Second.Id);
            await hold.ExecuteNonQueryAsync();
        }

        var work = Task.Run(async () =>
        {
            using var scope = services.CreateScope();
            switch (operation)
            {
                case "pay":
                    await PayAsync(scope.ServiceProvider, mine.Second.Id, "pi_1");
                    break;
                case "pay late":
                    await PayAsync(scope.ServiceProvider, mine.First.Id, "pi_1");
                    break;
                default:
                    await CheckoutInvoices(scope.ServiceProvider).ReleasePaymentHoldAsync(mine.Basket.Id);
                    break;
            }
        });
        var isFinished = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(10))) == work;
        await transaction.RollbackAsync();
        await work;

        isFinished.ShouldBeTrue($"'{operation}' waited for a transaction on an unrelated invoice");
    }

    /// <summary>
    /// Everything an invoice remembers is in one column. Whoever saves something else there read it before the payment
    /// started, and must not write the old value back.
    /// </summary>
    [SqlServerFact]
    public async Task SomethingElseIsSavedOnTheInvoice_WhileAPaymentStarts_KeepsBoth()
    {
        var services = fixture.ResetServices();
        var invoiceId = (await SeedAsync(services, 1))[0].Second.Id;
        await using (var before = services.CreateDbContext())
        {
            (await before.Invoices.SingleAsync(i => i.Id == invoiceId)).ExtendedData["Old"] = "1";
            await before.SaveChangesAsync();
        }

        await using var db = services.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var invoice = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
        using (var otherServer = services.CreateScope())
        {
            var ledger = new PaymentAttemptLedger(
                otherServer.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>(),
                services.PaymentProviderManagerMock.Object,
                NullLogger.Instance);
            var claim = await ledger.StartAsync(
                new PaymentAttemptRequest { InvoiceId = invoiceId, ProviderAlias = "stripe", Key = "pay_1", IsClientKey = true },
                CancellationToken.None);
            claim.Attempt.ShouldNotBeNull();
        }

        invoice.ExtendedData["Gift note"] = "Happy birthday";
        invoice.ExtendedData.Remove("Old");
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        await using var after = services.CreateDbContext();
        var saved = await after.Invoices.SingleAsync(i => i.Id == invoiceId);
        saved.ExtendedData.ShouldContainKey("Gift note");
        saved.ExtendedData.ShouldNotContainKey("Old");
        PaymentAttempts.Find(saved, "pay_1").ShouldNotBeNull();
        InFlightPayment.IsMarked(saved).ShouldBeTrue();
        invoice.ExtendedData.Count.ShouldBe(saved.ExtendedData.Count, "the caller goes on with what was saved");
    }

    /// <summary>
    /// Everything that can happen to a basket at the same moment, for several baskets at once. With
    /// <paramref name="isSeveralServers"/> the test itself holds the in-process locks, so only the database protects the data.
    /// </summary>
    /// <remarks>
    /// Keep this below 100 calls at once: that is the size of the connection pool, and waiting for a connection then fails.
    /// </remarks>
    [SqlServerTheory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    public async Task EveryTakenPayment_IsRecordedAndPublishedOnce_WhateverHappensMeanwhile(bool isSeveralServers, int seed)
    {
        var services = fixture.ResetServices();
        var random = new Random(seed);
        var baskets = await SeedAsync(services, 7);
        var firstRecordings = new ConcurrentDictionary<string, int>();
        var paymentProblems = new ConcurrentQueue<string>();

        Task RunAsync(string name, bool isPayment, Func<IServiceProvider, Task> action)
        {
            var delay = random.Next(0, 80);
            return Task.Run(async () =>
            {
                await Task.Delay(delay);
                try
                {
                    using var scope = services.CreateScope();
                    await action(scope.ServiceProvider);
                }
                catch (Exception ex)
                {
                    // Anybody else may lose a deadlock and try again. A payment may not.
                    output.WriteLine($"{name}: {ex.GetBaseException().Message}");
                    if (isPayment)
                    {
                        paymentProblems.Enqueue($"{name}: {ex.GetBaseException().Message}");
                    }
                }
            });
        }

        Task PayInRaceAsync(string name, Guid invoiceId, string transactionId, string? eventId = null) => RunAsync(name, isPayment: true, async sp =>
        {
            firstRecordings.TryAdd(transactionId, 0);
            if (await PayAsync(sp, invoiceId, transactionId, eventId))
            {
                firstRecordings.AddOrUpdate(transactionId, 1, (_, count) => count + 1);
            }
        });

        Task RunAllAsync() => Task.WhenAll(baskets.SelectMany((b, i) =>
        {
            List<Task> tasks =
            [
                PayInRaceAsync("late webhook", b.First.Id, $"pi_a{i}", $"evt_a{i}"),
                PayInRaceAsync("late webhook again", b.First.Id, $"pi_a{i}", $"evt_a{i}"),
                PayInRaceAsync("late return page", b.First.Id, $"pi_a{i}"),
                RunAsync("third checkout", false, sp => sp.GetRequiredService<IInvoiceService>().CreateOrderFromBasketAsync(b.Basket, b.Session, suppressNotifications: true)),
                RunAsync("failure webhook", false, sp => sp.GetRequiredService<IPaymentService>().RecordPaymentFailureAsync(new RecordPaymentFailureParameters
                {
                    InvoiceId = b.Second.Id,
                    ProviderAlias = "stripe",
                    TransactionId = $"pi_x{i}",
                    WebhookEventId = $"evt_x{i}",
                    Reason = "declined"
                })),
                RunAsync("mark pending", false, sp => sp.GetRequiredService<IPaymentService>().MarkInvoicePendingPaymentAsync(b.Second.Id, "stripe", $"pi_b{i}")),
                RunAsync("release hold", false, sp => CheckoutInvoices(sp).ReleasePaymentHoldAsync(b.Basket.Id)),
                RunAsync("checkout cancel", false, sp => CheckoutInvoices(sp).CancelUnpaidInvoiceAsync(b.Second.Id, "Checkout address jurisdiction, pickup location, or billing email changed before payment."))
            ];
            if (i % 2 == 0)
            {
                tasks.Add(PayInRaceAsync("newer webhook", b.Second.Id, $"pi_b{i}", $"evt_b{i}"));
                tasks.Add(PayInRaceAsync("newer return page", b.Second.Id, $"pi_b{i}"));
            }

            if (i % 3 == 0)
            {
                var cancelled = i == 0 ? b.First.Id : b.Second.Id;
                tasks.Add(RunAsync("staff cancel", false, sp => sp.GetRequiredService<IInvoiceService>().CancelInvoiceAsync(
                    new CancelInvoiceParameters { InvoiceId = cancelled, Reason = "Fraud", AuthorName = "Staff" })));
            }

            return tasks;
        }).ToList());

        if (isSeveralServers)
        {
            await InvoicePaymentLocks.ExecuteLockedAllAsync(baskets.SelectMany(b => new[] { b.First.Id, b.Second.Id }), RunAllAsync);
        }
        else
        {
            await RunAllAsync();
        }

        paymentProblems.ShouldBeEmpty();
        firstRecordings.ShouldAllBe(p => p.Value == 1);
        await using var db = services.CreateDbContext();
        var recorded = await db.Payments.Where(p => p.PaymentSuccess).Select(p => p.TransactionId!).ToListAsync();
        recorded.Order().ShouldBe(firstRecordings.Keys.Order());

        var invoices = await db.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .Include(i => i.Orders!)
                .ThenInclude(o => o.LineItems)
            .AsSplitQuery()
            .ToListAsync();
        invoices
            .Where(i => i.Payments!.Any(p => p.PaymentSuccess) &&
                        i.Orders!.Any(o => o.Status is not (OrderStatus.OnHold or OrderStatus.Cancelled)))
            .GroupBy(i => i.BasketId)
            .ShouldAllBe(paidAndShippable => paidAndShippable.Count() == 1);

        var needed = invoices
            .SelectMany(i => i.Orders!)
            .Where(o => o.Status != OrderStatus.Cancelled)
            .Sum(o => o.LineItems!.Where(li => li.ProductId != null).Sum(li => li.Quantity) - UnreservedStock.Get(o).Values.Sum());
        (await db.ProductWarehouses.SumAsync(pw => pw.ReservedStock)).ShouldBe(needed);
    }

    private static ICheckoutInvoiceService CheckoutInvoices(IServiceProvider services) =>
        (ICheckoutInvoiceService)services.GetRequiredService<IInvoiceService>();

    /// <returns>True when this call recorded the payment, false when it was recorded already.</returns>
    private static async Task<bool> PayAsync(IServiceProvider services, Guid invoiceId, string transactionId, string? eventId = null)
    {
        var result = await services.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoiceId,
            ProviderAlias = "stripe",
            TransactionId = transactionId,
            Amount = Price,
            WebhookEventId = eventId
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        return result.Messages.Count == 0;
    }

    /// <summary>
    /// Baskets that were checked out twice: the first invoice is cancelled, the second is open.
    /// </summary>
    private static async Task<List<SeededBasket>> SeedAsync(ServiceTestFixture services, int count)
    {
        var builder = services.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        builder.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var root = builder.CreateProductRoot("Jacket", builder.CreateTaxGroup("Zero", 0m));
        var product = builder.CreateProduct("Jacket", root, Price);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 1000, trackStock: true);
        await builder.SaveChangesAsync();

        var checkout = services.GetService<ICheckoutService>();
        var invoices = services.GetService<IInvoiceService>();
        List<SeededBasket> baskets = [];
        for (var i = 0; i < count; i++)
        {
            services.MockHttpContext.ClearSession();
            var email = $"shopper{i}@example.com";
            var basket = checkout.CreateBasket("USD", "$");
            basket.BillingAddress = builder.CreateTestAddress(email: email, countryCode: "GB");
            basket.ShippingAddress = builder.CreateTestAddress(email: email, countryCode: "GB");
            await checkout.AddToBasketAsync(basket, checkout.CreateLineItem(product, 1), "GB");
            await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
            var initialized = await checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters
            {
                Basket = basket,
                CountryCode = "GB",
                AutoSelectShipping = true,
                Email = email
            });
            initialized.Success.ShouldBeTrue();
            var ready = initialized.ResultObject!.Basket;
            var session = new CheckoutSession
            {
                BasketId = ready.Id,
                BillingAddress = ready.BillingAddress,
                ShippingAddress = ready.ShippingAddress,
                SelectedShippingOptions = initialized.ResultObject.GroupingResult.Groups.ToDictionary(
                    g => g.GroupId,
                    g => g.AvailableShippingOptions.First().SelectionKey)
            };

            var first = await CheckOutAsync(1);
            var second = await CheckOutAsync(2);
            baskets.Add(new SeededBasket(ready, session, first, second));

            async Task<Invoice> CheckOutAsync(int minute)
            {
                var created = await invoices.CreateOrderFromBasketAsync(ready, session, suppressNotifications: true);
                created.Success.ShouldBeTrue();
                ready.DateUpdated = DateTime.UtcNow.AddMinutes(minute);
                await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = ready });
                return created.ResultObject!;
            }
        }

        services.DbContext.ChangeTracker.Clear();
        return baskets;
    }

    private sealed record SeededBasket(Basket Basket, CheckoutSession Session, Invoice First, Invoice Second);
}
