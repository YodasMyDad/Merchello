using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Testing.Builders;
using Merchello.Testing.Host;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.MilestoneP6;

/// <summary>
/// Post-audit coverage for the <c>Merchello.Testing</c> harness itself: both real
/// <see cref="IEFCoreScope{TDbContext}"/> <c>ExecuteWithContextAsync</c> overloads, the real
/// <c>CreateScope(repositoryCacheMode, scopeFileSystems)</c> signature, Umbraco's LIFO ambient scope rule,
/// the ambient-scope probe, and max-length parity for value-converted (JSON) columns.
/// </summary>
public class PostAuditTestHarnessTests
{
    [Fact]
    public async Task API01_ExecuteWithContextAsync_TaskOverload_AwaitsCallbackAndCommitsOnlyWhenCompleted()
    {
        using var host = new InMemoryMerchelloTestHost();
        var committed = new CustomerBuilder().WithEmail("task-overload-commit@example.test").Build();
        var rolledBack = new CustomerBuilder().WithEmail("task-overload-rollback@example.test").Build();

        // Task ExecuteWithContextAsync<T>(Func<TDbContext, Task>) + Complete() => committed
        var callbackRanToCompletion = false;
        using (var scope = host.ScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<Task>(async db =>
            {
                db.Customers.Add(committed);
                await db.SaveChangesAsync();
                await Task.Yield();
                callbackRanToCompletion = true;
            });

            // The returned task must represent the whole callback, not just its synchronous prefix
            callbackRanToCompletion.ShouldBeTrue();
            scope.Complete();
        }

        // Same overload without Complete() => rolled back
        using (var scope = host.ScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<Task>(async db =>
            {
                db.Customers.Add(rolledBack);
                await db.SaveChangesAsync();
            });
        }

        // Task<T> ExecuteWithContextAsync<T>(Func<TDbContext, Task<T>>) still returns the callback's value
        using (var scope = host.ScopeProvider.CreateScope())
        {
            var emails = await scope.ExecuteWithContextAsync(db =>
                db.Customers.AsNoTracking().Select(c => c.Email).ToListAsync());
            scope.Complete();
            emails.ShouldBe([committed.Email]);
        }

        await using var verifyDb = host.CreateDbContext();
        (await verifyDb.Customers.AnyAsync(c => c.Id == committed.Id)).ShouldBeTrue();
        (await verifyDb.Customers.AnyAsync(c => c.Id == rolledBack.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task API01_ExecuteWithContextAsync_TaskOverload_PropagatesCallbackFailureAndKeepsPostCompleteGuard()
    {
        using var host = new InMemoryMerchelloTestHost();

        using (var scope = host.ScopeProvider.CreateScope())
        {
            var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
                scope.ExecuteWithContextAsync<Task>(async _ =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("callback failed");
                }));
            ex.Message.ShouldBe("callback failed");
        }

        // Documented project invariant: never call ExecuteWithContextAsync after Complete() (either overload)
        using (var completedScope = host.ScopeProvider.CreateScope())
        {
            completedScope.Complete();
            await Should.ThrowAsync<InvalidOperationException>(() =>
                completedScope.ExecuteWithContextAsync<Task>(_ => Task.CompletedTask));
            await Should.ThrowAsync<InvalidOperationException>(() =>
                completedScope.ExecuteWithContextAsync(db => db.Customers.CountAsync()));
        }
    }

    [Fact]
    public async Task T9_CreateScope_ScopeFileSystemsTrue_IsNotTreatedAsAutoComplete()
    {
        using var host = new InMemoryMerchelloTestHost();
        var customer = new CustomerBuilder().WithEmail("scope-file-systems@example.test").Build();

        // Real signature: CreateScope(RepositoryCacheMode repositoryCacheMode, bool? scopeFileSystems).
        // There is no auto-complete on Umbraco's EF Core scope provider: without Complete() the scope rolls back.
        using (var scope = host.ScopeProvider.CreateScope(scopeFileSystems: true))
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.Customers.Add(customer);
                await db.SaveChangesAsync();
                return true;
            });
        }

        await using var verifyDb = host.CreateDbContext();
        (await verifyDb.Customers.AnyAsync(c => c.Id == customer.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task T9_DisposingScopeThatIsNotInnermost_ThrowsLikeUmbraco_AndRollsBackAmbientTransaction()
    {
        using var host = new InMemoryMerchelloTestHost();
        var customer = new CustomerBuilder().WithEmail("lifo-violation@example.test").Build();

        var outer = host.ScopeProvider.CreateScope();
        await outer.ExecuteWithContextAsync(async db =>
        {
            db.Customers.Add(customer);
            await db.SaveChangesAsync();
            return true;
        });

        var first = host.ScopeProvider.CreateScope();
        var second = host.ScopeProvider.CreateScope();
        first.Complete();
        second.Complete();

        // 'second' is the ambient (innermost) scope, so disposing 'first' is out of order
        var ex = Should.Throw<InvalidOperationException>(() => first.Dispose());
        ex.Message.ShouldContain("not the Ambient Scope");

        // The remaining scopes still unwind cleanly, but a corrupted scope chain must never commit
        second.Dispose();
        outer.Complete().ShouldBeFalse();
        outer.Dispose();

        await using var verifyDb = host.CreateDbContext();
        (await verifyDb.Customers.AnyAsync(c => c.Id == customer.Id)).ShouldBeFalse();
    }

    [Fact]
    public async Task T9_TaskWhenAllOverDbCallsInsideOpenScope_SurfacesAmbientScopeCorruption()
    {
        using var host = new InMemoryMerchelloTestHost();
        var scopeProvider = host.ScopeProvider;

        static async Task<int> DbCallAsync(
            IEFCoreScopeProvider<MerchelloDbContext> scopeProvider,
            TaskCompletionSource opened,
            Task release)
        {
            using var scope = scopeProvider.CreateScope();
            var count = await scope.ExecuteWithContextAsync(db => db.Customers.CountAsync());
            opened.SetResult();
            await release;
            scope.Complete();
            return count;
        }

        using var outer = scopeProvider.CreateScope();

        var firstOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The Task.WhenAll shape AGENTS.md forbids: two DB-touching calls in flight on one ambient scope
        var first = DbCallAsync(scopeProvider, firstOpened, releaseFirst.Task);
        var second = DbCallAsync(scopeProvider, secondOpened, releaseSecond.Task);
        await Task.WhenAll(firstOpened.Task, secondOpened.Task);

        // First call finishes while the second call's scope is still the ambient one
        releaseFirst.SetResult();
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => first);
        ex.Message.ShouldContain("not the Ambient Scope");

        releaseSecond.SetResult();
        (await second).ShouldBe(0);
        outer.Complete().ShouldBeFalse();
    }

    [Fact]
    public async Task T5_MaxLengthInterceptor_RejectsOversizedValueConvertedJsonColumn()
    {
        using var host = new InMemoryMerchelloTestHost();
        var customer = new CustomerBuilder().WithEmail("json-maxlen@example.test").Build();
        var invoice = new InvoiceBuilder()
            .WithCustomer(customer)
            .AddLineItem("Parcel", 10m)
            .Build();
        var order = invoice.Orders!.Single();
        var warehouse = new Warehouse { Id = Guid.NewGuid(), Name = "Json WH", Code = "JSON-WH" };
        order.WarehouseId = warehouse.Id;

        await host.SeedAsync(db =>
        {
            db.Customers.Add(customer);
            db.Warehouses.Add(warehouse);
            db.Invoices.Add(invoice);
            return Task.CompletedTask;
        });

        // Control: a normal address fits merchelloShipments.Address (HasMaxLength(1500))
        await host.SeedAsync(db =>
        {
            db.Shipments.Add(new Shipment
            {
                OrderId = order.Id,
                WarehouseId = warehouse.Id,
                Address = new Address { Name = "Alex Mercer", AddressOne = "1 High St", CountryCode = "GB" }
            });
            return Task.CompletedTask;
        });

        // The CLR value is an Address object, so only the serialised provider value can reveal the overflow
        var ex = await Should.ThrowAsync<DbUpdateException>(() => host.SeedAsync(db =>
        {
            db.Shipments.Add(new Shipment
            {
                OrderId = order.Id,
                WarehouseId = warehouse.Id,
                Address = new Address { Name = "Alex Mercer", AddressOne = new string('a', 1600), CountryCode = "GB" }
            });
            return Task.CompletedTask;
        }));
        ex.Message.ShouldContain("truncated");
        ex.Message.ShouldContain("'Address'");
        ex.Message.ShouldContain("1500");

        await using var verifyDb = host.CreateDbContext();
        (await verifyDb.Shipments.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task API07_InMemoryMerchelloTestHost_EnforcesMaxLengthsByDefault_AndConstructorOverloadOptsOut()
    {
        static Task SeedOversizedPaymentAsync(InMemoryMerchelloTestHost host)
        {
            var customer = new CustomerBuilder().WithEmail("maxlen-opt-out@example.test").Build();
            var invoice = new InvoiceBuilder()
                .WithCustomer(customer)
                .AddLineItem("Upsell", 19.99m)
                .WithPayment(19.99m)
                .Build();
            invoice.Payments!.Single().IdempotencyKey = new string('k', 257); // MaxLength(256)

            return host.SeedAsync(db =>
            {
                db.Customers.Add(customer);
                db.Invoices.Add(invoice);
                return Task.CompletedTask;
            });
        }

        // Every pre-existing constructor shape keeps enforcement on
        using (var defaultHost = new InMemoryMerchelloTestHost())
        {
            await Should.ThrowAsync<DbUpdateException>(() => SeedOversizedPaymentAsync(defaultHost));
        }

        using (var namedArgsHost = new InMemoryMerchelloTestHost(storeCurrencyCode: "GBP", defaultShippingCountry: "GB"))
        {
            await Should.ThrowAsync<DbUpdateException>(() => SeedOversizedPaymentAsync(namedArgsHost));
        }

        // Opt-out restores plain SQLite behaviour for integrators with over-length seeds
        using var optOutHost = new InMemoryMerchelloTestHost("GBP", "GB", enforceMaxLengths: false);
        optOutHost.Settings.StoreCurrencyCode.ShouldBe("GBP");
        await SeedOversizedPaymentAsync(optOutHost);

        using var scope = optOutHost.ScopeProvider.CreateScope();
        var storedKeyLength = await scope.ExecuteWithContextAsync(async db =>
            (await db.Payments.AsNoTracking().SingleAsync()).IdempotencyKey!.Length);
        scope.Complete();
        storedKeyLength.ShouldBe(257);
    }

    [Fact]
    public async Task T1_HasAmbientScope_ReportsOpenScopeOfCallingFlowOnly()
    {
        using var host = new InMemoryMerchelloTestHost();
        var scopeProvider = host.ScopeProvider;

        TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider).ShouldBeFalse();

        using (var outer = scopeProvider.CreateScope())
        {
            TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider).ShouldBeTrue();

            using (var inner = scopeProvider.CreateScope())
            {
                TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider).ShouldBeTrue();
                inner.Complete();
            }

            // Still inside the outer scope after the nested scope is gone
            TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider).ShouldBeTrue();

            // A callee awaited while the scope is open sees it (this is what a mocked collaborator observes)
            (await ObserveFromCalleeAsync(scopeProvider)).ShouldBeTrue();
            outer.Complete();
        }

        TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider).ShouldBeFalse();
        (await ObserveFromCalleeAsync(scopeProvider)).ShouldBeFalse();

        // A scope opened and released inside a callee never leaks into its caller
        await OpenAndReleaseScopeAsync(scopeProvider);
        TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider).ShouldBeFalse();

        // Scopes of another provider are invisible, and foreign providers are rejected instead of reporting false
        using var otherHost = new InMemoryMerchelloTestHost();
        using (var otherScope = otherHost.ScopeProvider.CreateScope())
        {
            TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider).ShouldBeFalse();
            otherScope.Complete();
        }

        Should.Throw<ArgumentException>(() =>
            TestEfCoreScopeProviderProxy.HasAmbientScope(Moq.Mock.Of<IEFCoreScopeProvider<MerchelloDbContext>>()));
    }

    private static async Task<bool> ObserveFromCalleeAsync(IEFCoreScopeProvider<MerchelloDbContext> scopeProvider)
    {
        await Task.Yield();
        return TestEfCoreScopeProviderProxy.HasAmbientScope(scopeProvider);
    }

    private static async Task OpenAndReleaseScopeAsync(IEFCoreScopeProvider<MerchelloDbContext> scopeProvider)
    {
        using var scope = scopeProvider.CreateScope();
        _ = await scope.ExecuteWithContextAsync(db => db.Customers.CountAsync());
        scope.Complete();
    }
}
