using System.Collections.Immutable;
using Merchello.ArchitectureAnalyzers.Analyzers;
using Merchello.Controllers;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Fulfilment.Dtos;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos.Testing;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Returns.Dtos;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Upgrade.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Analyzers;

/// <summary>
/// Batch B23 (S14-03, S14-06, S14-07, S14-08, S14-12):
/// - Positive and negative Roslyn tests for new analyzers MERCH042-MERCH047
/// - Hardened bypass-closure tests for MERCH003, MERCH021, MERCH031, MERCH033, MERCH038, MERCH039, MERCH041
/// - Runtime fail-closed verification for controllers when optional security services are null
/// </summary>
public class AuditBatchB23AnalyzerAndControllerGuardTests
{
    private static readonly MetadataReference[] BaseReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Queryable).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.Linq.Expressions.Expression).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Uri).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(HttpClient).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(System.Net.DecompressionMethods).Assembly.Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Collections").Location),
        MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location)
    ];

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(
        DiagnosticAnalyzer analyzer,
        params (string Path, string Source)[] files)
    {
        var trees = files
            .Select(f => CSharpSyntaxTree.ParseText(f.Source, path: f.Path))
            .ToArray();

        var compilation = CSharpCompilation.Create(
            assemblyName: "Merchello.AnalyzerSubject",
            syntaxTrees: trees,
            references: BaseReferences,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var compilerErrors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        compilerErrors.ShouldBeEmpty(string.Join(Environment.NewLine, compilerErrors.Select(e => e.ToString())));

        var withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync();
    }

    // =========================================================================
    // MERCH042 — RequireGlobalResourceAuthOnGlobalMutations
    // =========================================================================

    [Fact]
    public async Task MERCH042_FlagsGlobalMutationWithoutGlobalResourceAuthHelper_AllowsGuardedAndHelperDelegated()
    {
        const string code = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;

            namespace Microsoft.AspNetCore.Mvc
            {
                public class ControllerBase { }
                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpPostAttribute(string template = "") : Attribute { public string Template => template; }
                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpDeleteAttribute(string template = "") : Attribute { public string Template => template; }
            }

            namespace Merchello.Authorization
            {
                public static class GlobalResourceAuthorizationHelper
                {
                    public static Task<bool> CanMutateGlobalResourceAsync(CancellationToken ct) => Task.FromResult(true);
                }
            }

            namespace Merchello.Controllers
            {
                using Merchello.Authorization;
                using Microsoft.AspNetCore.Mvc;

                public abstract class MerchelloApiControllerBase : ControllerBase { }

                public sealed class TaxApiController : MerchelloApiControllerBase
                {
                    private Task<bool> CanMutateAsync(CancellationToken ct)
                        => GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(ct);

                    [HttpPost("tax-groups")]
                    public Task BadCreateTaxGroup(CancellationToken ct) => Task.CompletedTask;

                    [HttpDelete("tax-groups/{id}")]
                    public async Task GoodDeleteTaxGroup(CancellationToken ct)
                    {
                        if (!await CanMutateAsync(ct)) return;
                    }

                    [HttpPost("tax/preview")]
                    public Task PreviewCustomItemTax(CancellationToken ct) => Task.CompletedTask;
                }
            }
            """;

        var diags = (await RunAnalyzerAsync(new RequireGlobalResourceAuthOnGlobalMutationsAnalyzer(), ("TaxApiController.cs", code)))
            .Where(d => d.Id == "MERCH042")
            .ToList();

        diags.Count.ShouldBe(1);
        diags[0].GetMessage().ShouldContain("BadCreateTaxGroup");
    }

    // =========================================================================
    // MERCH043 — RequireSafeSocketsHttpHandlerProperties
    // =========================================================================

    [Fact]
    public async Task MERCH043_FlagsUnderHardenedSocketsHttpHandlerIncludingConfigureLambda_AllowsHardened()
    {
        const string code = """
            using System;
            using System.Net.Http;

            namespace Merchello.DependencyInjection
            {
                public sealed class HttpClientRegistration
                {
                    public SocketsHttpHandler BadMissingProxy() => new SocketsHttpHandler
                    {
                        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                        AllowAutoRedirect = false
                    };

                    public SocketsHttpHandler BadMissingRedirects() => new SocketsHttpHandler
                    {
                        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                        UseProxy = false
                    };

                    public SocketsHttpHandler BadMissingPooling() => new SocketsHttpHandler
                    {
                        UseProxy = false,
                        AllowAutoRedirect = false
                    };

                    public SocketsHttpHandler GoodFullyHardened() => new SocketsHttpHandler
                    {
                        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                        UseProxy = false,
                        AllowAutoRedirect = false
                    };
                }
            }
            """;

        var diags = (await RunAnalyzerAsync(new RequireSafeSocketsHttpHandlerPropertiesAnalyzer(), ("HttpClients.cs", code)))
            .Where(d => d.Id == "MERCH043")
            .ToList();

        diags.Count.ShouldBe(3);
        diags.ShouldContain(d => d.GetMessage().Contains("BadMissingProxy") && d.GetMessage().Contains("UseProxy = false"));
        diags.ShouldContain(d => d.GetMessage().Contains("BadMissingRedirects") && d.GetMessage().Contains("AllowAutoRedirect = false"));
        diags.ShouldContain(d => d.GetMessage().Contains("BadMissingPooling") && d.GetMessage().Contains("PooledConnectionLifetime"));
    }

    // =========================================================================
    // MERCH044 — RequireConcurrencyTokenAutoRotation
    // =========================================================================

    [Fact]
    public async Task MERCH044_FlagsConcurrencyTokenEntityOmittedFromUpdateConcurrencyTokens()
    {
        const string code = """
            using System.Collections.Generic;

            namespace Microsoft.EntityFrameworkCore
            {
                public interface IEntityTypeConfiguration<TEntity> where TEntity : class
                {
                    void Configure(EntityTypeBuilder<TEntity> builder);
                }

                public sealed class EntityTypeBuilder<TEntity>
                {
                    public PropertyBuilder Property(string name) => new();
                }

                public sealed class PropertyBuilder
                {
                    public PropertyBuilder IsConcurrencyToken(bool concurrencyToken = true) => this;
                }

                public sealed class ChangeTracker
                {
                    public IEnumerable<T> Entries<T>() => [];
                }
            }

            namespace Merchello.Core.Data.Context
            {
                using Microsoft.EntityFrameworkCore;

                public sealed class GoodEntity { public string ConcurrencyStamp { get; set; } = ""; }
                public sealed class ForgottenEntity { public string ConcurrencyStamp { get; set; } = ""; }

                public sealed class GoodEntityMapping : IEntityTypeConfiguration<GoodEntity>
                {
                    public void Configure(EntityTypeBuilder<GoodEntity> builder)
                    {
                        builder.Property("ConcurrencyStamp").IsConcurrencyToken();
                    }
                }

                public sealed class ForgottenEntityMapping : IEntityTypeConfiguration<ForgottenEntity>
                {
                    public void Configure(EntityTypeBuilder<ForgottenEntity> builder)
                    {
                        builder.Property("ConcurrencyStamp").IsConcurrencyToken();
                    }
                }

                public sealed class MerchelloDbContext
                {
                    public ChangeTracker ChangeTracker { get; } = new();

                    private void UpdateConcurrencyTokens()
                    {
                        foreach (var e in ChangeTracker.Entries<GoodEntity>()) { }
                    }
                }
            }
            """;

        var diags = (await RunAnalyzerAsync(new RequireConcurrencyTokenAutoRotationAnalyzer(), ("Db.cs", code)))
            .Where(d => d.Id == "MERCH044")
            .ToList();

        diags.Count.ShouldBe(1);
        diags[0].GetMessage().ShouldContain("ForgottenEntity");
    }

    // =========================================================================
    // MERCH045 — NoFailOpenControllerSecurityGuard
    // =========================================================================

    [Fact]
    public async Task MERCH045_FlagsFailOpenSecurityServiceNullGuards_AllowsFailClosed()
    {
        const string code = """
            namespace Merchello.Core.Authorization.Services.Interfaces
            {
                public interface IMerchelloPermissionEvaluator { bool IsAdministrator(); }
            }

            namespace Merchello.Controllers
            {
                using Merchello.Core.Authorization.Services.Interfaces;

                public interface IActionResult { }
                public sealed class ForbidResult : IActionResult { }
                public sealed class OkResult : IActionResult { }

                public sealed class SampleController(IMerchelloPermissionEvaluator? permissionEvaluator = null)
                {
                    private IActionResult Forbid() => new ForbidResult();
                    private IActionResult Ok() => new OkResult();

                    public IActionResult BadFailOpen(bool sensitiveChanged)
                    {
                        if (permissionEvaluator != null && sensitiveChanged && !permissionEvaluator.IsAdministrator())
                        {
                            return Forbid();
                        }

                        return Ok();
                    }

                    public IActionResult GoodFailClosed(bool sensitiveChanged)
                    {
                        if (sensitiveChanged && (permissionEvaluator == null || !permissionEvaluator.IsAdministrator()))
                        {
                            return Forbid();
                        }

                        return Ok();
                    }
                }
            }
            """;

        var diags = (await RunAnalyzerAsync(new NoFailOpenControllerSecurityGuardAnalyzer(), ("Ctrl.cs", code)))
            .Where(d => d.Id == "MERCH045")
            .ToList();

        diags.Count.ShouldBe(1);
        diags[0].GetMessage().ShouldContain("BadFailOpen");
    }

    // =========================================================================
    // MERCH046 — RequireStorefrontCsrfOnMutatingAction
    // =========================================================================

    [Fact]
    public async Task MERCH046_FlagsUnprotectedSimplePostAndMemberMutations_AllowsProtected()
    {
        const string code = """
            using System;
            using System.Threading.Tasks;

            namespace Microsoft.AspNetCore.Mvc
            {
                public class ControllerBase { }
                [AttributeUsage(AttributeTargets.Class)]
                public sealed class ApiControllerAttribute : Attribute { }
                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpPostAttribute(string template = "") : Attribute { }
                [AttributeUsage(AttributeTargets.Parameter)]
                public sealed class FromBodyAttribute : Attribute { }
            }

            namespace Merchello.Controllers
            {
                using Microsoft.AspNetCore.Mvc;

                public sealed class UpdateDto { }

                internal static class StorefrontCsrfValidator
                {
                    public static Task<object?> ValidateAsync() => Task.FromResult<object?>(null);
                }

                [ApiController]
                public sealed class StorefrontSampleApiController : ControllerBase
                {
                    [HttpPost("simple-bad")]
                    public Task BadSimplePostWithoutCsrf() => Task.CompletedTask;

                    [HttpPost("simple-good")]
                    public async Task GoodSimplePostWithCsrf()
                    {
                        await StorefrontCsrfValidator.ValidateAsync();
                    }

                    [HttpPost("json-body")]
                    public Task GoodRequiredJsonBody([FromBody] UpdateDto dto) => Task.CompletedTask;
                }
            }
            """;

        var diags = (await RunAnalyzerAsync(new RequireStorefrontCsrfOnMutatingActionAnalyzer(), ("Storefront.cs", code)))
            .Where(d => d.Id == "MERCH046")
            .ToList();

        diags.Count.ShouldBe(1);
        diags[0].GetMessage().ShouldContain("BadSimplePostWithoutCsrf");
    }

    // =========================================================================
    // MERCH047 — RequireProvidersManageOnProviderTestEndpoints
    // =========================================================================

    [Fact]
    public async Task MERCH047_FlagsProviderAndUcpTestGetEndpointsWithoutProvidersManage()
    {
        const string code = """
            using System;

            namespace Microsoft.AspNetCore.Authorization
            {
                [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
                public sealed class AuthorizeAttribute : Attribute
                {
                    public string? Policy { get; set; }
                }
            }

            namespace Microsoft.AspNetCore.Mvc
            {
                public class ControllerBase { }
                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpGetAttribute(string template = "") : Attribute { }
                [AttributeUsage(AttributeTargets.Method)]
                public sealed class HttpPostAttribute(string template = "") : Attribute { }
            }

            namespace Merchello.Controllers
            {
                using Microsoft.AspNetCore.Authorization;
                using Microsoft.AspNetCore.Mvc;

                public abstract class MerchelloApiControllerBase : ControllerBase { }

                public sealed class PaymentProvidersApiController : MerchelloApiControllerBase
                {
                    [HttpGet("payment-providers/{id}/test/webhook-events")]
                    [Authorize(Policy = "SettingsReadOrProvidersManage")]
                    public void BadReadOrManageTestEndpoint() { }

                    [HttpGet("payment-providers/{id}/test/express-config")]
                    [Authorize(Policy = "ProvidersManage")]
                    public void GoodProvidersManageTestEndpoint() { }
                }
            }
            """;

        var diags = (await RunAnalyzerAsync(new RequireProvidersManageOnProviderTestEndpointsAnalyzer(), ("Providers.cs", code)))
            .Where(d => d.Id == "MERCH047")
            .ToList();

        diags.Count.ShouldBe(1);
        diags[0].GetMessage().ShouldContain("BadReadOrManageTestEndpoint");
    }

    // =========================================================================
    // Hardened Existing Rules (S14-07, S14-08, S14-12)
    // =========================================================================

    [Fact]
    public async Task HardenedRules_MERCH039_DelegatingHandler_MERCH033_PerChainIsolation_MERCH041_CrossFileHelper_MERCH021_TaxGroupAssignment()
    {
        // 1. MERCH039 unwraps DelegatingHandler wrapping an unsafe SocketsHttpHandler
        const string merch039Code = """
            using System.Net.Http;

            namespace Merchello.Core.Sample
            {
                public sealed class CustomWrapperHandler(HttpMessageHandler inner) : DelegatingHandler(inner) { }

                public sealed class Consumer
                {
                    public HttpClient BadWrapped() => new HttpClient(new CustomWrapperHandler(new SocketsHttpHandler()));
                }
            }
            """;
        var d039 = (await RunAnalyzerAsync(new NoDirectHttpClientWithoutSafeHandlerAnalyzer(), ("H.cs", merch039Code)))
            .Where(d => d.Id == "MERCH039").ToList();
        d039.Count.ShouldBe(1);

        // 2. MERCH033 does NOT let an explicit StoreId filter on query 1 exempt an unscoped query 2 in the same method
        const string merch033Code = """
            using System;
            using System.Linq;
            using System.Threading.Tasks;

            namespace Microsoft.EntityFrameworkCore
            {
                public abstract class DbSet<T> : IQueryable<T>
                {
                    public Type ElementType => typeof(T);
                    public System.Linq.Expressions.Expression Expression => throw new NotImplementedException();
                    public IQueryProvider Provider => throw new NotImplementedException();
                    public System.Collections.Generic.IEnumerator<T> GetEnumerator() => throw new NotImplementedException();
                    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => throw new NotImplementedException();
                }

                public static class EntityFrameworkQueryableExtensions
                {
                    public static Task<T[]> ToArrayAsync<T>(this IQueryable<T> source) => Task.FromResult(Array.Empty<T>());
                }
            }

            namespace Merchello.Core.Sample.Services
            {
                using Microsoft.EntityFrameworkCore;

                public interface IStoreContext { Guid CurrentStoreId { get; } }
                public sealed class Invoice { public Guid? StoreId { get; set; } }
                public sealed class SampleDb { public DbSet<Invoice> Invoices { get; } = null!; }

                public sealed class SampleService(IStoreContext storeContext, SampleDb db)
                {
                    public async Task QueryTwoInvoicesAsync()
                    {
                        var scoped = await db.Invoices.Where(i => i.StoreId == storeContext.CurrentStoreId).ToArrayAsync();
                        var unscopedLeak = await db.Invoices.ToArrayAsync();
                    }
                }
            }
            """;
        var d033 = (await RunAnalyzerAsync(new RequireStoreIdQueryFilterOrScopeAnalyzer(), ("Q.cs", merch033Code)))
            .Where(d => d.Id == "MERCH033").ToList();
        d033.Count.ShouldBe(1);

        // 3. MERCH041 detects mutations hidden inside a static helper in a SECOND syntax tree
        const string merch041File1 = """
            using System;
            using System.Threading.Tasks;

            namespace Merchello.Core.Data
            {
                public class MerchelloDbContext
                {
                    public Task<int> SaveChangesAsync() => Task.FromResult(1);
                }

                public interface IEfCoreScope<T>
                {
                    Task<TResult> ExecuteWithContextAsync<TResult>(Func<T, Task<TResult>> method);
                }

                public sealed class SampleService
                {
                    public Task<int> BadCrossFileHelperMutation(IEfCoreScope<MerchelloDbContext> scope)
                        => scope.ExecuteWithContextAsync(db => CrossFileDbHelper.SaveAsync(db));
                }
            }
            """;
        const string merch041File2 = """
            using System.Threading.Tasks;

            namespace Merchello.Core.Data
            {
                internal static class CrossFileDbHelper
                {
                    public static Task<int> SaveAsync(MerchelloDbContext db) => db.SaveChangesAsync();
                }
            }
            """;
        var d041 = (await RunAnalyzerAsync(
            new RequireWriteScopeForEfCoreMutationsAnalyzer(),
            ("Service.cs", merch041File1),
            ("Helper.cs", merch041File2)))
            .Where(d => d.Id == "MERCH041").ToList();
        d041.Count.ShouldBe(1);

        // 4. MERCH021 verifies semantic TaxGroupId assignment (not just an unused identifier mention)
        const string merch021Code = """
            using System;

            namespace Merchello.Core.Accounting.Factories
            {
                public sealed class LineItem { public Guid? TaxGroupId { get; set; } }
                public sealed class Product { public Guid TaxGroupId { get; set; } }

                public sealed class LineItemFactory
                {
                    public LineItem CreateFromProduct(Product p)
                    {
                        var unused = p.TaxGroupId;
                        return new LineItem();
                    }
                }
            }
            """;
        var d021 = (await RunAnalyzerAsync(new TaxGroupIdPreservationAnalyzer(), ("Factory.cs", merch021Code)))
            .Where(d => d.Id == "MERCH021").ToList();
        d021.Count.ShouldBe(1);
    }

    // =========================================================================
    // S14-06: Runtime Fail-Closed Controller Guards When Optional Services Are Null
    // =========================================================================

    [Fact]
    public async Task S14_06_Controllers_FailClosedWhenOptionalSecurityServicesAreNull()
    {
        // 1. UcpTestApiController.CompleteSession(DryRun=false) with null permission service -> Forbid
        var ucpFlowMock = new Mock<IUcpFlowTestService>();
        var ucpController = new UcpTestApiController(ucpFlowMock.Object);
        var ucpRes = await ucpController.CompleteSession(new UcpTestCompleteSessionRequestDto
        {
            SessionId = "s-1",
            DryRun = false,
            Request = new UcpFlowTestCompleteSessionPayloadDto { PaymentHandlerId = "stripe:cards" }
        }, CancellationToken.None);
        ucpRes.ShouldBeOfType<ForbidResult>();

        // 2. SettingsApiController.SaveStoreConfiguration modifying CustomScriptUrl or Mcp with null evaluator -> Forbid
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetStoreConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoreConfigurationDto());
        var settingsController = new SettingsApiController(
            Options.Create(new MerchelloSettings()),
            new ConfigurationBuilder().Build(),
            Mock.Of<ILocalityCatalog>(),
            null!,
            storeSettingsMock.Object,
            NullLogger<SettingsApiController>.Instance);

        var scriptRes = await settingsController.SaveStoreConfiguration(new StoreConfigurationDto
        {
            Checkout = new StoreConfigurationCheckoutDto { CustomScriptUrl = "/js/custom.js" }
        }, CancellationToken.None);
        scriptRes.ShouldBeOfType<ForbidResult>();

        var mcpRes = await settingsController.SaveStoreConfiguration(new StoreConfigurationDto
        {
            Mcp = new StoreConfigurationMcpDto { Enabled = true }
        }, CancellationToken.None);
        mcpRes.ShouldBeOfType<ForbidResult>();

        // 3. SetupApiController.InstallStarterKit & CompleteSetup(ConfigureTax=true) with null evaluator -> Forbid
        var setupController = new SetupApiController(Mock.Of<IStoreSetupService>());
        (await setupController.InstallStarterKit(CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await setupController.CompleteSetup(new CompleteStoreSetupDto { ConfigureTax = true }, CancellationToken.None))
            .ShouldBeOfType<ForbidResult>();

        // 4. PaymentsApiController.ProcessRefund with null refundAuthorizationService -> Forbid
        var paymentsController = new PaymentsApiController(
            Mock.Of<IPaymentService>(),
            Mock.Of<IInvoiceService>(),
            Mock.Of<ICurrencyService>(),
            Mock.Of<IPaymentProviderManager>());
        (await paymentsController.ProcessRefund(Guid.NewGuid(), new ProcessRefundDto { Amount = 10m, Reason = "Audit test" }, CancellationToken.None))
            .ShouldBeOfType<ForbidResult>();

        // 5. ReturnsApiController.ProcessRefund with null refundAuthorizationService -> Forbid
        var returnSvcMock = new Mock<IReturnService>();
        returnSvcMock.Setup(r => r.GetReturnAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Return { Id = Guid.NewGuid(), InvoiceId = Guid.NewGuid(), ReturnType = ReturnType.Refund });
        var returnsController = new ReturnsApiController(returnSvcMock.Object, Mock.Of<ICurrencyService>());
        (await returnsController.ProcessRefund(Guid.NewGuid(), new ProcessReturnRefundDto(), CancellationToken.None))
            .ShouldBeOfType<ForbidResult>();

        // 6. FulfilmentProvidersApiController.SimulateWebhook with null authorizationService -> Forbid
        var fulfController = new FulfilmentProvidersApiController(
            Mock.Of<IFulfilmentProviderManager>(),
            Mock.Of<IFulfilmentService>(),
            Mock.Of<IFulfilmentSyncService>());
        (await fulfController.SimulateWebhook(Guid.NewGuid(), new SimulateFulfilmentWebhookDto { EventType = "order.shipped" }, CancellationToken.None))
            .ShouldBeOfType<ForbidResult>();

        // 7. UpgradeApiController.GenerateDownloadTokenSecret with null permissionEvaluator -> Forbid
        var upgradeController = new UpgradeApiController(Mock.Of<IUpgradeAssistantService>());
        upgradeController.GenerateDownloadTokenSecret().ShouldBeOfType<ForbidResult>();

        // 8. PaymentWebhookController & FulfilmentWebhookController store-scoped routes with null storeContext -> 404
        var payWebhook = new PaymentWebhookController(
            Mock.Of<IPaymentProviderManager>(),
            Mock.Of<IPaymentService>(),
            Mock.Of<IInvoiceService>(),
            Mock.Of<IWebhookSecurityService>(),
            NullLogger<PaymentWebhookController>.Instance);
        (await payWebhook.HandleStoreScopedWebhook("stripe", "store-b", CancellationToken.None))
            .ShouldBeOfType<NotFoundObjectResult>();

        var fulfWebhook = new FulfilmentWebhookController(
            Mock.Of<IFulfilmentProviderManager>(),
            Mock.Of<IFulfilmentService>(),
            NullLogger<FulfilmentWebhookController>.Instance);
        (await fulfWebhook.HandleStoreScopedWebhook("shipbob", "store-b", CancellationToken.None))
            .ShouldBeOfType<NotFoundObjectResult>();
    }
}
