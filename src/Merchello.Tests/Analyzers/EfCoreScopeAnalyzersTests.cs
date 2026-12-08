using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

/// <summary>
/// Unit tests for EF Core scope architecture analyzers MERCH028 and MERCH029.
/// </summary>
public class EfCoreScopeAnalyzersTests
{
    private static readonly MetadataReference[] BaseReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Collections").Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location)
    ];

    [Fact]
    public async Task Merch028_FlagsMultipleExecuteWithContextAsyncOnSameScope_AndAllowsSingleOrSeparateScopes()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;

            namespace Merchello.Core.Sample.Services;

            public interface IEfCoreScope<out TDbContext> : IDisposable
            {
                Task<T> ExecuteWithContextAsync<T>(Func<TDbContext, Task<T>> action);
                bool Complete();
            }

            public interface IEFCoreScopeProvider<out TDbContext>
            {
                IEfCoreScope<TDbContext> CreateScope();
            }

            public class FakeDbContext { }

            public class SampleScopeService(IEFCoreScopeProvider<FakeDbContext> scopeProvider)
            {
                public async Task BadTwoExecutionsAsync()
                {
                    using var scope = scopeProvider.CreateScope();
                    await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return 1; });
                    await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return 2; });
                    scope.Complete();
                }

                public async Task BadLoopExecutionAsync()
                {
                    using var scope = scopeProvider.CreateScope();
                    for (var i = 0; i < 3; i++)
                    {
                        await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return i; });
                    }
                    scope.Complete();
                }

                public async Task GoodSingleExecutionAsync()
                {
                    using var scope = scopeProvider.CreateScope();
                    await scope.ExecuteWithContextAsync(async db =>
                    {
                        await Task.CompletedTask;
                        return 1;
                    });
                    scope.Complete();
                }

                public async Task GoodSeparateBracedScopesAsync()
                {
                    using (var readScope = scopeProvider.CreateScope())
                    {
                        await readScope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return 1; });
                        readScope.Complete();
                    }

                    using (var writeScope = scopeProvider.CreateScope())
                    {
                        await writeScope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return 2; });
                        writeScope.Complete();
                    }
                }

                public async Task GoodMutuallyExclusiveBranchesAsync(bool flag)
                {
                    using var scope = scopeProvider.CreateScope();
                    if (flag)
                    {
                        await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return 1; });
                    }
                    else
                    {
                        await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return 2; });
                    }
                    scope.Complete();
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(new NoMultipleExecuteWithContextOnSameScopeAnalyzer(), code, "SampleScopeService.cs");
        var merch028 = diagnostics.Where(d => d.Id == "MERCH028").ToList();

        merch028.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Merch029_FlagsAwaitAfterCompleteWhileScopeOpen_AndAllowsBracedScopeDisposalBeforeAwait()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;

            namespace Merchello.Core.Sample.Services;

            public interface IEfCoreScope<out TDbContext> : IDisposable
            {
                Task<T> ExecuteWithContextAsync<T>(Func<TDbContext, Task<T>> action);
                bool Complete();
            }

            public interface IEFCoreScopeProvider<out TDbContext>
            {
                IEfCoreScope<TDbContext> CreateScope();
            }

            public class FakeDbContext { }

            public class SampleScopeLifetimeService(IEFCoreScopeProvider<FakeDbContext> scopeProvider)
            {
                public async Task BadUsingVarHeldAcrossAwaitAsync()
                {
                    using var scope = scopeProvider.CreateScope();
                    await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return true; });
                    scope.Complete();

                    await Task.Delay(1);
                }

                public async Task BadBracedUsingStillAwaitsInsideAsync()
                {
                    using (var scope = scopeProvider.CreateScope())
                    {
                        await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return true; });
                        scope.Complete();
                        await Task.Delay(1);
                    }
                }

                public async Task GoodBracedUsingDisposesBeforeAwaitAsync()
                {
                    using (var scope = scopeProvider.CreateScope())
                    {
                        await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return true; });
                        scope.Complete();
                    }

                    await Task.Delay(1);
                }

                public async Task<bool> GoodUsingVarNoAwaitAfterCompleteAsync()
                {
                    using var scope = scopeProvider.CreateScope();
                    var ok = await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return true; });
                    scope.Complete();
                    return ok;
                }

                public async Task<bool> GoodEarlyReturnAfterCompleteAsync(bool early)
                {
                    using var scope = scopeProvider.CreateScope();
                    var ok = await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return true; });
                    if (early)
                    {
                        scope.Complete();
                        return false;
                    }

                    scope.Complete();
                    return ok;
                }
            }
            """;

        var diagnostics = await RunAnalyzerAsync(new NoAwaitAfterEfCoreScopeCompleteAnalyzer(), code, "SampleScopeLifetimeService.cs");
        var merch029 = diagnostics.Where(d => d.Id == "MERCH029").ToList();

        merch029.Count.ShouldBe(2);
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
