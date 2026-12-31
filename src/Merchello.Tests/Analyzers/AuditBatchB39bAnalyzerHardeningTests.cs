using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

/// <summary>
/// Regression tests for Sub-Batch B39b (S14-03, S14-07):
/// - Hardened MERCH030-MERCH033 bypass closures and .editorconfig severity promotions
/// - Hardened MERCH003, MERCH011, MERCH012, MERCH016, MERCH029 bypass closures
/// - New Roslyn analyzers MERCH034-MERCH040
/// </summary>
public class AuditBatchB39bAnalyzerHardeningTests
{
    private static readonly MetadataReference[] BaseReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Queryable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.Linq.Expressions.Expression).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(ExecutionContext).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Uri).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.Net.Http.HttpClient).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.Net.DecompressionMethods).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Parallel).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Collections").Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location)
    ];

    internal static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(
        DiagnosticAnalyzer analyzer,
        string sourceCode,
        string filePath = "Sample.cs")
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

    [Fact]
    public void S14_03_EditorConfig_PromotesCriticalAnalyzersAndNewRulesToError()
    {
        var repoRoot = FindRepoRoot();
        var editorConfigPath = Path.Combine(repoRoot, "src", ".editorconfig");
        File.Exists(editorConfigPath).ShouldBeTrue($"Expected {editorConfigPath} to exist");

        var content = File.ReadAllText(editorConfigPath);
        string[] requiredErrors =
        [
            "MERCH008", "MERCH011", "MERCH012", "MERCH013", "MERCH019", "MERCH020", "MERCH021",
            "MERCH031", "MERCH033", "MERCH034", "MERCH035", "MERCH036", "MERCH037", "MERCH038",
            "MERCH039", "MERCH040", "MERCH041", "MERCH042", "MERCH043", "MERCH044", "MERCH045",
            "MERCH046", "MERCH047", "MERCH048"
        ];

        foreach (var id in requiredErrors)
        {
            content.ShouldContain($"dotnet_diagnostic.{id}.severity = error");
        }
    }

    [Fact]
    public async Task S14_03_Merch030_RequiresStoreScopeBindingInsideScheduledDelegate_NotBeforeSuppressFlow()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Merchello.Core.Settings.Services.Interfaces
            {
                public interface IStoreContext
                {
                    Guid CurrentStoreId { get; }
                    IDisposable BeginScope(Guid storeId);
                }
            }

            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Settings.Services.Interfaces;

                public class SampleDispatcher(IStoreContext storeContext)
                {
                    public void BadBeginScopeBeforeSuppressFlow(Guid storeId)
                    {
                        using var outerScope = storeContext.BeginScope(storeId);
                        using (ExecutionContext.SuppressFlow())
                        {
                            _ = Task.Run(async () =>
                            {
                                await Task.CompletedTask;
                            });
                        }
                    }

                    public void GoodBeginScopeInsideTaskRun(Guid storeId)
                    {
                        using (ExecutionContext.SuppressFlow())
                        {
                            _ = Task.Run(async () =>
                            {
                                using var workerScope = storeContext.BeginScope(storeId);
                                await Task.CompletedTask;
                            });
                        }
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoExecutionContextSuppressFlowWithStoreContextAnalyzer(), code);
        var merch030 = diags.Where(d => d.Id == "MERCH030").ToList();
        merch030.Count.ShouldBe(1);
        merch030[0].GetMessage().ShouldContain("BadBeginScopeBeforeSuppressFlow");
    }

    [Fact]
    public async Task S14_03_Merch031_FlagsDisposedOrUnorderedBeginScope_AndCoversPaymentAndSearchProviders()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;

            namespace Merchello.Core.Settings.Services.Interfaces
            {
                public interface IStoreContext
                {
                    IDisposable BeginScope(Guid storeId);
                }
            }

            namespace Merchello.Core.Accounting.Models { public class Invoice { public Guid? StoreId { get; set; } } }
            namespace Merchello.Core.Payments.Models { public class Payment { public Guid InvoiceId { get; set; } } }

            namespace Merchello.Core.Payments.Providers.Interfaces
            {
                public interface IPaymentProviderManager
                {
                    Task<object?> GetProviderAsync(string alias);
                    Task<object[]> GetEnabledProvidersAsync();
                }
            }

            namespace Merchello.Core.Payments.Services
            {
                using Merchello.Core.Accounting.Models;
                using Merchello.Core.Payments.Models;
                using Merchello.Core.Payments.Providers.Interfaces;
                using Merchello.Core.Settings.Services.Interfaces;

                public class PaymentService(IPaymentProviderManager providerManager, IStoreContext storeContext)
                {
                    public async Task BadDisposedScopeBeforeLookupAsync(Invoice invoice)
                    {
                        using (storeContext.BeginScope(invoice.StoreId ?? Guid.Empty))
                        {
                            await Task.CompletedTask;
                        }

                        _ = await providerManager.GetProviderAsync("stripe");
                    }

                    public async Task BadScopeAfterLookupAsync(Payment payment)
                    {
                        _ = await providerManager.GetEnabledProvidersAsync();
                        using var scope = storeContext.BeginScope(Guid.Empty);
                    }

                    public async Task GoodActiveScopeAroundLookupAsync(Invoice invoice)
                    {
                        using var scope = storeContext.BeginScope(invoice.StoreId ?? Guid.Empty);
                        _ = await providerManager.GetProviderAsync("stripe");
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new RequireStoreScopeOnProviderManagerCallForEntityAnalyzer(), code);
        var merch031 = diags.Where(d => d.Id == "MERCH031").ToList();
        merch031.Count.ShouldBe(2);
        merch031.ShouldContain(d => d.GetMessage().Contains("BadDisposedScopeBeforeLookupAsync"));
        merch031.ShouldContain(d => d.GetMessage().Contains("BadScopeAfterLookupAsync"));
    }

    [Fact]
    public async Task S14_03_Merch032_FlagsOrGuard_LoggedReturnTrue_InvertedGuard_AndAsyncCoalesce()
    {
        const string code = """
            using System.Threading.Tasks;

            namespace Merchello.Core.Settings.Services.Interfaces
            {
                public interface IMerchelloMultiStoreService { Task<bool> CheckAsync(); }
            }

            namespace Merchello.Core.Authorization.Services.Interfaces
            {
                public interface IMerchelloCurrentUserPermissionService
                {
                    bool HasPermission(string perm);
                    Task<bool> HasPermissionAsync(string perm);
                    ValueTask<bool> HasPermissionValueTaskAsync(string perm);
                }
            }

            namespace Merchello.Sample
            {
                using Merchello.Core.Authorization.Services.Interfaces;
                using Merchello.Core.Settings.Services.Interfaces;

                public class SampleAuthChecks(
                    IMerchelloMultiStoreService? multiStoreService,
                    IMerchelloCurrentUserPermissionService? permissionService)
                {
                    public bool BadOrGuard(bool isAdmin)
                    {
                        if (multiStoreService == null || isAdmin)
                        {
                            return true;
                        }

                        return false;
                    }

                    public bool BadLoggedBlock()
                    {
                        if (permissionService is null)
                        {
                            var msg = "missing";
                            _ = msg;
                            return true;
                        }

                        return permissionService.HasPermission("orders.read");
                    }

                    public bool BadInvertedGuard()
                    {
                        if (permissionService is not null)
                        {
                            return permissionService.HasPermission("orders.read");
                        }

                        return true;
                    }

                    public Task<bool> BadAsyncCoalesce() =>
                        permissionService?.HasPermissionAsync("orders.read") ?? Task.FromResult(true);

                    public ValueTask<bool> BadValueTaskCoalesce() =>
                        permissionService?.HasPermissionValueTaskAsync("orders.read") ?? new ValueTask<bool>(true);

                    public bool GoodFailClosed(bool isAdmin)
                    {
                        if (isAdmin) return true;
                        if (multiStoreService == null) return false;
                        return permissionService?.HasPermission("orders.read") ?? false;
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoFailOpenNullServiceAuthorizationAnalyzer(), code);
        var merch032 = diags.Where(d => d.Id == "MERCH032").ToList();
        merch032.Count.ShouldBe(5);
        merch032.ShouldContain(d => d.GetMessage().Contains("BadOrGuard"));
        merch032.ShouldContain(d => d.GetMessage().Contains("BadLoggedBlock"));
        merch032.ShouldContain(d => d.GetMessage().Contains("BadInvertedGuard"));
        merch032.ShouldContain(d => d.GetMessage().Contains("BadAsyncCoalesce"));
        merch032.ShouldContain(d => d.GetMessage().Contains("BadValueTaskCoalesce"));
    }

    [Fact]
    public async Task S14_03_Merch033_TracksLocalIQueryableAndIgnoresStoreIdInDtoProjection()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;

            namespace Merchello.Core.Settings.Services.Interfaces { public interface IStoreContext { Guid CurrentStoreId { get; } } }
            namespace Merchello.Core.Accounting.Models
            {
                public class Invoice { public Guid Id { get; set; } public Guid? StoreId { get; set; } }
                public class InvoiceRowDto { public Guid? StoreId { get; set; } }
            }
            namespace Microsoft.EntityFrameworkCore
            {
                using System.Collections;
                using System.Linq.Expressions;

                public class DbSet<T> : IQueryable<T>
                {
                    private readonly IQueryable<T> _inner = Array.Empty<T>().AsQueryable();
                    public Type ElementType => _inner.ElementType;
                    public Expression Expression => _inner.Expression;
                    public IQueryProvider Provider => _inner.Provider;
                    public IEnumerator<T> GetEnumerator() => _inner.GetEnumerator();
                    IEnumerator IEnumerable.GetEnumerator() => _inner.GetEnumerator();
                }
            }
            namespace Merchello.Core.Data
            {
                using Merchello.Core.Accounting.Models;
                using Microsoft.EntityFrameworkCore;

                public class MerchelloDbContext
                {
                    public DbSet<Invoice> Invoices { get; } = new();
                }
            }
            namespace Merchello.Core.Shared.Extensions
            {
                using Merchello.Core.Settings.Services.Interfaces;
                public static class StoreScopeExtensions
                {
                    public static IQueryable<T> ApplyStoreScope<T>(this IQueryable<T> query, IStoreContext ctx, Func<T, Guid?> selector) => query;
                    public static Task<List<T>> ToListAsync<T>(this IQueryable<T> query) => Task.FromResult(query.ToList());
                }
            }

            namespace Merchello.Core.Accounting.Services
            {
                using Merchello.Core.Accounting.Models;
                using Merchello.Core.Data;
                using Merchello.Core.Settings.Services.Interfaces;
                using Merchello.Core.Shared.Extensions;

                public class SampleQueryService(MerchelloDbContext db, IStoreContext storeContext)
                {
                    public async Task<List<InvoiceRowDto>> QueryUnscopedLocalWithProjectionAsync()
                    {
                        var query = db.Invoices;
                        return await query.Select(x => new InvoiceRowDto { StoreId = x.StoreId }).ToListAsync();
                    }

                    public async Task<List<Invoice>> QueryScopedLocalAsync()
                    {
                        var query = db.Invoices.ApplyStoreScope(storeContext, x => x.StoreId);
                        return await query.ToListAsync();
                    }

                    public async Task<List<Invoice>> QueryExplicitStoreFilterAsync(Guid storeId)
                    {
                        var query = db.Invoices.Where(x => x.StoreId == storeId);
                        return await query.ToListAsync();
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new RequireStoreIdQueryFilterOrScopeAnalyzer(), code);
        var merch033 = diags.Where(d => d.Id == "MERCH033").ToList();
        merch033.Count.ShouldBe(1);
        merch033[0].GetMessage().ShouldContain("QueryUnscopedLocalWithProjectionAsync");
    }

    [Fact]
    public async Task S14_07_Merch029_FlagsAwaitAfterCompleteInsideIfBranchWithEarlyReturn()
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

            public class SampleBranchScopeService(IEFCoreScopeProvider<FakeDbContext> scopeProvider)
            {
                public async Task BadAwaitInIfBranchWithReturnAsync(bool ok)
                {
                    using var scope = scopeProvider.CreateScope();
                    await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return 1; });
                    if (ok)
                    {
                        scope.Complete();
                        await Task.Delay(1);
                        return;
                    }
                }

                public async Task GoodCompleteThenImmediateReturnAsync(bool ok)
                {
                    using var scope = scopeProvider.CreateScope();
                    await scope.ExecuteWithContextAsync(async db => { await Task.CompletedTask; return 1; });
                    if (ok)
                    {
                        scope.Complete();
                        return;
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoAwaitAfterEfCoreScopeCompleteAnalyzer(), code);
        var merch029 = diags.Where(d => d.Id == "MERCH029").ToList();
        merch029.Count.ShouldBe(1);
    }

    [Fact]
    public async Task S14_07_Merch016_FlagsExchangeRateQuoteRateInBasketCalculationService()
    {
        const string code = """
            namespace Merchello.Core.ExchangeRates.Models
            {
                public class ExchangeRateQuote { public decimal Rate { get; set; } }
            }

            namespace Merchello.Core.Checkout.Services
            {
                using Merchello.Core.ExchangeRates.Models;

                public class BasketCalculationService
                {
                    public decimal BadMultiplyByQuoteRate(decimal storeAmount, ExchangeRateQuote pricingQuote)
                        => storeAmount * pricingQuote.Rate;

                    public decimal GoodDivideByQuoteRate(decimal storeAmount, ExchangeRateQuote pricingQuote)
                        => storeAmount / pricingQuote.Rate;
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new MultiCurrencyDirectionGuardAnalyzer(), code);
        var merch016 = diags.Where(d => d.Id == "MERCH016").ToList();
        merch016.Count.ShouldBe(1);
    }

    [Fact]
    public async Task S14_07_Merch012_FlagsHardcodedShippingTaxUsingAssignmentTargetNameInBasketCalculationService()
    {
        const string code = """
            namespace Merchello.Core.Checkout.Services
            {
                public class BasketCalculationService
                {
                    public decimal BadHardcodedShippingTax(decimal shippingCost)
                    {
                        var shippingTax = shippingCost * 0.20m;
                        return shippingTax;
                    }

                    public decimal GoodWithSourceOfTruth(decimal shippingCost)
                    {
                        var cfg = GetShippingTaxConfigurationAsync();
                        var shippingTax = shippingCost * 0.20m;
                        return shippingTax + cfg;
                    }

                    private static decimal GetShippingTaxConfigurationAsync() => 0m;
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new ShippingTaxSingleSourceOfTruthAnalyzer(), code);
        var merch012 = diags.Where(d => d.Id == "MERCH012").ToList();
        merch012.Count.ShouldBe(1);
        merch012[0].GetMessage().ShouldContain("BadHardcodedShippingTax");
    }

    [Fact]
    public async Task S14_07_Merch011_FlagsTryGetValueConvertAndDirectCast_AllowsUnwrapped()
    {
        const string code = """
            using System;
            using System.Collections.Generic;

            namespace Merchello.Core.Shared.Extensions
            {
                public static class SampleExt
                {
                    public static object? UnwrapJsonElement(this object? value) => value;
                }
            }

            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Shared.Extensions;

                public class SampleExtendedDataReader
                {
                    public decimal BadTryGetValueConvert(Dictionary<string, object> extendedData)
                    {
                        if (extendedData.TryGetValue("amount", out var raw))
                        {
                            return Convert.ToDecimal(raw);
                        }
                        return 0m;
                    }

                    public int BadDirectCast(Dictionary<string, object> extendedData)
                    {
                        return (int)extendedData["count"];
                    }

                    public decimal GoodUnwrapped(Dictionary<string, object> extendedData)
                    {
                        if (extendedData.TryGetValue("amount", out var raw))
                        {
                            return Convert.ToDecimal(raw.UnwrapJsonElement());
                        }
                        return 0m;
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new RequireUnwrapJsonElementAnalyzer(), code);
        var merch011 = diags.Where(d => d.Id == "MERCH011").ToList();
        merch011.Count.ShouldBe(2);
    }

    [Fact]
    public async Task S14_07_Merch003_FlagsP2ToP5EntitiesOutsideFactories()
    {
        const string code = """
            namespace Merchello.Core.GiftCards.Models { public class GiftCard { } }
            namespace Merchello.Core.DraftOrders.Models { public class DraftOrder { } }
            namespace Merchello.Core.Markets.Models { public class PriceList { } }

            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.DraftOrders.Models;
                using Merchello.Core.GiftCards.Models;
                using Merchello.Core.Markets.Models;

                public class BadService
                {
                    public GiftCard MakeGiftCard() => new GiftCard();
                    public DraftOrder MakeDraft() => new DraftOrder();
                    public PriceList MakePriceList() => new PriceList();
                }
            }

            namespace Merchello.Core.GiftCards.Factories
            {
                using Merchello.Core.GiftCards.Models;
                public class GiftCardFactory { public GiftCard Create() => new GiftCard(); }
            }
            """;

        var diags = await RunAnalyzerAsync(new EntityCreationViaFactoryAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH003").ShouldBe(3);
    }

    [Fact]
    public async Task S14_07_Merch034_FlagsAsyncMethodReturningStoreScopeLease()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;

            namespace Merchello.Core.Settings.Services.Interfaces
            {
                public interface IStoreContext
                {
                    IDisposable BeginScope(Guid storeId);
                }
            }

            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Settings.Services.Interfaces;

                public class SampleScopeHelper(IStoreContext storeContext)
                {
                    public async Task<IDisposable> BadAsyncBeginScopeAsync(Guid storeId)
                    {
                        await Task.CompletedTask;
                        return storeContext.BeginScope(storeId);
                    }

                    public IDisposable GoodSyncBeginScope(Guid storeId)
                        => storeContext.BeginScope(storeId);

                    public async Task<IDisposable> GoodLocalUsingInAsyncMethodAsync(Guid storeId)
                    {
                        using var scope = storeContext.BeginScope(storeId);
                        await Task.CompletedTask;
                        return new System.IO.MemoryStream();
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoAsyncMethodReturningStoreScopeAnalyzer(), code);
        var merch034 = diags.Where(d => d.Id == "MERCH034").ToList();
        merch034.Count.ShouldBe(1);
        merch034[0].GetMessage().ShouldContain("BadAsyncBeginScopeAsync");
        DiagnosticLines(merch034).ShouldBe([LineOf(code, "return storeContext.BeginScope(storeId);")]);
    }

    [Fact]
    public async Task S14_07_Merch035_FlagsRootRelativeUriAgainstBaseUri()
    {
        const string code = """
            using System;

            namespace Merchello.Core.Sample.Services
            {
                public class SampleLinkBuilder
                {
                    public Uri BadLiteral(Uri websiteUri) => new Uri(websiteUri, "/checkout/recover");
                    public Uri BadInterpolated(Uri websiteUri, string token) => new Uri(websiteUri, $"/draft/{token}");
                    public Uri GoodRelative(Uri websiteUri, string token) => new Uri(websiteUri, $"draft/{token}");
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoRootRelativeUriAgainstBaseUriAnalyzer(), code);
        var merch035 = diags.Where(d => d.Id == "MERCH035").ToList();
        merch035.Count.ShouldBe(2);
        DiagnosticLines(merch035).ShouldBe([LineOf(code, "BadLiteral"), LineOf(code, "BadInterpolated")]);
    }

    [Fact]
    public async Task S14_07_Merch036_FlagsUnboundedCompositeKeyAssignment()
    {
        const string code = """
            using System;

            namespace Merchello.Core.Sample.Services
            {
                public class SamplePayment
                {
                    public string? IdempotencyKey { get; set; }
                    public string? WebhookEventId { get; set; }
                }

                public class SampleKeyBuilder
                {
                    public SamplePayment BadComposite(Guid invoiceId, Guid ruleId, Guid sessionId, string providerAlias, string eventId)
                    {
                        return new SamplePayment
                        {
                            IdempotencyKey = $"pp:{invoiceId}:{ruleId}:{sessionId}",
                            WebhookEventId = $"{providerAlias}:{eventId}"
                        };
                    }

                    public SamplePayment GoodHashed(Guid invoiceId, Guid ruleId, string raw)
                    {
                        return new SamplePayment
                        {
                            IdempotencyKey = HashKey(invoiceId, ruleId),
                            WebhookEventId = $"evt:{invoiceId:N}"
                        };
                    }

                    private static string HashKey(Guid a, Guid b) => $"{a:N}";
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoUnboundedCompositeKeyAssignmentAnalyzer(), code);
        var merch036 = diags.Where(d => d.Id == "MERCH036").ToList();
        merch036.Count.ShouldBe(2);
        DiagnosticLines(merch036).ShouldBe(
        [
            LineOf(code, "IdempotencyKey = $\"pp:"),
            LineOf(code, "WebhookEventId = $\"{providerAlias}")
        ]);
    }

    [Fact]
    public async Task S14_07_Merch037_FlagsDirectAsyncCallUnderSuppressFlow_AllowsTaskRun()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;

            namespace Merchello.Core.Sample.Services
            {
                public class SampleBackgroundHelper
                {
                    public Task BadDirectAsyncCall()
                    {
                        using (ExecutionContext.SuppressFlow())
                        {
                            return DoWorkAsync();
                        }
                    }

                    public Task GoodTaskRunWrapper()
                    {
                        using (ExecutionContext.SuppressFlow())
                        {
                            return Task.Run(() => DoWorkAsync());
                        }
                    }

                    private static Task DoWorkAsync() => Task.CompletedTask;
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoDirectAsyncCallUnderSuppressFlowAnalyzer(), code);
        var merch037 = diags.Where(d => d.Id == "MERCH037").ToList();
        merch037.Count.ShouldBe(1);
        merch037[0].GetMessage().ShouldContain("DoWorkAsync");
        DiagnosticLines(merch037).ShouldBe([LineOf(code, "return DoWorkAsync();")]);
    }

    [Fact]
    public async Task S14_07_Merch038_FlagsTaskWhenAllOverDbTouchingService_AllowsExternalOrIsolated()
    {
        const string code = """
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;

            namespace Merchello.Core.Accounting.Services.Interfaces
            {
                public interface IInvoiceService { Task<int> GetInvoiceAsync(int id); }
            }

            namespace Merchello.Core.External
            {
                public interface ICarrierClient { Task<int> QuoteAsync(int id); }
            }

            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Accounting.Services.Interfaces;
                using Merchello.Core.External;

                public class SampleOrchestrator(IInvoiceService invoiceService, ICarrierClient carrierClient)
                {
                    public Task BadWhenAllDbAsync()
                    {
                        var t1 = invoiceService.GetInvoiceAsync(1);
                        var t2 = invoiceService.GetInvoiceAsync(2);
                        return Task.WhenAll(t1, t2);
                    }

                    public Task BadWhenAllSelectDbAsync(IEnumerable<int> ids)
                        => Task.WhenAll(ids.Select(id => invoiceService.GetInvoiceAsync(id)));

                    public Task GoodWhenAllExternalHttpAsync(IEnumerable<int> ids)
                        => Task.WhenAll(ids.Select(id => carrierClient.QuoteAsync(id)));
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoTaskWhenAllOverDbTouchingServicesAnalyzer(), code);
        var merch038 = diags.Where(d => d.Id == "MERCH038").ToList();
        merch038.Count.ShouldBe(2);
        merch038.ShouldContain(d => d.GetMessage().Contains("BadWhenAllDbAsync"));
        merch038.ShouldContain(d => d.GetMessage().Contains("BadWhenAllSelectDbAsync"));
        DiagnosticLines(merch038).ShouldBe(
        [
            LineOf(code, "return Task.WhenAll(t1, t2);"),
            LineOf(code, "=> Task.WhenAll(ids.Select(id => invoiceService.GetInvoiceAsync(id)));")
        ]);
    }

    [Fact]
    public async Task S14_07_Merch039_FlagsBareNewHttpClient_AllowsConfiguredHandler()
    {
        const string code = """
            using System;
            using System.Net.Http;

            namespace Merchello.Core.Sample.Services
            {
                public class SampleHttpConsumer
                {
                    public HttpClient BadBare() => new HttpClient();
                    public HttpClient BadDefaultHandler() => new HttpClient(new HttpClientHandler());
                    public HttpClient BadBareSocketsHandler() => new HttpClient(new SocketsHttpHandler());
                    public HttpClient BadUnderHardenedSocketsHandler()
                        => new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
                    public HttpClient GoodPooledSocketsHandler()
                        => new HttpClient(new SocketsHttpHandler
                        {
                            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                            UseProxy = false,
                            AllowAutoRedirect = false
                        });
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoDirectHttpClientWithoutSafeHandlerAnalyzer(), code);
        var merch039 = diags.Where(d => d.Id == "MERCH039").ToList();
        merch039.Count.ShouldBe(4);
        merch039.ShouldContain(d => d.GetMessage().Contains("SampleHttpConsumer.BadBare'"));
        merch039.ShouldContain(d => d.GetMessage().Contains("BadDefaultHandler"));
        merch039.ShouldContain(d => d.GetMessage().Contains("BadBareSocketsHandler"));
        merch039.ShouldContain(d => d.GetMessage().Contains("BadUnderHardenedSocketsHandler"));
        DiagnosticLines(merch039).ShouldBe(
        [
            LineOf(code, "BadBare()"),
            LineOf(code, "BadDefaultHandler()"),
            LineOf(code, "BadBareSocketsHandler()"),
            LineOf(code, "=> new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });")
        ]);
    }

    [Fact]
    public async Task S14_07_Merch040_FlagsIsMultiStoreActiveConditionalGate_AllowsPropagation()
    {
        const string code = """
            using System;

            namespace Merchello.Core.Settings.Services.Interfaces
            {
                public interface IStoreContext
                {
                    bool IsMultiStoreActive { get; }
                    IDisposable BeginScope(Guid storeId, string? key, bool isDefault, bool isMultiStoreActive);
                }
            }

            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Settings.Services.Interfaces;

                public class SampleProcessor(IStoreContext storeContext)
                {
                    public bool BadGate()
                    {
                        if (!storeContext.IsMultiStoreActive)
                        {
                            return true;
                        }

                        return false;
                    }

                    public bool BadPatternGate()
                    {
                        if (storeContext is { IsMultiStoreActive: false })
                        {
                            return true;
                        }

                        return false;
                    }

                    public IDisposable GoodPropagation(Guid storeId)
                    {
                        var active = storeContext.IsMultiStoreActive;
                        return storeContext.BeginScope(storeId, "uk", false, active);
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoIsMultiStoreActiveSecurityGateAnalyzer(), code);
        var merch040 = diags.Where(d => d.Id == "MERCH040").ToList();
        merch040.Count.ShouldBe(2);
        merch040.ShouldContain(d => d.GetMessage().Contains("BadGate"));
        merch040.ShouldContain(d => d.GetMessage().Contains("BadPatternGate"));
        DiagnosticLines(merch040).ShouldBe(
        [
            LineOf(code, "if (!storeContext.IsMultiStoreActive)"),
            LineOf(code, "if (storeContext is { IsMultiStoreActive: false })")
        ]);
    }

    [Fact]
    public async Task PostAudit_Merch031_ResolveStoreScopeTargetWithoutBeginDoesNotSuppressDiagnostic()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;

            namespace Merchello.Core.Settings.Services.Interfaces
            {
                public interface IStoreContext
                {
                    IDisposable BeginScope(Guid storeId);
                }
            }

            namespace Merchello.Core.Settings.Extensions
            {
                using Merchello.Core.Settings.Services.Interfaces;
                public static class StoreScopeFilterExtensions
                {
                    public static Task<(Guid, string?, bool)?> ResolveStoreScopeTargetAsync(this IStoreContext? ctx, Guid? id)
                        => Task.FromResult<(Guid, string?, bool)?>(null);
                    public static IDisposable? BeginResolvedStoreScope(this IStoreContext? ctx, (Guid, string?, bool)? target)
                        => null;
                }
            }

            namespace Merchello.Core.Accounting.Models { public class Invoice { public Guid? StoreId { get; set; } } }
            namespace Merchello.Core.Tax.Providers.Interfaces { public interface ITaxProviderManager { Task<object?> GetShippingTaxConfigurationAsync(); } }

            namespace Merchello.Core.Upsells.Services
            {
                using Merchello.Core.Accounting.Models;
                using Merchello.Core.Settings.Extensions;
                using Merchello.Core.Settings.Services.Interfaces;
                using Merchello.Core.Tax.Providers.Interfaces;

                public class PostPurchaseUpsellService(IStoreContext storeContext, ITaxProviderManager taxProviderManager)
                {
                    public async Task BadResolveOnlyAsync(Invoice invoice)
                    {
                        var target = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId);
                        _ = await taxProviderManager.GetShippingTaxConfigurationAsync();
                    }

                    public async Task GoodResolveAndBeginAsync(Invoice invoice)
                    {
                        var target = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId);
                        using var scope = storeContext.BeginResolvedStoreScope(target);
                        _ = await taxProviderManager.GetShippingTaxConfigurationAsync();
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new RequireStoreScopeOnProviderManagerCallForEntityAnalyzer(), code);
        var merch031 = diags.Where(d => d.Id == "MERCH031").ToList();
        merch031.Count.ShouldBe(1);
        merch031[0].GetMessage().ShouldContain("BadResolveOnlyAsync");
    }

    [Fact]
    public async Task PostAudit_Merch036_FlagsLocalVariableIndirectionForUnboundedIdempotencyKey()
    {
        const string code = """
            using System;

            namespace Merchello.Core.Sample.Services
            {
                public class PaymentReq { public string? IdempotencyKey { get; set; } }
                public static class KeyHelper { public static string Normalize(string k) => k; }

                public class SamplePaymentCaller
                {
                    public void BadLocalComposite(Guid a, Guid b, string attempt)
                    {
                        var txRef = $"gc-chk-{a:N}-{b:N}-{attempt}";
                        var req = new PaymentReq { IdempotencyKey = txRef };
                    }

                    public void GoodNormalized(Guid a, Guid b, string attempt)
                    {
                        var txRef = $"gc-chk-{a:N}-{b:N}-{attempt}";
                        var req = new PaymentReq { IdempotencyKey = KeyHelper.Normalize(txRef) };
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoUnboundedCompositeKeyAssignmentAnalyzer(), code);
        var merch036 = diags.Where(d => d.Id == "MERCH036").ToList();
        merch036.Count.ShouldBe(1);
    }

    [Fact]
    public async Task PostAudit_Merch038_FlagsTaskWhenAllOverProviderManagerCalls()
    {
        const string code = """
            using System.Threading.Tasks;

            namespace Merchello.Core.ExchangeRates.Providers.Interfaces
            {
                public interface IExchangeRateProviderManager
                {
                    Task<string> GetActiveProviderAsync();
                }
            }

            namespace Merchello.Core.Sample.Controllers
            {
                using Merchello.Core.ExchangeRates.Providers.Interfaces;

                public class SampleController(IExchangeRateProviderManager manager)
                {
                    public Task<string[]> BadParallelManagerAsync()
                    {
                        return Task.WhenAll(manager.GetActiveProviderAsync(), manager.GetActiveProviderAsync());
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoTaskWhenAllOverDbTouchingServicesAnalyzer(), code);
        var merch038 = diags.Where(d => d.Id == "MERCH038").ToList();
        merch038.Count.ShouldBe(1);
    }

    [Fact]
    public async Task S14_05_Merch031_CoversReviewProviderManagerAndReviewEntities()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;

            namespace Merchello.Core.Settings.Services.Interfaces
            {
                public interface IStoreContext
                {
                    IDisposable BeginScope(Guid storeId);
                }
            }

            namespace Merchello.Core.Reviews.Models
            {
                public class ProductReview { public Guid? StoreId { get; set; } }
                public class ReviewInvitation { public Guid? StoreId { get; set; } }
            }

            namespace Merchello.Core.Reviews.Providers.Interfaces
            {
                public interface IReviewProviderManager
                {
                    Task<object?> GetActiveProviderAsync();
                }
            }

            namespace Merchello.Core.Reviews.Services
            {
                using Merchello.Core.Reviews.Models;
                using Merchello.Core.Reviews.Providers.Interfaces;
                using Merchello.Core.Settings.Services.Interfaces;

                public class ReviewService(IReviewProviderManager reviewProviderManager, IStoreContext storeContext)
                {
                    public async Task BadMissingScopeAsync(ReviewInvitation invitation)
                    {
                        _ = await reviewProviderManager.GetActiveProviderAsync();
                    }

                    public async Task GoodScopedAsync(ProductReview review)
                    {
                        using var scope = storeContext.BeginScope(review.StoreId ?? Guid.Empty);
                        _ = await reviewProviderManager.GetActiveProviderAsync();
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new RequireStoreScopeOnProviderManagerCallForEntityAnalyzer(), code);
        var merch031 = diags.Where(d => d.Id == "MERCH031").ToList();
        merch031.Count.ShouldBe(1);
        merch031[0].GetMessage().ShouldContain("BadMissingScopeAsync");
    }

    [Fact]
    public async Task S14_05_Merch003_FlagsReviewEntitiesOutsideFactory()
    {
        const string code = """
            namespace Merchello.Core.Reviews.Models
            {
                public class ProductReview { }
                public class ReviewInvitation { }
                public class ReviewVote { }
            }

            namespace Merchello.Core.Reviews.Services
            {
                using Merchello.Core.Reviews.Models;

                public class BadReviewService
                {
                    public ProductReview MakeReview() => new ProductReview();
                    public ReviewInvitation MakeInvitation() => new ReviewInvitation();
                    public ReviewVote MakeVote() => new ReviewVote();
                }
            }

            namespace Merchello.Core.Reviews.Factories
            {
                using Merchello.Core.Reviews.Models;

                public class ReviewFactory
                {
                    public ProductReview CreateReview() => new ProductReview();
                    public ReviewInvitation CreateInvitation() => new ReviewInvitation();
                    public ReviewVote CreateVote() => new ReviewVote();
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new EntityCreationViaFactoryAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH003").ShouldBe(3);
    }

    [Fact]
    public async Task S14_05_Merch033_FlagsSecondUnscopedQueryInSameMethodAndCoversFetchPrefix()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;

            namespace Merchello.Core.Settings.Services.Interfaces { public interface IStoreContext { Guid CurrentStoreId { get; } } }
            namespace Merchello.Core.Accounting.Models
            {
                public class Invoice { public Guid Id { get; set; } public Guid? StoreId { get; set; } }
                public class Order { public Guid Id { get; set; } public Guid? StoreId { get; set; } }
            }
            namespace Microsoft.EntityFrameworkCore
            {
                using System.Collections;
                using System.Linq.Expressions;

                public class DbSet<T> : IQueryable<T>
                {
                    private readonly IQueryable<T> _inner = Array.Empty<T>().AsQueryable();
                    public Type ElementType => _inner.ElementType;
                    public Expression Expression => _inner.Expression;
                    public IQueryProvider Provider => _inner.Provider;
                    public IEnumerator<T> GetEnumerator() => _inner.GetEnumerator();
                    IEnumerator IEnumerable.GetEnumerator() => _inner.GetEnumerator();
                }
            }
            namespace Merchello.Core.Data
            {
                using Merchello.Core.Accounting.Models;
                using Microsoft.EntityFrameworkCore;

                public class MerchelloDbContext
                {
                    public DbSet<Invoice> Invoices { get; } = new();
                    public DbSet<Order> Orders { get; } = new();
                }
            }
            namespace Merchello.Core.Shared.Extensions
            {
                using Merchello.Core.Settings.Services.Interfaces;
                public static class StoreScopeExtensions
                {
                    public static IQueryable<T> ApplyStoreScope<T>(this IQueryable<T> query, IStoreContext ctx, Func<T, Guid?> selector) => query;
                    public static Task<List<T>> ToListAsync<T>(this IQueryable<T> query) => Task.FromResult(query.ToList());
                }
            }

            namespace Merchello.Core.Accounting.Services
            {
                using Merchello.Core.Accounting.Models;
                using Merchello.Core.Data;
                using Merchello.Core.Settings.Services.Interfaces;
                using Merchello.Core.Shared.Extensions;

                public class MultiQueryService(MerchelloDbContext db, IStoreContext storeContext)
                {
                    public async Task<(List<Order>, List<Invoice>)> QueryOneScopedOneUnscopedAsync()
                    {
                        var orders = await db.Orders.ApplyStoreScope(storeContext, o => o.StoreId).ToListAsync();
                        var invoices = await db.Invoices.ToListAsync();
                        return (orders, invoices);
                    }

                    public async Task<List<Invoice>> FetchUnscopedAsync()
                    {
                        return await db.Invoices.ToListAsync();
                    }

                    public async Task<(List<Order>, List<Invoice>)> QueryBothScopedViaReassignedLocalAsync()
                    {
                        var ordersQuery = db.Orders.AsQueryable();
                        ordersQuery = ordersQuery.ApplyStoreScope(storeContext, o => o.StoreId);
                        var orders = await ordersQuery.ToListAsync();

                        var invoices = await db.Invoices.ApplyStoreScope(storeContext, i => i.StoreId).ToListAsync();
                        return (orders, invoices);
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new RequireStoreIdQueryFilterOrScopeAnalyzer(), code);
        var merch033 = diags.Where(d => d.Id == "MERCH033").ToList();
        merch033.Count.ShouldBe(2);
        merch033.ShouldContain(d => d.GetMessage().Contains("QueryOneScopedOneUnscopedAsync") && d.GetMessage().Contains("Invoices"));
        merch033.ShouldContain(d => d.GetMessage().Contains("FetchUnscopedAsync") && d.GetMessage().Contains("Invoices"));
    }

    [Fact]
    public async Task S14_05_Merch027_CoversProductReviewsAndNonServiceFiles()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;

            namespace Merchello.Core.Reviews.Models { public class ProductReview { public Guid Id { get; set; } } }
            namespace Microsoft.EntityFrameworkCore
            {
                using System.Collections;
                using System.Linq.Expressions;

                public class DbSet<T> : IQueryable<T>
                {
                    private readonly IQueryable<T> _inner = Array.Empty<T>().AsQueryable();
                    public Type ElementType => _inner.ElementType;
                    public Expression Expression => _inner.Expression;
                    public IQueryProvider Provider => _inner.Provider;
                    public IEnumerator<T> GetEnumerator() => _inner.GetEnumerator();
                    IEnumerator IEnumerable.GetEnumerator() => _inner.GetEnumerator();
                }

                public static class EntityFrameworkQueryableExtensions
                {
                    public static Task<List<T>> ToListAsync<T>(this IQueryable<T> source) => Task.FromResult(source.ToList());
                }
            }
            namespace Merchello.Core.Data
            {
                using Merchello.Core.Reviews.Models;
                using Microsoft.EntityFrameworkCore;

                public class MerchelloDbContext
                {
                    public DbSet<ProductReview> ProductReviews { get; } = new();
                }
            }

            namespace Merchello.Core.HealthChecks.BuiltIn
            {
                using Merchello.Core.Data;
                using Merchello.Core.Reviews.Models;
                using Microsoft.EntityFrameworkCore;

                public class ReviewHealthCheck(MerchelloDbContext db)
                {
                    public async Task<List<ProductReview>> BadHandlerInMemoryPagingAsync(int skip, int take)
                    {
                        var all = await db.ProductReviews.ToListAsync();
                        return all.Skip(skip).Take(take).ToList();
                    }

                    public async Task<List<ProductReview>> GoodSqlPagingAsync(int skip, int take)
                    {
                        return await db.ProductReviews.Skip(skip).Take(take).ToListAsync();
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(
            new NoInMemoryPagingAfterToListAsyncAnalyzer(),
            code,
            filePath: "ReviewHealthCheck.cs");
        var merch027 = diags.Where(d => d.Id == "MERCH027").ToList();
        merch027.Count.ShouldBe(1);
        merch027[0].GetMessage().ShouldContain("BadHandlerInMemoryPagingAsync");
        merch027[0].GetMessage().ShouldContain("ProductReviews");
    }

    private static int LineOf(string code, string marker)
        => PostAuditAnalyzerHardeningTests.LineOf(code, marker);

    private static int[] DiagnosticLines(IEnumerable<Diagnostic> diagnostics)
        => diagnostics.Select(PostAuditAnalyzerHardeningTests.LineOf).OrderBy(line => line).ToArray();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Merchello.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Unable to locate Merchello repository root.");
    }
}
