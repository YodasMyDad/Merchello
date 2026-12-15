using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

/// <summary>
/// Unit tests for MERCH041 (RequireWriteScopeForEfCoreMutationsAnalyzer) and verification
/// that existing EF Core scope analyzers (MERCH004, MERCH028) also inspect ExecuteWriteWithContextAsync.
/// </summary>
public class RequireWriteScopeForEfCoreMutationsAnalyzerTests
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

    private const string SharedStubs = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;

        namespace Microsoft.EntityFrameworkCore
        {
            public class DbContext
            {
                public DatabaseFacade Database { get; } = new();
                public Task<int> SaveChangesAsync(CancellationToken ct = default) => Task.FromResult(1);
                public int SaveChanges() => 1;
            }

            public class DatabaseFacade
            {
                public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;
                public Task<int> ExecuteSqlRawAsync(string sql, CancellationToken ct = default) => Task.FromResult(1);
                public Task<int> ExecuteSqlInterpolatedAsync(FormattableString sql, CancellationToken ct = default) => Task.FromResult(1);
            }

            public class DbSet<T> : IQueryable<T>
            {
                public Type ElementType => typeof(T);
                public System.Linq.Expressions.Expression Expression => Enumerable.Empty<T>().AsQueryable().Expression;
                public IQueryProvider Provider => Enumerable.Empty<T>().AsQueryable().Provider;
                public IEnumerator<T> GetEnumerator() => Enumerable.Empty<T>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
                public void Add(T entity) { }
            }

            public static class EntityFrameworkQueryableExtensions
            {
                public static Task<T?> FirstOrDefaultAsync<T>(this IQueryable<T> source, CancellationToken ct = default) => Task.FromResult(default(T));
                public static Task<List<T>> ToListAsync<T>(this IQueryable<T> source, CancellationToken ct = default) => Task.FromResult(new List<T>());
                public static Task<int> ExecuteUpdateAsync<T>(this IQueryable<T> source, CancellationToken ct = default) => Task.FromResult(1);
                public static Task<int> ExecuteDeleteAsync<T>(this IQueryable<T> source, CancellationToken ct = default) => Task.FromResult(1);
            }
        }

        namespace Umbraco.Cms.Persistence.EFCore.Scoping
        {
            public interface IEfCoreScope<out TDbContext> : IDisposable
            {
                Task<T> ExecuteWithContextAsync<T>(Func<TDbContext, Task<T>> action);
                bool Complete();
            }

            public interface IEFCoreScopeProvider<out TDbContext>
            {
                IEfCoreScope<TDbContext> CreateScope();
            }
        }

        namespace Merchello.Core.Data
        {
            using Microsoft.EntityFrameworkCore;

            public class Item { public int Id { get; set; } }

            public class MerchelloDbContext : DbContext
            {
                public DbSet<Item> Items { get; } = new();
            }

            public static class MerchelloDbContextExtensions
            {
                public static Task SaveChangesAsyncLogged(this MerchelloDbContext db, CancellationToken ct = default) => db.SaveChangesAsync(ct);
            }
        }

        namespace Merchello.Core.Data.Extensions
        {
            using Merchello.Core.Data;
            using Umbraco.Cms.Persistence.EFCore.Scoping;

            public static class MerchelloEfCoreScopeExtensions
            {
                public static Task<T> ExecuteWriteWithContextAsync<T>(
                    this IEfCoreScope<MerchelloDbContext> scope,
                    Func<MerchelloDbContext, Task<T>> method,
                    CancellationToken ct = default)
                    => scope.ExecuteWithContextAsync(async db =>
                    {
                        await db.EnsureSqliteWriteLockAsync(ct);
                        return await method(db);
                    });

                public static Task EnsureSqliteWriteLockAsync(
                    this MerchelloDbContext db,
                    CancellationToken ct = default)
                    => Task.CompletedTask;
            }
        }
        """;

    [Fact]
    public async Task Merch041_AllowsReadOnlyScopes_ExecuteWriteWithContextAsync_AndEnsureLockBeforeSelect()
    {
        const string code = SharedStubs + """
            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Data;
                using Merchello.Core.Data.Extensions;
                using Microsoft.EntityFrameworkCore;
                using Umbraco.Cms.Persistence.EFCore.Scoping;

                public class GoodWriteScopeService(IEFCoreScopeProvider<MerchelloDbContext> scopeProvider)
                {
                    public async Task<Item?> ReadOnlyAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        var item = await scope.ExecuteWithContextAsync(async db =>
                            await db.Items.FirstOrDefaultAsync(ct));
                        scope.Complete();
                        return item;
                    }

                    public async Task<bool> WriteViaExtensionAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        var ok = await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            var existing = await db.Items.FirstOrDefaultAsync(ct);
                            db.Items.Add(new Item { Id = existing?.Id ?? 1 });
                            await db.SaveChangesAsync(ct);
                            return true;
                        }, ct);
                        scope.Complete();
                        return ok;
                    }

                    public async Task<bool> WriteWithExplicitEnsureFirstAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        var ok = await scope.ExecuteWithContextAsync(async db =>
                        {
                            await db.EnsureSqliteWriteLockAsync(ct);
                            var existing = await db.Items.FirstOrDefaultAsync(ct);
                            db.Items.Add(new Item { Id = existing?.Id ?? 2 });
                            await db.SaveChangesAsync(ct);
                            return true;
                        });
                        scope.Complete();
                        return ok;
                    }

                    public async Task<bool> ConditionalWriteBranchPromotesBeforeBranchSelectAsync(bool shouldWrite, CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        var ok = await scope.ExecuteWithContextAsync(async db =>
                        {
                            if (shouldWrite)
                            {
                                await db.EnsureSqliteWriteLockAsync(ct);
                                _ = await db.Items.FirstOrDefaultAsync(ct);
                                await db.SaveChangesAsync(ct);
                                return true;
                            }
                            else
                            {
                                _ = await db.Items.FirstOrDefaultAsync(ct);
                                return false;
                            }
                        });
                        scope.Complete();
                        return ok;
                    }

                    public async Task<int> ReadOnlyPragmaSqlAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        var res = await scope.ExecuteWithContextAsync(async db =>
                            await db.Database.ExecuteSqlRawAsync("PRAGMA busy_timeout;", ct));
                        scope.Complete();
                        return res;
                    }
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(new RequireWriteScopeForEfCoreMutationsAnalyzer(), code);
        diagnostics.Where(d => d.Id == "MERCH041").ShouldBeEmpty();
    }

    [Fact]
    public async Task Merch041_FlagsUnpromotedMutations_AndFlagsEnsureCalledAfterSelect()
    {
        const string code = SharedStubs + """
            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Data;
                using Merchello.Core.Data.Extensions;
                using Microsoft.EntityFrameworkCore;
                using Umbraco.Cms.Persistence.EFCore.Scoping;

                public class BadWriteScopeService(IEFCoreScopeProvider<MerchelloDbContext> scopeProvider)
                {
                    public async Task BadSaveChangesAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        await scope.ExecuteWithContextAsync(async db =>
                        {
                            _ = await db.Items.FirstOrDefaultAsync(ct);
                            await db.SaveChangesAsync(ct);
                            return true;
                        });
                        scope.Complete();
                    }

                    public async Task BadSaveChangesLoggedAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        await scope.ExecuteWithContextAsync(async db =>
                        {
                            await db.SaveChangesAsyncLogged(ct);
                            return true;
                        });
                        scope.Complete();
                    }

                    public async Task BadExecuteUpdateAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        await scope.ExecuteWithContextAsync(async db =>
                            await db.Items.ExecuteUpdateAsync(ct));
                        scope.Complete();
                    }

                    public async Task BadExecuteDeleteAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        await scope.ExecuteWithContextAsync(async db =>
                            await db.Items.ExecuteDeleteAsync(ct));
                        scope.Complete();
                    }

                    public async Task BadRawSqlUpdateAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        await scope.ExecuteWithContextAsync(async db =>
                            await db.Database.ExecuteSqlRawAsync("UPDATE Items SET Id = 1;", ct));
                        scope.Complete();
                    }

                    public async Task BadInterpolatedSqlDeleteAsync(int id, CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        await scope.ExecuteWithContextAsync(async db =>
                            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM Items WHERE Id = {id};", ct));
                        scope.Complete();
                    }

                    public async Task BadEnsureCalledAfterSelectAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        await scope.ExecuteWithContextAsync(async db =>
                        {
                            _ = await db.Items.FirstOrDefaultAsync(ct);
                            await db.EnsureSqliteWriteLockAsync(ct);
                            await db.SaveChangesAsync(ct);
                            return true;
                        });
                        scope.Complete();
                    }

                    public async Task BadHelperMethodMutationAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        await scope.ExecuteWithContextAsync(async db =>
                        {
                            await PersistItemAsync(db, ct);
                            return true;
                        });
                        scope.Complete();
                    }

                    private static async Task PersistItemAsync(MerchelloDbContext db, CancellationToken ct)
                    {
                        db.Items.Add(new Item { Id = 99 });
                        await db.SaveChangesAsync(ct);
                    }
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(new RequireWriteScopeForEfCoreMutationsAnalyzer(), code);
        var merch041 = diagnostics.Where(d => d.Id == "MERCH041").ToList();
        merch041.Count.ShouldBe(8);
    }

    [Fact]
    public async Task ExistingScopeAnalyzers_StillFlagViolationsInsideExecuteWriteWithContextAsync()
    {
        const string code = SharedStubs + """
            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Data;
                using Merchello.Core.Data.Extensions;
                using Umbraco.Cms.Persistence.EFCore.Scoping;

                public class ExistingRulesRegressionService(IEFCoreScopeProvider<MerchelloDbContext> scopeProvider)
                {
                    public async Task BadMultipleExecuteWriteAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        await scope.ExecuteWriteWithContextAsync(async db => { await db.SaveChangesAsync(ct); return 1; }, ct);
                        await scope.ExecuteWriteWithContextAsync(async db => { await db.SaveChangesAsync(ct); return 2; }, ct);
                        scope.Complete();
                    }

                    public async Task BadBeginTransactionInsideWriteScopeAsync(CancellationToken ct)
                    {
                        using var scope = scopeProvider.CreateScope();
                        await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            await db.Database.BeginTransactionAsync(ct);
                            return true;
                        }, ct);
                        scope.Complete();
                    }
                }
            }
            """;

        var merch028 = (await RunAnalyzerAsync(new NoMultipleExecuteWithContextOnSameScopeAnalyzer(), code))
            .Where(d => d.Id == "MERCH028").ToList();
        merch028.Count.ShouldBe(1);

        var merch004 = (await RunAnalyzerAsync(new NoBeginTransactionInsideEfCoreScopeAnalyzer(), code))
            .Where(d => d.Id == "MERCH004").ToList();
        merch004.Count.ShouldBe(1);
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(
        DiagnosticAnalyzer analyzer,
        string sourceCode)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode, path: "SampleWriteScopeService.cs");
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
