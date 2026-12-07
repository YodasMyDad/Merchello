using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

/// <summary>
/// Wave 4 unit tests for Merchello.ArchitectureAnalyzers rules MERCH024-MERCH027.
/// Verifies both positive detections and compliant negative cases.
/// </summary>
public class Wave4ArchitectureAnalyzersTests
{
    private static readonly MetadataReference[] BaseReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Queryable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.Linq.Expressions.Expression).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Collections").Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location)
    ];

    [Fact]
    public async Task Merch024_FlagsInventoryMutationInsideExecuteWithContextAsync_AndAllowsOutsideScope()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Merchello.Core.Sample.Services;

            public interface IInventoryService
            {
                Task ReserveStockAsync(Guid productId, Guid warehouseId, int qty, CancellationToken ct = default);
                Task ReleaseReservationAsync(Guid productId, Guid warehouseId, int qty, CancellationToken ct = default);
                Task ReverseAllocationAsync(Guid productId, Guid warehouseId, int qty, CancellationToken ct = default);
                Task AllocateStockAsync(Guid productId, Guid warehouseId, int qty, CancellationToken ct = default);
            }

            public interface IEfCoreScope
            {
                Task<T> ExecuteWithContextAsync<T>(Func<object, Task<T>> action);
            }

            public class SampleOrderService(IInventoryService inventory, IEfCoreScope scope)
            {
                public async Task BadAsync(CancellationToken ct)
                {
                    await scope.ExecuteWithContextAsync(async db =>
                    {
                        await inventory.ReserveStockAsync(Guid.NewGuid(), Guid.NewGuid(), 1, ct);
                        await inventory.ReleaseReservationAsync(Guid.NewGuid(), Guid.NewGuid(), 1, ct);
                        await inventory.ReverseAllocationAsync(Guid.NewGuid(), Guid.NewGuid(), 1, ct);
                        await inventory.AllocateStockAsync(Guid.NewGuid(), Guid.NewGuid(), 1, ct);
                        return true;
                    });
                }

                public async Task GoodAsync(CancellationToken ct)
                {
                    await inventory.ReserveStockAsync(Guid.NewGuid(), Guid.NewGuid(), 1, ct);
                    await scope.ExecuteWithContextAsync(async db =>
                    {
                        await Task.CompletedTask;
                        return true;
                    });
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(new NoNestedInventoryMutationInScopeAnalyzer(), code, "SampleOrderService.cs");
        var merch024 = diagnostics.Where(d => d.Id == "MERCH024").ToList();

        merch024.Count.ShouldBe(4);
        merch024.Select(d => d.GetMessage()).ShouldContain(m => m.Contains("ReserveStockAsync"));
        merch024.Select(d => d.GetMessage()).ShouldContain(m => m.Contains("ReleaseReservationAsync"));
        merch024.Select(d => d.GetMessage()).ShouldContain(m => m.Contains("ReverseAllocationAsync"));
        merch024.Select(d => d.GetMessage()).ShouldContain(m => m.Contains("AllocateStockAsync"));
    }

    [Fact]
    public async Task Merch025_FlagsMultipleCollectionIncludesWithoutAsSplitQuery_AndAllowsSplitOrSingleCollection()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Linq.Expressions;
            using System.Threading.Tasks;

            namespace Microsoft.EntityFrameworkCore
            {
                public interface IIncludableQueryable<out TEntity, out TProperty> : IQueryable<TEntity> { }
                public static class EntityFrameworkQueryableExtensions
                {
                    public static IIncludableQueryable<TEntity, TProperty> Include<TEntity, TProperty>(
                        this IQueryable<TEntity> source, Expression<Func<TEntity, TProperty>> navigationPropertyPath) => default!;
                    public static IIncludableQueryable<TEntity, TProperty> ThenInclude<TEntity, TPreviousProperty, TProperty>(
                        this IIncludableQueryable<TEntity, IEnumerable<TPreviousProperty>> source,
                        Expression<Func<TPreviousProperty, TProperty>> navigationPropertyPath) => default!;
                    public static IIncludableQueryable<TEntity, TProperty> ThenInclude<TEntity, TPreviousProperty, TProperty>(
                        this IIncludableQueryable<TEntity, TPreviousProperty> source,
                        Expression<Func<TPreviousProperty, TProperty>> navigationPropertyPath) => default!;
                    public static IQueryable<TEntity> AsSplitQuery<TEntity>(this IQueryable<TEntity> source) => source;
                    public static Task<List<TEntity>> ToListAsync<TEntity>(this IQueryable<TEntity> source) => Task.FromResult(new List<TEntity>());
                }
            }

            namespace Merchello.Core.Sample
            {
                using Microsoft.EntityFrameworkCore;

                public class Invoice
                {
                    public Customer Customer { get; set; } = null!;
                    public ICollection<Order> Orders { get; set; } = [];
                    public ICollection<Payment> Payments { get; set; } = [];
                }
                public class Customer { public string Name { get; set; } = ""; }
                public class Order { public ICollection<LineItem> LineItems { get; set; } = []; }
                public class LineItem { }
                public class Payment { }

                public class SampleQueryService
                {
                    public Task<List<Invoice>> BadTwoSiblingCollections(IQueryable<Invoice> invoices) =>
                        invoices
                            .Include(i => i.Orders)
                            .Include(i => i.Payments)
                            .ToListAsync();

                    public Task<List<Invoice>> BadNestedThenIncludeCollections(IQueryable<Invoice> invoices) =>
                        invoices
                            .Include(i => i.Orders)
                                .ThenInclude(o => o.LineItems)
                            .ToListAsync();

                    public Task<List<Invoice>> GoodSplitQuery(IQueryable<Invoice> invoices) =>
                        invoices
                            .AsSplitQuery()
                            .Include(i => i.Orders)
                            .Include(i => i.Payments)
                            .ToListAsync();

                    public Task<List<Invoice>> GoodSingleCollectionAndReference(IQueryable<Invoice> invoices) =>
                        invoices
                            .Include(i => i.Customer)
                            .Include(i => i.Orders)
                            .ToListAsync();
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(
            new RequireSplitQueryForMultipleCollectionIncludesAnalyzer(),
            code,
            "SampleQueryService.cs");

        var merch025 = diagnostics.Where(d => d.Id == "MERCH025").ToList();
        merch025.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Merch026_FlagsSyncStoreSettingsInAsyncOrEfScope_AndAllowsSyncEntryPointsAndAsyncOverload()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Merchello.Core.Sample.Services;

            public interface IMerchelloStoreSettingsService
            {
                object GetRuntimeSettings();
                object GetStoreConfiguration();
                Task<object> GetRuntimeSettingsAsync(CancellationToken ct = default);
            }

            public interface IEfCoreScope
            {
                Task<T> ExecuteWithContextAsync<T>(Func<object, Task<T>> action);
            }

            public class SampleSettingsCallerService(IMerchelloStoreSettingsService storeSettings, IEfCoreScope scope)
            {
                public async Task BadAsyncMethodAsync(CancellationToken ct)
                {
                    _ = storeSettings.GetRuntimeSettings();
                    _ = storeSettings.GetStoreConfiguration();
                    await Task.CompletedTask;
                }

                public Task BadInsideScopeLambda()
                {
                    return scope.ExecuteWithContextAsync(db =>
                    {
                        _ = storeSettings.GetRuntimeSettings();
                        return Task.FromResult(true);
                    });
                }

                public async Task GoodAsyncMethodAsync(CancellationToken ct)
                {
                    _ = await storeSettings.GetRuntimeSettingsAsync(ct);
                }

                public object GoodSyncEntryPoint()
                {
                    return storeSettings.GetRuntimeSettings();
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(
            new NoSyncStoreSettingsInAsyncContextAnalyzer(),
            code,
            "SampleSettingsCallerService.cs");

        var merch026 = diagnostics.Where(d => d.Id == "MERCH026").ToList();
        merch026.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Merch027_FlagsInMemorySkipTakeAfterToListAsyncOnCoreEntitySets_AndAllowsSqlPaging()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Microsoft.EntityFrameworkCore
            {
                public abstract class DbSet<TEntity> : IQueryable<TEntity> where TEntity : class
                {
                    public Type ElementType => typeof(TEntity);
                    public System.Linq.Expressions.Expression Expression => null!;
                    public IQueryProvider Provider => null!;
                    public IEnumerator<TEntity> GetEnumerator() => throw new NotImplementedException();
                    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
                }

                public static class EntityFrameworkQueryableExtensions
                {
                    public static IQueryable<TEntity> AsNoTracking<TEntity>(this IQueryable<TEntity> source) where TEntity : class => source;
                    public static Task<List<TEntity>> ToListAsync<TEntity>(this IQueryable<TEntity> source, CancellationToken ct = default) => Task.FromResult(new List<TEntity>());
                }
            }

            namespace Merchello.Core.Sample.Services
            {
                using Microsoft.EntityFrameworkCore;

                public class Invoice { public Guid Id { get; set; } public bool IsDeleted { get; set; } }
                public class Customer { public Guid Id { get; set; } }

                public class FakeDbContext
                {
                    public DbSet<Invoice> Invoices { get; set; } = null!;
                    public DbSet<Customer> Customers { get; set; } = null!;
                }

                public interface IEfCoreScope
                {
                    Task<T> ExecuteWithContextAsync<T>(Func<FakeDbContext, Task<T>> action);
                }

                public class SampleInvoiceService
                {
                    public async Task<List<Invoice>> BadInMemoryPagingAsync(FakeDbContext db, int page, int pageSize, CancellationToken ct)
                    {
                        var all = await db.Invoices
                            .AsNoTracking()
                            .Where(i => !i.IsDeleted)
                            .ToListAsync(ct);

                        var filtered = all.Where(i => i.Id != Guid.Empty).ToList();
                        return filtered.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                    }

                    public async Task<List<Invoice>> BadScopeReturnedInMemoryPagingAsync(IEfCoreScope scope, int page, int pageSize, CancellationToken ct)
                    {
                        var all = await scope.ExecuteWithContextAsync(async db =>
                            await db.Invoices
                                .AsNoTracking()
                                .Where(i => !i.IsDeleted)
                                .ToListAsync(ct));

                        return all.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                    }

                    public async Task<List<Invoice>> GoodSqlPagingAsync(FakeDbContext db, int page, int pageSize, CancellationToken ct)
                    {
                        return await db.Invoices
                            .AsNoTracking()
                            .Where(i => !i.IsDeleted)
                            .Skip((page - 1) * pageSize)
                            .Take(pageSize)
                            .ToListAsync(ct);
                    }
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(
            new NoInMemoryPagingAfterToListAsyncAnalyzer(),
            code,
            "SampleInvoiceService.cs");

        var merch027 = diagnostics.Where(d => d.Id == "MERCH027").ToList();
        merch027.Count.ShouldBe(2);
        merch027.Select(d => d.GetMessage()).ShouldContain(m => m.Contains("BadInMemoryPagingAsync") && m.Contains("Invoices"));
        merch027.Select(d => d.GetMessage()).ShouldContain(m => m.Contains("BadScopeReturnedInMemoryPagingAsync") && m.Contains("Invoices"));
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(
        DiagnosticAnalyzer analyzer,
        string sourceCode,
        string filePath)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode, path: filePath);
        var compilation = CSharpCompilation.Create(
            assemblyName: "Merchello.AnalyzerSubject",
            syntaxTrees: [syntaxTree],
            references: BaseReferences,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var compilerErrors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        compilerErrors.ShouldBeEmpty(string.Join(Environment.NewLine, compilerErrors.Select(e => e.ToString())));

        var withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }
}
