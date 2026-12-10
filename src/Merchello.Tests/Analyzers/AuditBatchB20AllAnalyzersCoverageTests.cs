using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

/// <summary>
/// Comprehensive Roslyn analyzer test coverage for MERCH001-MERCH016, MERCH018-MERCH023,
/// S14-04 bypass regressions (MERCH018, MERCH020, MERCH024, MERCH026, MERCH028, MERCH029),
/// and new rules MERCH030-MERCH033.
/// </summary>
public class AuditBatchB20AllAnalyzersCoverageTests
{
    private static readonly MetadataReference[] BaseReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Queryable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.Linq.Expressions.Expression).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(ExecutionContext).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Collections").Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location)
    ];

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(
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
    public async Task Merch001_NoDbContextInControllers_FlagsControllerDbContext_AllowsService()
    {
        const string code = """
            namespace Microsoft.EntityFrameworkCore { public class DbContext { } }
            namespace Microsoft.AspNetCore.Mvc { public class ControllerBase { } }
            namespace Merchello.Sample
            {
                using Microsoft.EntityFrameworkCore;
                using Microsoft.AspNetCore.Mvc;
                public class MyDbContext : DbContext { }
                public class BadOrdersController(MyDbContext db) : ControllerBase { private readonly MyDbContext _db = db; }
                public class GoodOrdersService(MyDbContext db) { private readonly MyDbContext _db = db; }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoDbContextInControllersAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH001").ShouldBeGreaterThanOrEqualTo(1);
        diags.Where(d => d.Id == "MERCH001").ShouldAllBe(d => d.GetMessage().Contains("BadOrdersController"));
    }

    [Fact]
    public async Task Merch002_NoEfCoreCallsInControllers_FlagsEfCallInController_AllowsService()
    {
        const string code = """
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            namespace Microsoft.EntityFrameworkCore
            {
                public class DbContext { }
                public static class EntityFrameworkQueryableExtensions
                {
                    public static Task<List<T>> ToListAsync<T>(this IQueryable<T> source) => Task.FromResult(new List<T>());
                }
            }
            namespace Microsoft.AspNetCore.Mvc { public class ControllerBase { } }
            namespace Merchello.Sample
            {
                using Microsoft.EntityFrameworkCore;
                using Microsoft.AspNetCore.Mvc;
                public class BadController : ControllerBase
                {
                    public Task<List<int>> Get(IQueryable<int> q) => q.ToListAsync();
                }
                public class GoodService
                {
                    public Task<List<int>> Get(IQueryable<int> q) => q.ToListAsync();
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoEfCoreCallsInControllersAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH002").ShouldBe(1);
    }

    [Fact]
    public async Task Merch003_EntityCreationViaFactory_FlagsNewInService_AllowsFactory()
    {
        const string code = """
            namespace Merchello.Core.Accounting.Models { public class Invoice { } }
            namespace Merchello.Core.Accounting.Services
            {
                using Merchello.Core.Accounting.Models;
                public class BadService { public Invoice Make() => new Invoice(); }
            }
            namespace Merchello.Core.Accounting.Factories
            {
                using Merchello.Core.Accounting.Models;
                public class InvoiceFactory { public Invoice Make() => new Invoice(); }
            }
            """;

        var diags = await RunAnalyzerAsync(new EntityCreationViaFactoryAnalyzer(), code, "src/Services/BadService.cs");
        diags.Count(d => d.Id == "MERCH003").ShouldBe(1);
    }

    [Fact]
    public async Task Merch004_NoBeginTransactionInsideScope_FlagsInsideExecuteWithContextAsync()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;
            namespace Merchello.Core.Sample.Services;
            public class FakeDb { public Task BeginTransactionAsync() => Task.CompletedTask; }
            public interface IScope { Task<T> ExecuteWithContextAsync<T>(Func<FakeDb, Task<T>> fn); }
            public class SampleService(IScope scope)
            {
                public Task BadAsync() => scope.ExecuteWithContextAsync(async db => { await db.BeginTransactionAsync(); return true; });
                public Task GoodAsync(FakeDb db) => db.BeginTransactionAsync();
            }
            """;

        var diags = await RunAnalyzerAsync(new NoBeginTransactionInsideEfCoreScopeAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH004").ShouldBe(1);
    }

    [Fact]
    public async Task Merch005_ConstructorInjectionOnly_FlagsPublicSettableServiceProperty()
    {
        const string code = """
            namespace Merchello.Core.Sample.Services
            {
                public interface IDep { }
                public class BadService
                {
                    public IDep? Dependency { get; set; }
                    public string? Name { get; set; }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new ConstructorInjectionOnlyAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH005").ShouldBe(1);
    }

    [Fact]
    public async Task Merch006_NoAutoMapper_FlagsAutoMapperUsage()
    {
        const string code = """
            namespace AutoMapper { public class Mapper { } }
            namespace Merchello.Sample
            {
                using AutoMapper;
                public class BadMapper { public object Build() => new Mapper(); }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoAutoMapperAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH006").ShouldBeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Merch007_CrudResultForMutations_FlagsMutationWithoutCrudResult()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;
            namespace Merchello.Core.Shared.Models { public class CrudResult<T> { } }
            namespace Merchello.Core.Orders.Services
            {
                using Merchello.Core.Shared.Models;
                public class OrderService
                {
                    public Task<bool> CreateOrderAsync(CancellationToken ct = default) => Task.FromResult(true);
                    public Task<CrudResult<bool>> UpdateOrderAsync(CancellationToken ct = default) => Task.FromResult(new CrudResult<bool>());
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new CrudResultForMutationsAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH007").ShouldBe(1);
    }

    [Fact]
    public async Task Merch008_CancellationTokenOnAsyncServiceMethods_FlagsMissingToken()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;
            namespace Merchello.Core.Orders.Services
            {
                public class OrderService
                {
                    public Task<int> BadAsync() => Task.FromResult(1);
                    public Task<int> GoodAsync(CancellationToken ct = default) => Task.FromResult(1);
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new CancellationTokenOnAsyncServiceMethodsAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH008").ShouldBe(1);
    }

    [Fact]
    public async Task Merch009_RoroParameterModel_FlagsFourPlusScalarParameters()
    {
        const string code = """
            using System;
            namespace Merchello.Core.Orders.Services
            {
                public class OrderRequest { }
                public class OrderService
                {
                    public void Bad(Guid id, string a, int b, bool c) { }
                    public void Good(OrderRequest request) { }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new RoroParameterModelAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH009").ShouldBe(1);
    }

    [Fact]
    public async Task Merch010_NoQueryableMinMaxProjection_FlagsMinMaxInsideQueryableSelect()
    {
        const string code = """
            using System.Collections.Generic;
            using System.Linq;
            namespace Merchello.Core.Products.Services
            {
                public class Root { public List<decimal> Prices { get; set; } = []; }
                public class ProductService
                {
                    public IQueryable<decimal> Bad(IQueryable<Root> q) => q.Select(r => r.Prices.Min());
                    public IEnumerable<decimal> Good(IEnumerable<Root> items) => items.Select(r => r.Prices.Min());
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoQueryableMinMaxProjectionAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH010").ShouldBe(1);
    }

    [Fact]
    public async Task Merch011_RequireUnwrapJsonElement_FlagsDirectConvertOnDictionaryObject()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            namespace Merchello.Core.Shared.Extensions
            {
                public static class JsonExtensions { public static object? UnwrapJsonElement(this object? o) => o; }
            }
            namespace Merchello.Core.Sample
            {
                using Merchello.Core.Shared.Extensions;
                public class Reader
                {
                    public decimal Bad(Dictionary<string, object> dict) => Convert.ToDecimal(dict["a"]);
                    public decimal Good(Dictionary<string, object> dict) => Convert.ToDecimal(dict["a"].UnwrapJsonElement());
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new RequireUnwrapJsonElementAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH011").ShouldBe(1);
    }

    [Fact]
    public async Task Merch012_ShippingTaxSingleSourceOfTruth_FlagsHardcodedShippingTaxFormula()
    {
        const string code = """
            namespace Merchello.Core.Checkout.Services
            {
                public class CheckoutService
                {
                    public decimal Bad(decimal shippingTaxBase) => shippingTaxBase * 0.20m;
                    public decimal Good(decimal shippingTaxBase)
                    {
                        _ = CalculateProportionalShippingTax();
                        return shippingTaxBase * 0.20m;
                    }
                    private decimal CalculateProportionalShippingTax() => 0m;
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new ShippingTaxSingleSourceOfTruthAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH012").ShouldBe(1);
    }

    [Fact]
    public async Task Merch013_OnePublicTypePerFile_FlagsMultiplePublicTypesInModelsFolder()
    {
        const string code = """
            namespace Merchello.Core.Sample.Models;
            public class FirstModel { }
            public class SecondModel { }
            """;

        var badDiags = await RunAnalyzerAsync(new OnePublicTypePerFileAnalyzer(), code, "src/Models/FirstModel.cs");
        badDiags.Count(d => d.Id == "MERCH013").ShouldBe(1);

        var goodCode = "namespace Merchello.Core.Sample.Models; public class OnlyModel { }";
        var goodDiags = await RunAnalyzerAsync(new OnePublicTypePerFileAnalyzer(), goodCode, "src/Models/OnlyModel.cs");
        goodDiags.Count(d => d.Id == "MERCH013").ShouldBe(0);
    }

    [Fact]
    public async Task Merch014_NoBusinessLogicInControllers_FlagsLinqSumInController()
    {
        const string code = """
            using System.Collections.Generic;
            using System.Linq;
            namespace Microsoft.AspNetCore.Mvc { public class ControllerBase { } }
            namespace Merchello.Controllers
            {
                using Microsoft.AspNetCore.Mvc;
                public class OrdersApiController : ControllerBase
                {
                    public decimal Bad(List<decimal> amounts) => amounts.Sum();
                }
                public class OrdersService
                {
                    public decimal Good(List<decimal> amounts) => amounts.Sum();
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoBusinessLogicInControllersAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH014").ShouldBe(1);
    }

    [Fact]
    public async Task Merch015_CentralizedCalculationSourceOfTruth_FlagsStockMinusReservedInController()
    {
        const string code = """
            namespace Microsoft.AspNetCore.Mvc { public class ControllerBase { } }
            namespace Merchello.Controllers
            {
                using Microsoft.AspNetCore.Mvc;
                public class Pw { public int Stock { get; set; } public int ReservedStock { get; set; } }
                public class ProductsApiController : ControllerBase
                {
                    public int Bad(Pw pw) => pw.Stock - pw.ReservedStock;
                }
                public class ProductService
                {
                    public int Good(Pw pw) => pw.Stock - pw.ReservedStock;
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new CentralizedCalculationSourceOfTruthAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH015").ShouldBe(1);
    }

    [Fact]
    public async Task Merch016_MultiCurrencyDirectionGuard_FlagsWrongDirection_AllowsInStoreCurrencyBackCalc()
    {
        const string code = """
            namespace Merchello.Core.Accounting.Services
            {
                public class Inv { public decimal TotalInStoreCurrency { get; set; } }
                public class InvoiceService
                {
                    public decimal Bad(decimal amount, decimal pricingExchangeRate) => amount * pricingExchangeRate;
                    public decimal Good(decimal amount, decimal pricingExchangeRate) => amount / pricingExchangeRate;
                    public void GoodBackCalc(Inv inv, decimal amount, decimal pricingExchangeRate)
                    {
                        inv.TotalInStoreCurrency = amount * pricingExchangeRate;
                    }
                }
                public class StorefrontContextService
                {
                    public decimal BadDisplay(decimal amount, decimal exchangeRate) => amount / exchangeRate;
                    public decimal GoodDisplay(decimal amount, decimal exchangeRate) => amount * exchangeRate;
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new MultiCurrencyDirectionGuardAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH016").ShouldBe(2);
    }

    [Fact]
    public async Task Merch018_S14_04_FlagsIncrementDecrementSetPropertyAndNamespaceSpoofing()
    {
        const string code = """
            using System;
            using System.Linq.Expressions;
            namespace Merchello.Core.Products.Models
            {
                public class ProductWarehouse { public int Stock { get; set; } public int ReservedStock { get; set; } }
            }
            namespace Fake.OtherNamespace
            {
                using Merchello.Core.Products.Models;
                public class SetPropertyCalls<T>
                {
                    public SetPropertyCalls<T> SetProperty<TProp>(Expression<Func<T, TProp>> selector, TProp value) => this;
                }
                // Spoofed InventoryService name outside Merchello.Core MUST still be flagged!
                public class InventoryService
                {
                    public void BadMutations(ProductWarehouse pw, SetPropertyCalls<ProductWarehouse> setter)
                    {
                        pw.Stock = 10;
                        pw.ReservedStock -= 1;
                        pw.Stock++;
                        pw.ReservedStock--;
                        setter.SetProperty(x => x.Stock, 5);
                    }
                }
            }
            namespace Merchello.Core.Products.Services
            {
                using Merchello.Core.Products.Models;
                public class InventoryService
                {
                    public void GoodMutation(ProductWarehouse pw)
                    {
                        pw.Stock--;
                        pw.ReservedStock++;
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoDirectInventoryMutationAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH018").ShouldBe(5);
    }

    [Fact]
    public async Task Merch019_DigitalProductExtendedDataOnly_FlagsDigitalPropertyOnProductRoot()
    {
        const string code = """
            namespace Merchello.Core.Products.Models
            {
                public class ProductRoot
                {
                    public string? DigitalBucketName { get; set; }
                    public string? Title { get; set; }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new DigitalProductExtendedDataOnlyAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH019").ShouldBe(1);
    }

    [Fact]
    public async Task Merch020_S14_04_FlagsOmittedPriorityAndExpandedCategories_ExemptsGiftCardFulfilment()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            namespace Merchello.Core.Notifications
            {
                [AttributeUsage(AttributeTargets.Class)]
                public sealed class NotificationHandlerPriorityAttribute(int priority) : Attribute { public int Priority { get; } = priority; }
                public interface INotificationAsyncHandler<in T> { Task HandleAsync(T n, CancellationToken ct); }
                public class OrderCreatedNotification { }
            }
            namespace Merchello.Core.Handlers
            {
                using Merchello.Core.Notifications;
                // Omitted attribute defaults to 1000 -> flagged for Search (expects 2150)
                public class SearchIndexNotificationHandler : INotificationAsyncHandler<OrderCreatedNotification>
                {
                    public Task HandleAsync(OrderCreatedNotification n, CancellationToken ct) => Task.CompletedTask;
                }
                // Wrong priority for Automate (expects 2250-2300)
                [NotificationHandlerPriority(1000)]
                public class MerchelloAutomateBridgeHandler : INotificationAsyncHandler<OrderCreatedNotification>
                {
                    public Task HandleAsync(OrderCreatedNotification n, CancellationToken ct) => Task.CompletedTask;
                }
                // Valid AutoAddUpsell (2300) and GiftCardPurchaseFulfilment (1550)
                [NotificationHandlerPriority(2300)]
                public class AutoAddUpsellHandler : INotificationAsyncHandler<OrderCreatedNotification>
                {
                    public Task HandleAsync(OrderCreatedNotification n, CancellationToken ct) => Task.CompletedTask;
                }
                [NotificationHandlerPriority(1550)]
                public class GiftCardPurchaseFulfilmentHandler : INotificationAsyncHandler<OrderCreatedNotification>
                {
                    public Task HandleAsync(OrderCreatedNotification n, CancellationToken ct) => Task.CompletedTask;
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NotificationHandlerPriorityRangeAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH020").ShouldBe(2);
    }

    [Fact]
    public async Task Merch021_TaxGroupIdPreservation_FlagsMissingTaxGroupIdInLineItemFactory()
    {
        const string code = """
            using System;
            namespace Merchello.Core.Accounting.Factories
            {
                public class LineItem { public Guid? TaxGroupId { get; set; } }
                public class LineItemFactory
                {
                    public LineItem CreateFromProduct() => new LineItem();
                    public LineItem CreateForOrder(Guid? tg) => new LineItem { TaxGroupId = tg };
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new TaxGroupIdPreservationAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH021").ShouldBe(1);
    }

    [Fact]
    public async Task Merch022_NoFixedCostOnDynamicShippingProvider_FlagsFixedCostOnFedEx()
    {
        const string code = """
            namespace Merchello.Core.Shipping.Models
            {
                public class ShippingOption { public string ProviderKey { get; set; } = ""; public decimal? FixedCost { get; set; } }
                public class Builder
                {
                    public ShippingOption Bad() => new ShippingOption { ProviderKey = "fedex", FixedCost = 10m };
                    public ShippingOption Good() => new ShippingOption { ProviderKey = "flat-rate", FixedCost = 10m };
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoFixedCostOnDynamicShippingProviderAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH022").ShouldBe(1);
    }

    [Fact]
    public async Task Merch023_ShippingSelectionKeyContract_FlagsMalformedKey_AllowsValidKeys()
    {
        const string code = """
            namespace Merchello.Core.Shipping
            {
                public class Keys
                {
                    public const string Bad = "dyn:fedex";
                    public const string GoodDynamic = "dyn:fedex:PRIORITY_OVERNIGHT";
                    public const string GoodFlat = "so:12345678-1234-1234-1234-1234567890ab";
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new ShippingSelectionKeyContractAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH023").ShouldBe(1);
    }

    [Fact]
    public async Task Merch024_S14_04_FlagsSyncExecuteWithContextInventoryMutation()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;
            namespace Merchello.Core.Sample.Services;
            public interface IInventoryService { Task ReserveStockAsync(Guid p, Guid w, int q); }
            public interface IEfCoreScope { T ExecuteWithContext<T>(Func<object, T> fn); }
            public class BadSyncScopeService(IInventoryService inventory, IEfCoreScope scope)
            {
                public void Bad() => scope.ExecuteWithContext(db => { inventory.ReserveStockAsync(Guid.NewGuid(), Guid.NewGuid(), 1).Wait(); return true; });
            }
            """;

        var diags = await RunAnalyzerAsync(new NoNestedInventoryMutationInScopeAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH024").ShouldBe(1);
    }

    [Fact]
    public async Task Merch026_S14_04_FlagsNonAsyncTaskReturningMethodCallingSyncStoreSettings()
    {
        const string code = """
            using System.Threading.Tasks;
            namespace Merchello.Core.Sample.Services;
            public interface IMerchelloStoreSettingsService { object GetRuntimeSettings(); }
            public class TaskReturningCaller(IMerchelloStoreSettingsService settings)
            {
                public Task<object> BadNonAsyncTask() => Task.FromResult(settings.GetRuntimeSettings());
                public object GoodSync() => settings.GetRuntimeSettings();
            }
            """;

        var diags = await RunAnalyzerAsync(new NoSyncStoreSettingsInAsyncContextAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH026").ShouldBe(1);
    }

    [Fact]
    public async Task Merch028_S14_04_FlagsLambdaInsideLoop_AndAllowsEarlyReturnMutualExclusion()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;
            namespace Merchello.Core.Sample.Services;
            public interface IEfCoreScope<out TDb> : IDisposable { Task<T> ExecuteWithContextAsync<T>(Func<TDb, Task<T>> fn); bool Complete(); }
            public interface IEFCoreScopeProvider<out TDb> { IEfCoreScope<TDb> CreateScope(); }
            public class FakeDb { }
            public class ScopeCases(IEFCoreScopeProvider<FakeDb> provider)
            {
                public async Task BadLambdaInLoopAsync()
                {
                    using var scope = provider.CreateScope();
                    for (var i = 0; i < 2; i++)
                    {
                        Func<Task<int>> fn = () => scope.ExecuteWithContextAsync(db => Task.FromResult(1));
                        await fn();
                    }
                    scope.Complete();
                }
                public async Task<int> GoodEarlyReturnAsync(bool fastPath)
                {
                    using var scope = provider.CreateScope();
                    if (fastPath)
                    {
                        var r = await scope.ExecuteWithContextAsync(db => Task.FromResult(1));
                        scope.Complete();
                        return r;
                    }
                    var fallback = await scope.ExecuteWithContextAsync(db => Task.FromResult(2));
                    scope.Complete();
                    return fallback;
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoMultipleExecuteWithContextOnSameScopeAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH028").ShouldBe(1);
    }

    [Fact]
    public async Task Merch029_S14_04_FlagsDiscardComplete_TryFinallyAwait_AndManualTryDispose()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;
            namespace Merchello.Core.Sample.Services;
            public interface IEfCoreScope<out TDb> : IDisposable { Task<T> ExecuteWithContextAsync<T>(Func<TDb, Task<T>> fn); bool Complete(); }
            public interface IEFCoreScopeProvider<out TDb> { IEfCoreScope<TDb> CreateScope(); }
            public class FakeDb { }
            public class ScopeEdgeCases(IEFCoreScopeProvider<FakeDb> provider)
            {
                public async Task BadDiscardCompleteAsync()
                {
                    using var scope = provider.CreateScope();
                    await scope.ExecuteWithContextAsync(db => Task.FromResult(true));
                    _ = scope.Complete();
                    await Task.Delay(1);
                }
                public async Task BadTryFinallyAwaitAsync()
                {
                    using var scope = provider.CreateScope();
                    try
                    {
                        await scope.ExecuteWithContextAsync(db => Task.FromResult(true));
                        scope.Complete();
                    }
                    finally
                    {
                        await Task.Delay(1);
                    }
                }
                public async Task BadManualTryDisposeAsync()
                {
                    var scope = provider.CreateScope();
                    try
                    {
                        await scope.ExecuteWithContextAsync(db => Task.FromResult(true));
                        scope.Complete();
                        await Task.Delay(1);
                    }
                    finally
                    {
                        scope.Dispose();
                    }
                }
                public async Task GoodManualDisposeBeforeAwaitAsync()
                {
                    var scope = provider.CreateScope();
                    try
                    {
                        await scope.ExecuteWithContextAsync(db => Task.FromResult(true));
                        scope.Complete();
                    }
                    finally
                    {
                        scope.Dispose();
                    }
                    await Task.Delay(1);
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoAwaitAfterEfCoreScopeCompleteAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH029").ShouldBe(3);
    }

    [Fact]
    public async Task Merch030_NoExecutionContextSuppressFlowWithStoreContext_FlagsMissingBeginScope()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            namespace Merchello.Core.Sample.Services;
            public interface IStoreContext { IDisposable BeginScope(Guid storeId); }
            public class BadBackgroundDispatcher(IStoreContext storeContext)
            {
                public void BadDispatch()
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        _ = Task.Run(() => Task.CompletedTask);
                    }
                }
                public void GoodDispatch(Guid storeId)
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        _ = Task.Run(() =>
                        {
                            using var s = storeContext.BeginScope(storeId);
                            return Task.CompletedTask;
                        });
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoExecutionContextSuppressFlowWithStoreContextAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH030").ShouldBe(1);
    }

    [Fact]
    public async Task Merch031_RequireStoreScopeOnProviderManagerCallForEntity_FlagsUnboundProviderCall()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;
            namespace Merchello.Core.Accounting.Models { public class Invoice { public Guid? StoreId { get; set; } } }
            namespace Merchello.Core.Payments.Providers.Interfaces { public interface IPaymentProviderManager { Task<object?> GetProviderAsync(string alias); } }
            namespace Merchello.Core.Settings.Services.Interfaces { public interface IStoreContext { IDisposable BeginScope(Guid storeId); } }
            namespace Merchello.Core.Payments.Services
            {
                using Merchello.Core.Accounting.Models;
                using Merchello.Core.Payments.Providers.Interfaces;
                using Merchello.Core.Settings.Services.Interfaces;
                public class PaymentService(IPaymentProviderManager manager, IStoreContext storeContext)
                {
                    public async Task BadRefundAsync(Invoice invoice)
                    {
                        _ = await manager.GetProviderAsync("stripe");
                    }
                    public async Task GoodRefundAsync(Invoice invoice)
                    {
                        using var scope = storeContext.BeginScope(invoice.StoreId ?? Guid.Empty);
                        _ = await manager.GetProviderAsync("stripe");
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new RequireStoreScopeOnProviderManagerCallForEntityAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH031").ShouldBe(1);
    }

    [Fact]
    public async Task Merch032_NoFailOpenNullServiceAuthorization_FlagsFailOpenAllowsFailClosed()
    {
        const string code = """
            using System.Threading.Tasks;
            namespace Merchello.Core.Security
            {
                public interface IMerchelloCurrentUserPermissionService { bool HasPermission(string perm); }
                public class ActionsApiController(IMerchelloCurrentUserPermissionService? permissions)
                {
                    public bool BadFailOpen()
                    {
                        if (permissions == null) return true;
                        return permissions.HasPermission("Orders.Write");
                    }
                    public bool BadCoalesceFailOpen() => permissions?.HasPermission("Orders.Write") ?? true;
                    public bool GoodFailClosed()
                    {
                        if (permissions == null) return false;
                        return permissions.HasPermission("Orders.Write");
                    }
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new NoFailOpenNullServiceAuthorizationAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH032").ShouldBe(2);
    }

    [Fact]
    public async Task Merch033_RequireStoreIdQueryFilterOrScope_FlagsUnscopedListQueryAllowsScoped()
    {
        const string code = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            namespace Microsoft.EntityFrameworkCore
            {
                public abstract class DbSet<T> : IQueryable<T> where T : class
                {
                    public Type ElementType => typeof(T);
                    public System.Linq.Expressions.Expression Expression => null!;
                    public IQueryProvider Provider => null!;
                    public IEnumerator<T> GetEnumerator() => throw new NotImplementedException();
                    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
                }
                public static class EfExt { public static Task<List<T>> ToListAsync<T>(this IQueryable<T> q) => Task.FromResult(new List<T>()); }
            }
            namespace Merchello.Core.Sample.Services
            {
                using Microsoft.EntityFrameworkCore;
                public interface IStoreContext { Guid? StoreId { get; } }
                public class Invoice { public Guid? StoreId { get; set; } }
                public class FakeDb { public DbSet<Invoice> Invoices { get; set; } = null!; }
                public static class ScopeExt { public static IQueryable<T> ApplyStoreScope<T>(this IQueryable<T> q, IStoreContext s) => q; }
                public class InvoiceQueryService(IStoreContext storeContext)
                {
                    public Task<List<Invoice>> QueryUnscopedAsync(FakeDb db) => db.Invoices.ToListAsync();
                    public Task<List<Invoice>> QueryScopedAsync(FakeDb db) => db.Invoices.ApplyStoreScope(storeContext).ToListAsync();
                }
            }
            """;

        var diags = await RunAnalyzerAsync(new RequireStoreIdQueryFilterOrScopeAnalyzer(), code);
        diags.Count(d => d.Id == "MERCH033").ShouldBe(1);
    }
}
