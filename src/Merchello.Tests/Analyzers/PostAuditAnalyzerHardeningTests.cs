using Merchello.ArchitectureAnalyzers.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

/// <summary>
/// Post-audit analyzer hardening (batch AN): every bypass snippet must yield exactly one diagnostic on the
/// marked line, and every legitimate snippet must yield none.
/// </summary>
public class PostAuditAnalyzerHardeningTests
{
    internal static int LineOf(string code, string marker)
    {
        var lines = code.Split('\n');
        var matches = Enumerable.Range(0, lines.Length)
            .Where(i => lines[i].Contains(marker, StringComparison.Ordinal))
            .ToList();
        matches.Count.ShouldBe(1, $"marker '{marker}' must appear exactly once in the snippet");
        return matches[0] + 1;
    }

    internal static int LineOf(Diagnostic diagnostic)
        => diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1;

    private static async Task AssertDiagnosticLinesAsync(
        DiagnosticAnalyzer analyzer,
        string id,
        string code,
        params string[] expectedMarkers)
    {
        var diags = await AuditBatchB39bAnalyzerHardeningTests.RunAnalyzerAsync(analyzer, code);
        var actual = diags.Where(d => d.Id == id).Select(LineOf).OrderBy(l => l).ToArray();
        var expected = expectedMarkers.Select(m => LineOf(code, m)).OrderBy(l => l).ToArray();
        actual.ShouldBe(
            expected,
            $"{id} lines. Actual: [{string.Join(", ", diags.Where(d => d.Id == id).Select(d => $"{LineOf(d)}: {d.GetMessage()}"))}]");
    }

    // ---------------------------------------------------------------------------------------------
    // AN-8 — MERCH032
    // ---------------------------------------------------------------------------------------------

    private const string Merch032Preamble = """
        using System.Threading.Tasks;

        namespace Merchello.Core.Authorization.Services.Interfaces
        {
            public interface IMerchelloCurrentUserPermissionService
            {
                bool HasPermission(string perm);
            }
        }

        namespace Merchello.Core.Subscriptions.Providers
        {
            public interface ISubscriptionGatewayProvider
            {
                Task<bool> CancelAsync();
                bool Supports(string feature);
            }
        }

        """;

    [Fact]
    public async Task AN8_Merch032_AuthorizationPrefixRequiresWordBoundary_CancelAndHashAreNotAuthorizationMethods()
    {
        const string code = Merch032Preamble + """
            namespace Merchello.Sample
            {
                using Merchello.Core.Subscriptions.Providers;

                public class SampleSubscriptionCanceller(ISubscriptionGatewayProvider? provider)
                {
                    public async Task<bool> CancelSubscriptionAsync()
                    {
                        if (provider is null)
                        {
                            return true;
                        }

                        return await provider.CancelAsync();
                    }

                    public bool HashProviderMatches()
                    {
                        if (provider == null) return true;
                        return provider.Supports("hash");
                    }

                    public bool CanCancel()
                    {
                        if (provider is null) return true; // BAD:can-prefix
                        return provider.Supports("cancel");
                    }

                    public bool HasGateway()
                    {
                        if (provider is null) return true; // BAD:has-prefix
                        return provider.Supports("gateway");
                    }
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new NoFailOpenNullServiceAuthorizationAnalyzer(),
            "MERCH032",
            code,
            "BAD:can-prefix",
            "BAD:has-prefix");
    }

    [Fact]
    public async Task AN8_Merch032_FlagsExpressionBodiedOr_Ternary_NotFalse_AndNegatedPatternFailOpen()
    {
        const string code = Merch032Preamble + """
            namespace Merchello.Sample
            {
                using Merchello.Core.Authorization.Services.Interfaces;

                public class SampleAuthChecks(IMerchelloCurrentUserPermissionService? svc)
                {
                    public bool CanRefundOr() => svc is null || svc.HasPermission("x"); // BAD:or

                    public bool CanRefundReturnOr()
                    {
                        return svc == null || svc.HasPermission("x"); // BAD:return-or
                    }

                    public bool CanRefundTernary() => svc == null ? true : svc.HasPermission("x"); // BAD:ternary

                    public bool CanRefundInvertedTernary() => svc != null ? svc.HasPermission("x") : true; // BAD:inverted-ternary

                    public bool CanRefundNotFalse() => svc?.HasPermission("x") != false; // BAD:not-false

                    public bool CanRefundIsNotFalse() => svc?.HasPermission("x") is not false; // BAD:is-not-false

                    public bool CanRefundNegatedPattern()
                    {
                        if (svc is not { } s) return true; // BAD:negated-pattern
                        return s.HasPermission("x");
                    }

                    public bool CanRefundPositivePatternFallthrough()
                    {
                        if (svc is { } s) // BAD:positive-pattern
                        {
                            return s.HasPermission("x");
                        }

                        return true;
                    }

                    public bool GoodAnd() => svc is not null && svc.HasPermission("x");

                    public bool GoodTernary() => svc == null ? false : svc.HasPermission("x");

                    public bool GoodEqualsTrue() => svc?.HasPermission("x") == true;

                    public bool GoodIsTrue() => svc?.HasPermission("x") is true;

                    public bool GoodNegatedPattern()
                    {
                        if (svc is not { } s) return false;
                        return s.HasPermission("x");
                    }
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new NoFailOpenNullServiceAuthorizationAnalyzer(),
            "MERCH032",
            code,
            "BAD:or",
            "BAD:return-or",
            "BAD:ternary",
            "BAD:inverted-ternary",
            "BAD:not-false",
            "BAD:is-not-false",
            "BAD:negated-pattern",
            "BAD:positive-pattern");
    }

    // ---------------------------------------------------------------------------------------------
    // AN-9 — MERCH031
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AN9_Merch031_RequiresRealStoreContextScope_SeesPatternAndPropertyEntities_AndAllProviderLookups()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Microsoft.Extensions.Logging
            {
                public interface ILogger { IDisposable BeginScope(string state); }
            }

            namespace Merchello.Core.Settings.Services.Interfaces
            {
                public interface IStoreContext
                {
                    IDisposable BeginScope(Guid storeId);
                    IDisposable BeginAllStoresScope();
                }
            }

            namespace Merchello.Core.Settings.Extensions
            {
                using Merchello.Core.Settings.Services.Interfaces;

                public static class StoreScopeFilterExtensions
                {
                    public static Task RunInEntityStoreScopeAsync(
                        this IStoreContext storeContext,
                        Guid? entityStoreId,
                        Func<CancellationToken, Task> action)
                        => action(CancellationToken.None);
                }
            }

            namespace Merchello.Core.Accounting.Models
            {
                public class Invoice { public Guid? StoreId { get; set; } }
            }

            namespace Merchello.Core.Accounting.Services.Interfaces
            {
                using Merchello.Core.Accounting.Models;

                public interface IInvoiceService { Task<Invoice> GetInvoiceAsync(Guid id); }
            }

            namespace Merchello.Core.Accounting.Notifications
            {
                using Merchello.Core.Accounting.Models;

                public class InvoiceSavedNotification { public Invoice Invoice { get; set; } = new Invoice(); }
            }

            namespace Merchello.Core.Payments.Providers.Interfaces
            {
                public interface IPaymentProviderManager
                {
                    Task<object> GetProviderAsync(string alias);
                    Task<object> GetProviderSettingAsync(string alias);
                }
            }

            namespace Merchello.Core.Search.Providers.Interfaces
            {
                public interface ISearchProviderManager
                {
                    Task<object> AcquireActiveProviderLeaseAsync();
                }
            }

            namespace Merchello.Core.Payments.Services
            {
                using Merchello.Core.Accounting.Models;
                using Merchello.Core.Accounting.Notifications;
                using Merchello.Core.Accounting.Services.Interfaces;
                using Merchello.Core.Payments.Providers.Interfaces;
                using Merchello.Core.Search.Providers.Interfaces;
                using Merchello.Core.Settings.Extensions;
                using Merchello.Core.Settings.Services.Interfaces;
                using Microsoft.Extensions.Logging;

                public class PaymentService(
                    IPaymentProviderManager providerManager,
                    ISearchProviderManager searchProviderManager,
                    IInvoiceService invoiceService,
                    IStoreContext storeContext,
                    ILogger logger)
                {
                    public async Task BadLoggerScopeAsync(Guid id)
                    {
                        var invoice = await invoiceService.GetInvoiceAsync(id);
                        using var l = logger.BeginScope("x");
                        _ = await providerManager.GetProviderAsync("a1"); // BAD:logger-scope
                    }

                    public async Task BadAllStoresScopeAsync(Invoice invoice)
                    {
                        using var all = storeContext.BeginAllStoresScope();
                        _ = await providerManager.GetProviderAsync("a2"); // BAD:all-stores
                    }

                    public async Task BadPatternEntityAsync(object o)
                    {
                        if (o is Invoice invoice)
                        {
                            _ = await providerManager.GetProviderAsync("a3"); // BAD:pattern-entity
                        }
                    }

                    public async Task BadNotificationEntityAsync(InvoiceSavedNotification notification)
                    {
                        var storeId = notification.Invoice.StoreId;
                        _ = await providerManager.GetProviderAsync("a4"); // BAD:notification-entity
                    }

                    public async Task BadProviderSettingLookupAsync(Invoice invoice)
                    {
                        _ = await providerManager.GetProviderSettingAsync("a5"); // BAD:setting-lookup
                    }

                    public async Task BadLeaseLookupAsync(Invoice invoice)
                    {
                        _ = await searchProviderManager.AcquireActiveProviderLeaseAsync(); // BAD:lease-lookup
                    }

                    public async Task GoodBoundScopeAsync(Guid id)
                    {
                        var invoice = await invoiceService.GetInvoiceAsync(id);
                        using var scope = storeContext.BeginScope(invoice.StoreId ?? Guid.Empty);
                        _ = await providerManager.GetProviderSettingAsync("g1");
                    }

                    public async Task GoodPatternEntityBoundAsync(object o)
                    {
                        if (o is Invoice invoice)
                        {
                            using var scope = storeContext.BeginScope(invoice.StoreId ?? Guid.Empty);
                            _ = await providerManager.GetProviderAsync("g2");
                        }
                    }

                    public Task GoodRunInEntityStoreScopeAsync(InvoiceSavedNotification notification)
                        => storeContext.RunInEntityStoreScopeAsync(
                            notification.Invoice.StoreId,
                            async ct => { _ = await providerManager.GetProviderAsync("g3"); });

                    public async Task GoodNoEntityAsync()
                    {
                        _ = await providerManager.GetProviderAsync("g4");
                    }
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new RequireStoreScopeOnProviderManagerCallForEntityAnalyzer(),
            "MERCH031",
            code,
            "BAD:logger-scope",
            "BAD:all-stores",
            "BAD:pattern-entity",
            "BAD:notification-entity",
            "BAD:setting-lookup",
            "BAD:lease-lookup");
    }

    // ---------------------------------------------------------------------------------------------
    // AN-9 — MERCH030
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AN9_Merch030_RequiresStoreContextReceiver_AndFollowsSameFileMethods()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Microsoft.Extensions.Logging
            {
                public interface ILogger { IDisposable BeginScope(string state); }
            }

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
                using Microsoft.Extensions.Logging;

                public class SampleDispatcher(IStoreContext storeContext, ILogger logger)
                {
                    public void BadLoggerScopeOnly()
                    {
                        using (ExecutionContext.SuppressFlow()) // BAD:logger-scope
                        {
                            _ = Task.Run(async () =>
                            {
                                using var l = logger.BeginScope("job");
                                await Task.CompletedTask;
                            });
                        }
                    }

                    public void BadNameMerelyContainsStoreScope()
                    {
                        using (ExecutionContext.SuppressFlow()) // BAD:name-substring
                        {
                            _ = Task.Run(async () =>
                            {
                                DescribeStoreScope();
                                await Task.CompletedTask;
                            });
                        }
                    }

                    public void BadMethodGroupWithoutBinding()
                    {
                        using (ExecutionContext.SuppressFlow()) // BAD:method-group
                        {
                            _ = Task.Run(IdleAsync);
                        }
                    }

                    public void GoodMethodGroupBindsScope()
                    {
                        using (ExecutionContext.SuppressFlow())
                        {
                            _ = Task.Run(WorkAsync);
                        }
                    }

                    public void GoodLambdaCallsBindingMethod(Guid storeId)
                    {
                        using (ExecutionContext.SuppressFlow())
                        {
                            _ = Task.Run(() => WorkForStoreAsync(storeId));
                        }
                    }

                    private async Task WorkAsync()
                    {
                        using var s = storeContext.BeginScope(Guid.Empty);
                        await Task.CompletedTask;
                    }

                    private async Task WorkForStoreAsync(Guid storeId)
                    {
                        using var s = storeContext.BeginScope(storeId);
                        await Task.CompletedTask;
                    }

                    private Task IdleAsync() => Task.CompletedTask;

                    private void DescribeStoreScope()
                    {
                    }
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new NoExecutionContextSuppressFlowWithStoreContextAnalyzer(),
            "MERCH030",
            code,
            "BAD:logger-scope",
            "BAD:name-substring",
            "BAD:method-group");
    }

    // ---------------------------------------------------------------------------------------------
    // AN-11 — MERCH040
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AN11_Merch040_FlagsBooleanOperators_Lambdas_TrackedLocals_AndSwitches_AllowsPropagation()
    {
        const string code = """
            using System;
            using System.Linq;

            namespace Merchello.Core.Settings.Services.Interfaces
            {
                public interface IStoreContext
                {
                    Guid CurrentStoreId { get; }
                    bool IsMultiStoreActive { get; }
                    IDisposable BeginScope(Guid storeId, string? key, bool isDefault, bool isMultiStoreActive);
                }
            }

            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Settings.Services.Interfaces;

                public class Order { public Guid? StoreId { get; set; } }

                public class ScopeInfo { public bool IsMultiStoreActive { get; set; } }

                public class SampleProcessor(IStoreContext ctx)
                {
                    public bool BadExpressionBodied(Order e)
                        => !ctx.IsMultiStoreActive || e.StoreId == ctx.CurrentStoreId; // BAD:expression-bodied

                    public IQueryable<Order> BadLambda(IQueryable<Order> q)
                        => q.Where(e => !ctx.IsMultiStoreActive || e.StoreId == ctx.CurrentStoreId); // BAD:lambda

                    public bool BadTrackedLocal()
                    {
                        var multi = ctx.IsMultiStoreActive; // BAD:tracked-local
                        if (!multi) return true;
                        return false;
                    }

                    public bool BadAndReturn(Order e)
                    {
                        return ctx.IsMultiStoreActive && e.StoreId != ctx.CurrentStoreId; // BAD:and-return
                    }

                    public bool BadSwitchExpression(Order e)
                        => ctx.IsMultiStoreActive switch // BAD:switch-expression
                        {
                            true => e.StoreId == ctx.CurrentStoreId,
                            false => true
                        };

                    public bool BadSwitchPattern(Order e)
                        => ctx switch
                        {
                            { IsMultiStoreActive: false } => true, // BAD:switch-pattern
                            _ => e.StoreId == ctx.CurrentStoreId
                        };

                    public bool BadSwitchStatement()
                    {
                        switch (ctx.IsMultiStoreActive) // BAD:switch-statement
                        {
                            case false:
                                return true;
                            default:
                                return false;
                        }
                    }

                    public bool BadPatternReturn() => ctx is { IsMultiStoreActive: false }; // BAD:pattern-return

                    public IDisposable GoodPropagation(Guid storeId)
                    {
                        var active = ctx.IsMultiStoreActive;
                        return ctx.BeginScope(storeId, "uk", false, active);
                    }

                    public IDisposable GoodWidenedPropagation(Guid storeId, int activeStoreCount)
                    {
                        var isMultiStoreActive = ctx?.IsMultiStoreActive == true || activeStoreCount > 1;
                        return ctx!.BeginScope(storeId, null, false, isMultiStoreActive);
                    }

                    public bool GoodPureReturn() => ctx.IsMultiStoreActive;

                    public ScopeInfo GoodDtoAssignment() => new ScopeInfo { IsMultiStoreActive = ctx.IsMultiStoreActive };

                    public string GoodLogging() => $"multi={ctx.IsMultiStoreActive}";
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new NoIsMultiStoreActiveSecurityGateAnalyzer(),
            "MERCH040",
            code,
            "BAD:expression-bodied",
            "BAD:lambda",
            "BAD:tracked-local",
            "BAD:and-return",
            "BAD:switch-expression",
            "BAD:switch-pattern",
            "BAD:switch-statement",
            "BAD:pattern-return");
    }

    // ---------------------------------------------------------------------------------------------
    // AN-6 — MERCH038
    // ---------------------------------------------------------------------------------------------

    private const string Merch038Preamble = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;

        namespace Merchello.Core.Accounting.Services.Interfaces
        {
            public interface IInvoiceService { Task<int> GetInvoiceAsync(int id); }
        }

        namespace Merchello.Core.Email.Services.Interfaces
        {
            public interface IEmailService
            {
                Task<int> GetDeliveriesAsync(int page);
                Task<int> GetDeliveryDetailAsync(int id);
            }
        }

        namespace Merchello.Core.Shared.Services
        {
            public static class HostedServiceRuntimeGate
            {
                public static Task RunIsolatedAsync(Func<CancellationToken, Task> run, CancellationToken cancellationToken)
                    => run(cancellationToken);
            }
        }

        """;

    [Fact]
    public async Task AN6_Merch038_FlagsEmailService_BareTaskRun_AndSiblingFanOutApis_AllowsSuppressFlowIsolation()
    {
        const string code = Merch038Preamble + """
            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Accounting.Services.Interfaces;
                using Merchello.Core.Email.Services.Interfaces;
                using Merchello.Core.Shared.Services;

                public class SampleOrchestrator(IInvoiceService invoiceService, IEmailService emailService)
                {
                    public Task BadEmailServiceAsync()
                        => Task.WhenAll(emailService.GetDeliveriesAsync(1), emailService.GetDeliveryDetailAsync(2)); // BAD:email-service

                    public Task BadBareTaskRunAsync()
                        => Task.WhenAll( // BAD:bare-task-run
                            Task.Run(() => invoiceService.GetInvoiceAsync(1)),
                            Task.Run(() => invoiceService.GetInvoiceAsync(2)));

                    public Task BadWhenAnyAsync()
                        => Task.WhenAny(invoiceService.GetInvoiceAsync(1), invoiceService.GetInvoiceAsync(2)); // BAD:when-any

                    public void BadWaitAll()
                        => Task.WaitAll(invoiceService.GetInvoiceAsync(1), invoiceService.GetInvoiceAsync(2)); // BAD:wait-all

                    public Task BadParallelForEachAsync(IEnumerable<int> ids)
                        => Parallel.ForEachAsync(ids, async (id, ct) => { await invoiceService.GetInvoiceAsync(id); }); // BAD:parallel

                    public async Task GoodSuppressFlowUsingBlockAsync(List<int> ids)
                    {
                        List<Task<int>> tasks;
                        using (ExecutionContext.SuppressFlow())
                        {
                            tasks = ids.Select(id => Task.Run(async () => await invoiceService.GetInvoiceAsync(id))).ToList();
                        }

                        await Task.WhenAll(tasks);
                    }

                    public Task GoodAsyncFlowControlLocal()
                    {
                        Task<int> t1;
                        Task<int> t2;
                        var flowControl = ExecutionContext.SuppressFlow();
                        try
                        {
                            t1 = Task.Run(() => invoiceService.GetInvoiceAsync(1));
                            t2 = Task.Run(() => invoiceService.GetInvoiceAsync(2));
                        }
                        finally
                        {
                            flowControl.Undo();
                        }

                        return Task.WhenAll(t1, t2);
                    }

                    public Task GoodRunIsolatedAsync(CancellationToken cancellationToken)
                        => Task.WhenAll(
                            HostedServiceRuntimeGate.RunIsolatedAsync(ct => invoiceService.GetInvoiceAsync(1), cancellationToken),
                            HostedServiceRuntimeGate.RunIsolatedAsync(ct => invoiceService.GetInvoiceAsync(2), cancellationToken));

                    public Task GoodNonDbWorkAsync()
                        => Task.WhenAll(Task.Delay(1), Task.Delay(2));
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new NoTaskWhenAllOverDbTouchingServicesAnalyzer(),
            "MERCH038",
            code,
            "BAD:email-service",
            "BAD:bare-task-run",
            "BAD:when-any",
            "BAD:wait-all",
            "BAD:parallel");
    }

    [Fact]
    public async Task AN6_Merch038_FlagsInterleavedUnawaitedDbTasks_AllowsSequentialAwaits()
    {
        const string code = Merch038Preamble + """
            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Accounting.Services.Interfaces;

                public class SampleInterleaver(IInvoiceService invoiceService)
                {
                    public async Task<int> BadInterleavedAsync()
                    {
                        var t1 = invoiceService.GetInvoiceAsync(1);
                        var t2 = invoiceService.GetInvoiceAsync(2); // BAD:interleaved
                        return await t1 + await t2;
                    }

                    public async Task<int> GoodSequentialAsync()
                    {
                        var t1 = invoiceService.GetInvoiceAsync(1);
                        var first = await t1;
                        var t2 = invoiceService.GetInvoiceAsync(2);
                        return first + await t2;
                    }

                    public async Task<int> GoodAwaitedInlineAsync()
                    {
                        var first = await invoiceService.GetInvoiceAsync(1);
                        var second = await invoiceService.GetInvoiceAsync(2);
                        return first + second;
                    }
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new NoTaskWhenAllOverDbTouchingServicesAnalyzer(),
            "MERCH038",
            code,
            "BAD:interleaved");
    }

    // ---------------------------------------------------------------------------------------------
    // MS-4 — MERCH034
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task MS4_Merch034_FlagsTupleReturns_AsyncLambdas_AndLocalFunctions_SkipsObsoleteMembers()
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
                    public async Task<(IDisposable? StoreScope, string? Failure)> BadTupleAsync(Guid storeId)
                    {
                        await Task.CompletedTask;
                        return (storeContext.BeginScope(storeId), null); // BAD:tuple
                    }

                    public async ValueTask<(string? Failure, IDisposable? StoreScope)> BadValueTaskTupleAsync(Guid storeId)
                    {
                        await Task.CompletedTask;
                        return (null, storeContext.BeginScope(storeId)); // BAD:value-task-tuple
                    }

                    public Func<Task<IDisposable>> BadAsyncLambda(Guid storeId)
                        => async () =>
                        {
                            await Task.CompletedTask;
                            return storeContext.BeginScope(storeId); // BAD:async-lambda
                        };

                    public Task<IDisposable> BadAsyncLocalFunction(Guid storeId)
                    {
                        return EnterAsync();

                        async Task<IDisposable> EnterAsync()
                        {
                            await Task.CompletedTask;
                            return storeContext.BeginScope(storeId); // BAD:local-function
                        }
                    }

                    [Obsolete("Legacy bridge kept for API compatibility.")]
                    public async Task<(IDisposable? StoreScope, string? Failure)> ObsoleteLegacyAsync(Guid storeId)
                    {
                        await Task.CompletedTask;
                        return (storeContext.BeginScope(storeId), null);
                    }

                    public (IDisposable? StoreScope, string? Failure) GoodSyncTuple(Guid storeId)
                        => (storeContext.BeginScope(storeId), null);

                    public async Task<(int Count, string? Failure)> GoodAsyncTupleWithoutDisposableAsync(Guid storeId)
                    {
                        using var scope = storeContext.BeginScope(storeId);
                        await Task.CompletedTask;
                        return (1, null);
                    }

                    public Func<IDisposable> GoodSyncLambda(Guid storeId)
                        => () => storeContext.BeginScope(storeId);
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new NoAsyncMethodReturningStoreScopeAnalyzer(),
            "MERCH034",
            code,
            "BAD:tuple",
            "BAD:value-task-tuple",
            "BAD:async-lambda",
            "BAD:local-function");
    }

    // ---------------------------------------------------------------------------------------------
    // AN-7 — MERCH039
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AN7_Merch039_ResolvesLocalHandlers_AndAcceptsOnlySafeFactoryOrPooledSocketsHandlers()
    {
        const string code = """
            using System;
            using System.Net;
            using System.Net.Http;

            namespace System.Net.Http
            {
                public interface IHttpClientFactory { HttpClient CreateClient(string name); }

                public static class HttpClientFactoryExtensions
                {
                    public static HttpClient CreateClient(this IHttpClientFactory factory) => throw new NotSupportedException();
                }
            }

            namespace Microsoft.Extensions.Options
            {
                public static class Options { public static readonly string DefaultName = ""; }
            }

            namespace Merchello.Core.Shared.Security
            {
                public static class UrlSecurityValidator
                {
                    public static SocketsHttpHandler CreateSafeSocketsHttpHandler(
                        DecompressionMethods automaticDecompression = DecompressionMethods.None)
                        => throw new NotSupportedException();

                    public static SocketsHttpHandler CreateMetadataSafeSocketsHttpHandler(
                        DecompressionMethods automaticDecompression = DecompressionMethods.None,
                        TimeSpan? pooledConnectionLifetime = null)
                        => throw new NotSupportedException();
                }
            }

            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Shared.Security;

                public class SampleHttpConsumer
                {
                    public HttpClient BadLocalHandler()
                    {
                        var h = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.GZip };
                        return new HttpClient(h); // BAD:local-handler
                    }

                    public HttpClient BadRedirectingHandler()
                        => new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }); // BAD:redirecting-handler

                    public HttpClient BadBareSocketsHandler()
                        => new HttpClient(new SocketsHttpHandler()); // BAD:bare-sockets-handler

                    public HttpClient BadLocalBareSocketsHandler()
                    {
                        var handler = new SocketsHttpHandler();
                        return new HttpClient(handler, disposeHandler: true); // BAD:local-sockets-handler
                    }

                    public HttpClient GoodSafeFactory()
                        => new HttpClient(UrlSecurityValidator.CreateSafeSocketsHttpHandler(DecompressionMethods.GZip));

                    public HttpClient GoodSafeFactoryLocal()
                    {
                        var handler = UrlSecurityValidator.CreateMetadataSafeSocketsHttpHandler(
                            DecompressionMethods.GZip,
                            TimeSpan.FromMinutes(2));
                        handler.MaxConnectionsPerServer = 4;
                        return new HttpClient(handler, disposeHandler: true);
                    }

                    public HttpClient BadPooledWithoutProxyAndRedirectHardening()
                        => new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) }); // BAD:missing-proxy-redirect

                    public HttpClient GoodPooledSocketsHandler()
                        => new HttpClient(new SocketsHttpHandler
                        {
                            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                            UseProxy = false,
                            AllowAutoRedirect = false
                        });

                    public HttpClient GoodLocalSocketsHandlerConfiguredAfterConstruction()
                    {
                        var handler = new SocketsHttpHandler();
                        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(10);
                        handler.UseProxy = false;
                        handler.AllowAutoRedirect = false;
                        return new HttpClient(handler);
                    }

                    public HttpClient GoodInjectedHandler(HttpMessageHandler handler)
                        => new HttpClient(handler);

                    public HttpClient BadDefaultClient(IHttpClientFactory factory)
                        => factory.CreateClient(); // BAD:default-client

                    public HttpClient BadDefaultClientWithEmptyName(IHttpClientFactory factory)
                        => factory.CreateClient(""); // BAD:empty-name

                    public HttpClient BadDefaultClientOfOptions(IHttpClientFactory factory)
                        => factory.CreateClient(Microsoft.Extensions.Options.Options.DefaultName); // BAD:options-default-name

                    public HttpClient GoodNamedClient(IHttpClientFactory factory, string name)
                        => factory.CreateClient(name) ?? factory.CreateClient("Frankfurter");

                    public object GoodOtherFactory(OtherFactory factory)
                        => factory.CreateClient();
                }

                public class OtherFactory
                {
                    public object CreateClient() => new();
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new NoDirectHttpClientWithoutSafeHandlerAnalyzer(),
            "MERCH039",
            code,
            "BAD:local-handler",
            "BAD:redirecting-handler",
            "BAD:bare-sockets-handler",
            "BAD:local-sockets-handler",
            "BAD:missing-proxy-redirect",
            "BAD:default-client",
            "BAD:empty-name",
            "BAD:options-default-name");
    }

    // ---------------------------------------------------------------------------------------------
    // AN-10 — MERCH033
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AN10_Merch033_DerivesStoreScopeFromEntity_CoversAllMaterialisersAndSet_RequiresFilterOnQueriedEntity()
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

                public abstract class DbContext
                {
                    public DbSet<T> Set<T>() where T : class => null!;
                }

                public static class EntityFrameworkQueryableExtensions
                {
                    public static Task<List<T>> ToListAsync<T>(this IQueryable<T> q) => Task.FromResult(new List<T>());
                    public static Task<T[]> ToArrayAsync<T>(this IQueryable<T> q) => Task.FromResult(Array.Empty<T>());
                    public static Task<T?> FirstOrDefaultAsync<T>(this IQueryable<T> q) => Task.FromResult(default(T));
                    public static Task<bool> AnyAsync<T>(this IQueryable<T> q) => Task.FromResult(false);
                }
            }

            namespace Merchello.Core.Settings.Services.Interfaces
            {
                public interface IStoreContext { Guid CurrentStoreId { get; } }
            }

            namespace Merchello.Core.Sample.Services
            {
                using Merchello.Core.Settings.Services.Interfaces;
                using Microsoft.EntityFrameworkCore;

                public class Invoice { public Guid? StoreId { get; set; } }
                public class CustomOrderStatus { public Guid? StoreId { get; set; } }
                public class Country { public string Code { get; set; } = ""; }
                public class InvoiceQuery { public Guid? StoreId { get; set; } }

                public class FakeDb : DbContext
                {
                    public DbSet<Invoice> Invoices { get; set; } = null!;
                    public DbSet<CustomOrderStatus> CustomOrderStatuses { get; set; } = null!;
                    public DbSet<Country> Countries { get; set; } = null!;
                }

                public class InvoiceQueryService(IStoreContext storeContext)
                {
                    public Task<Invoice[]> GetAllInvoicesAsync(FakeDb db)
                        => db.Invoices.ToArrayAsync(); // BAD:to-array

                    public Task<Invoice?> GetAllFirstAsync(FakeDb db)
                        => db.Invoices.FirstOrDefaultAsync(); // BAD:first-or-default

                    public Task<bool> SearchAnyAsync(FakeDb db)
                        => db.Invoices.AnyAsync(); // BAD:any

                    public Task<List<Invoice>> QueryViaSetAsync(FakeDb db)
                        => db.Set<Invoice>().ToListAsync(); // BAD:set

                    public Task<List<CustomOrderStatus>> ListStatusesAsync(FakeDb db)
                        => db.CustomOrderStatuses.ToListAsync(); // BAD:derived-entity

                    public Task<List<Invoice>> QueryWithUnrelatedStoreIdAsync(FakeDb db, InvoiceQuery request)
                    {
                        if (request.StoreId == null)
                        {
                            request.StoreId = storeContext.CurrentStoreId;
                        }

                        return db.Invoices.ToListAsync(); // BAD:unrelated-store-id
                    }

                    public Task<List<Invoice>> QueryFilteredAsync(FakeDb db)
                        => db.Invoices.Where(i => i.StoreId == storeContext.CurrentStoreId).ToListAsync();

                    public Task<List<Invoice>> QueryFilteredViaSetAsync(FakeDb db)
                        => db.Set<Invoice>().Where(i => i.StoreId == storeContext.CurrentStoreId).ToArrayAsync().ContinueWith(t => t.Result.ToList());

                    public Task<List<Country>> ListCountriesAsync(FakeDb db)
                        => db.Countries.ToListAsync();
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new RequireStoreIdQueryFilterOrScopeAnalyzer(),
            "MERCH033",
            code,
            "BAD:to-array",
            "BAD:first-or-default",
            "BAD:any",
            "BAD:set",
            "BAD:derived-entity",
            "BAD:unrelated-store-id");
    }

    // ---------------------------------------------------------------------------------------------
    // AN-13 — residual bypass closures (MERCH035, MERCH037, MERCH011)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AN13_Merch035_FlagsUriTryCreateWithRootRelativePath()
    {
        const string code = """
            using System;

            namespace Merchello.Core.Sample.Services
            {
                public class SampleLinkBuilder
                {
                    public Uri? BadTryCreate(Uri baseUri)
                        => Uri.TryCreate(baseUri, "/checkout/recover", out var uri) ? uri : null; // BAD:try-create

                    public Uri? GoodTryCreateRelative(Uri baseUri)
                        => Uri.TryCreate(baseUri, "checkout/recover", out var uri) ? uri : null;

                    public Uri? GoodTryCreateAbsoluteString(string url)
                        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;
                }
            }
            """;

        await AssertDiagnosticLinesAsync(new NoRootRelativeUriAgainstBaseUriAnalyzer(), "MERCH035", code, "BAD:try-create");
    }

    [Fact]
    public async Task AN13_Merch037_FlagsDirectAsyncCallUnderManuallyUndoneSuppressFlow()
    {
        const string code = """
            using System.Threading;
            using System.Threading.Tasks;

            namespace Merchello.Core.Sample.Services
            {
                public class SampleBackgroundHelper
                {
                    public Task BadTryFinallyUndo()
                    {
                        var afc = ExecutionContext.SuppressFlow();
                        try
                        {
                            return DoWorkAsync(); // BAD:try-finally-undo
                        }
                        finally
                        {
                            afc.Undo();
                        }
                    }

                    public Task GoodTryFinallyTaskRun()
                    {
                        var afc = ExecutionContext.SuppressFlow();
                        try
                        {
                            return Task.Run(() => DoWorkAsync());
                        }
                        finally
                        {
                            afc.Undo();
                        }
                    }

                    public Task GoodAfterUndo()
                    {
                        var afc = ExecutionContext.SuppressFlow();
                        afc.Undo();
                        return DoWorkAsync();
                    }

                    private static Task DoWorkAsync() => Task.CompletedTask;
                }
            }
            """;

        await AssertDiagnosticLinesAsync(new NoDirectAsyncCallUnderSuppressFlowAnalyzer(), "MERCH037", code, "BAD:try-finally-undo");
    }

    [Fact]
    public async Task AN13_Merch011_FlagsConvertOfGetValueOrDefault()
    {
        const string code = """
            using System;
            using System.Collections.Generic;

            namespace Merchello.Core.Sample.Services
            {
                public static class JsonElementExtensions
                {
                    public static object? UnwrapJsonElement(this object? value) => value;
                }

                public class SampleExtendedDataReader
                {
                    public decimal BadGetValueOrDefault(Dictionary<string, object> data)
                        => Convert.ToDecimal(data.GetValueOrDefault("amount")); // BAD:inline-get-value-or-default

                    public decimal BadGetValueOrDefaultLocal(Dictionary<string, object> data)
                    {
                        var raw = data.GetValueOrDefault("amount");
                        return Convert.ToDecimal(raw); // BAD:get-value-or-default-local
                    }

                    public decimal GoodUnwrapped(Dictionary<string, object> data)
                        => Convert.ToDecimal(data.GetValueOrDefault("amount").UnwrapJsonElement());

                    public int GoodTypedDictionary(Dictionary<string, int> data)
                        => Convert.ToInt32(data.GetValueOrDefault("count"));
                }
            }
            """;

        await AssertDiagnosticLinesAsync(
            new RequireUnwrapJsonElementAnalyzer(),
            "MERCH011",
            code,
            "BAD:inline-get-value-or-default",
            "BAD:get-value-or-default-local");
    }
}
