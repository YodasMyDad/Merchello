using System.Reflection;
using Asp.Versioning;
using Merchello.AI.DependencyInjection;
using Merchello.AI.EntityAdapters;
using Merchello.AI.Security;
using Merchello.Authorization;
using Merchello.Composers;
using Merchello.Controllers;
using Merchello.Core.Data.Handlers;
using Merchello.Core.Payments.Handlers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Presence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Moq;
using Shouldly;
using Swashbuckle.AspNetCore.SwaggerGen;
using Umbraco.AI.Core.EntityAdapter;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Web.Common.Filters;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>Not at the same time as other tests: some of these change the list of assemblies for the whole process.</summary>
[Collection("Integration Tests")]
public class StartupAndOpenApiTests
{
    [Fact]
    public void MerchelloApiControllerBase_EnforcesDedicatedMerchelloSectionPolicyAndCacheControl()
    {
        var type = typeof(MerchelloApiControllerBase);

        var authorize = type.GetCustomAttribute<AuthorizeAttribute>();
        authorize.ShouldNotBeNull();
        authorize.Policy.ShouldBe(MerchelloAuthorizationPolicies.SectionAccessMerchello);

        type.GetCustomAttribute<DisableBrowserCacheAttribute>().ShouldNotBeNull();

        var produces = type.GetCustomAttribute<ProducesAttribute>();
        produces.ShouldNotBeNull();
        produces.ContentTypes.ShouldContain("application/json");
    }

    [Fact]
    public void MerchelloPresenceHub_EnforcesDedicatedMerchelloSectionPolicy()
    {
        var authorize = typeof(MerchelloPresenceHub).GetCustomAttribute<AuthorizeAttribute>();
        authorize.ShouldNotBeNull();
        authorize.Policy.ShouldBe(MerchelloAuthorizationPolicies.SectionAccessMerchello);
    }

    [Fact]
    public void CustomOperationHandler_GeneratesDistinctOperationIdsForSameActionNameAcrossControllers()
    {
        var handler = new CustomOperationHandler(Options.Create(new ApiVersioningOptions()));

        var addressProvidersApi = CreateApiDescription(
            typeof(AddressLookupProvidersApiController),
            nameof(AddressLookupProvidersApiController.GetProviders),
            httpMethod: "GET",
            relativePath: "umbraco/api/v1/address-lookup-providers");

        var taxProvidersApi = CreateApiDescription(
            typeof(TaxProvidersApiController),
            nameof(TaxProvidersApiController.GetProviders),
            httpMethod: "GET",
            relativePath: "umbraco/api/v1/tax-providers");

        handler.CanHandle(addressProvidersApi).ShouldBeTrue();
        handler.CanHandle(taxProvidersApi).ShouldBeTrue();

        var addressOpId = handler.Handle(addressProvidersApi);
        var taxOpId = handler.Handle(taxProvidersApi);

        addressOpId.ShouldNotBeNullOrWhiteSpace();
        taxOpId.ShouldNotBeNullOrWhiteSpace();
        addressOpId.ShouldNotBe(taxOpId);
    }

    [Fact]
    public void AddMerchelloAI_IsIdempotentAndRegistersAuthorizerAndAllAdapters()
    {
        var services = new ServiceCollection();
        var adapterBuilder = new AIEntityAdapterCollectionBuilder();
        var builder = new Mock<IUmbracoBuilder>();
        builder.SetupGet(b => b.Services).Returns(services);
        builder.Setup(b => b.WithCollectionBuilder<AIEntityAdapterCollectionBuilder>()).Returns(adapterBuilder);

        builder.Object.AddMerchelloAI();
        var countAfterFirstCall = services.Count;

        builder.Object.AddMerchelloAI();
        var countAfterSecondCall = services.Count;

        countAfterSecondCall.ShouldBe(countAfterFirstCall);
        services.Any(s => s.ServiceType == typeof(IMerchelloAIToolAuthorizer)).ShouldBeTrue();

        adapterBuilder.Has<MerchelloProductEntityAdapter>().ShouldBeTrue();
        adapterBuilder.Has<MerchelloOrderEntityAdapter>().ShouldBeTrue();
        adapterBuilder.Has<MerchelloCustomerEntityAdapter>().ShouldBeTrue();
        adapterBuilder.Has<MerchelloDiscountEntityAdapter>().ShouldBeTrue();
        adapterBuilder.Has<MerchelloEmailEntityAdapter>().ShouldBeTrue();
        adapterBuilder.Has<MerchelloUpsellEntityAdapter>().ShouldBeTrue();
    }

    [Fact]
    public void BackofficeControllers_DoNotExposeClosedGenericPaginatedListResponsesThatCollideInOpenApi()
    {
        var controllers = typeof(MerchelloApiControllerBase).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && typeof(MerchelloApiControllerBase).IsAssignableFrom(t))
            .ToList();

        var collidingResponseTypes = new List<string>();
        foreach (var controller in controllers)
        {
            foreach (var method in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                foreach (var attr in method.GetCustomAttributes<ProducesResponseTypeAttribute>())
                {
                    if (attr.Type is { IsGenericType: true } type &&
                        type.GetGenericTypeDefinition() == typeof(Merchello.Core.Shared.Models.PaginatedList<>))
                    {
                        collidingResponseTypes.Add($"{controller.Name}.{method.Name} -> {type.Name}");
                    }
                }
            }
        }

        collidingResponseTypes.ShouldBeEmpty();
    }

    [Fact]
    public void S14_02_StartupAddMerchello_SingletonRegistrations_HaveZeroCaptiveScopedDependencies()
    {
        var services = AddMerchelloToNewServiceCollection();

        var scopedServiceTypes = services
            .Where(d => d.Lifetime == ServiceLifetime.Scoped)
            .Select(d => d.ServiceType)
            .ToHashSet();

        var captiveViolations = new List<string>();
        foreach (var descriptor in services.Where(d => d.Lifetime == ServiceLifetime.Singleton))
        {
            var implType = descriptor.ImplementationType;
            if (implType == null || implType.IsAbstract || implType.IsInterface)
            {
                continue;
            }

            var constructors = implType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            if (constructors.Length == 0)
            {
                continue;
            }

            // If at least one public constructor has zero captive scoped params, DI can select it cleanly;
            // flag singletons whose primary (greediest) constructor directly injects a Scoped service.
            var greediest = constructors.OrderByDescending(c => c.GetParameters().Length).First();
            foreach (var param in greediest.GetParameters())
            {
                var paramType = param.ParameterType;
                if (scopedServiceTypes.Contains(paramType))
                {
                    captiveViolations.Add(
                        $"Singleton {descriptor.ServiceType.Name} ({implType.Name}) directly injects Scoped service {paramType.Name}.");
                }
            }
        }

        captiveViolations.ShouldBeEmpty(string.Join(Environment.NewLine, captiveViolations));
    }

    [Fact]
    public void StartupAddMerchello_RunsBackofficeAccessHandlersBeforeAnyOtherStartupWork()
    {
        var services = AddMerchelloToNewServiceCollection();

        // Primary startup pass runs on UmbracoApplicationStartingNotification before Kestrel accepts traffic,
        // and UmbracoApplicationStartedNotification acts as a retry pass for any incomplete step.
        // Backoffice access handlers must run first in both queues.
        var startingHandlers = services
            .Where(d => d.ServiceType == typeof(INotificationAsyncHandler<UmbracoApplicationStartingNotification>))
            .Select(d => d.ImplementationType)
            .ToList();

        startingHandlers.ShouldContain(typeof(RunMerchMigration));
        startingHandlers.Take(2).ShouldBe(
        [
            typeof(EnsureAdminSectionAccessHandler),
            typeof(EnsureMerchelloPermissionsHandler)
        ]);

        var startedHandlers = services
            .Where(d => d.ServiceType == typeof(INotificationAsyncHandler<UmbracoApplicationStartedNotification>))
            .Select(d => d.ImplementationType)
            .ToList();

        startedHandlers.ShouldContain(typeof(RunMerchMigration));
        startedHandlers.Take(2).ShouldBe(
        [
            typeof(EnsureAdminSectionAccessHandler),
            typeof(EnsureMerchelloPermissionsHandler)
        ]);

        var stoppingHandlers = services
            .Where(d => d.ServiceType == typeof(INotificationAsyncHandler<UmbracoApplicationStoppingNotification>))
            .Select(d => d.ImplementationType)
            .ToList();

        stoppingHandlers.ShouldContain(typeof(ResetMerchelloStartupStateHandler));
    }

    [Fact]
    public async Task StartupStepGuard_WhenStepHangsPastTimeout_UnblocksAndAllowsSubsequentStepsToRun()
    {
        var logger = new Mock<ILogger>();
        var nextStepRan = false;

        // Simulate an Umbraco service call that ignores CancellationToken and hangs indefinitely.
        var hungResult = await StartupStepGuard.ExecuteAsync(
            "SimulatedHungStep",
            async _ =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10));
                return true;
            },
            logger.Object,
            CancellationToken.None,
            timeout: TimeSpan.FromMilliseconds(80));

        var nextResult = await StartupStepGuard.ExecuteAsync(
            "SubsequentStep",
            _ =>
            {
                nextStepRan = true;
                return Task.FromResult(true);
            },
            logger.Object,
            CancellationToken.None,
            timeout: TimeSpan.FromSeconds(5));

        hungResult.ShouldBeFalse();
        nextResult.ShouldBeTrue();
        nextStepRan.ShouldBeTrue();
    }

    [Fact]
    public async Task EnsureBuiltInPaymentProvidersHandler_SkipsWhenMigrationFailed_AndRunsWhenRetrySucceeds()
    {
        var providerManager = new Mock<IPaymentProviderManager>();
        providerManager.Setup(x => x.EnsureBuiltInProvidersAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var services = new ServiceCollection();
        services.AddSingleton(providerManager.Object);
        using var provider = services.BuildServiceProvider();

        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(x => x.Level).Returns(RuntimeLevel.Run);

        var startupState = new MerchelloStartupState();
        startupState.MarkMigrationFailed();

        var handler = new EnsureBuiltInPaymentProvidersHandler(
            provider,
            new Mock<ILogger<EnsureBuiltInPaymentProvidersHandler>>().Object,
            runtimeState.Object,
            startupState);

        await handler.HandleAsync(new UmbracoApplicationStartingNotification(RuntimeLevel.Run, false), CancellationToken.None);
        providerManager.Verify(x => x.EnsureBuiltInProvidersAsync(It.IsAny<CancellationToken>()), Times.Never);
        startupState.IsStepCompleted(EnsureBuiltInPaymentProvidersHandler.StepName).ShouldBeFalse();

        // Once the retry migration succeeds, the Started pass runs this step cleanly.
        startupState.MarkMigrationSucceeded();
        await handler.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
        providerManager.Verify(x => x.EnsureBuiltInProvidersAsync(It.IsAny<CancellationToken>()), Times.Once);
        startupState.IsStepCompleted(EnsureBuiltInPaymentProvidersHandler.StepName).ShouldBeTrue();
    }

    [Fact]
    public void MerchelloOperationSecurityFilter_WhenOperationAlreadyDeclares401And403_DoesNotThrowAndPreservesResponses()
    {
        IOperationFilter filter = new MerchelloOperationSecurityFilter();
        var apiDescription = CreateApiDescription(
            typeof(FulfilmentProvidersApiController),
            nameof(FulfilmentProvidersApiController.SimulateWebhook),
            httpMethod: "POST",
            relativePath: "umbraco/api/v1/fulfilment-providers/{id}/test/simulate-webhook");
        apiDescription.GroupName = Core.Constants.ApiName;

        var methodInfo = ((ControllerActionDescriptor)apiDescription.ActionDescriptor).MethodInfo;
        var context = new OperationFilterContext(
            apiDescription,
            Mock.Of<ISchemaGenerator>(),
            new SchemaRepository(),
            new OpenApiDocument(),
            methodInfo);

        var custom401 = new OpenApiResponse { Description = "Custom 401" };
        var custom403 = new OpenApiResponse { Description = "Custom 403" };
        var operation = new OpenApiOperation
        {
            Responses = new OpenApiResponses
            {
                ["200"] = new OpenApiResponse { Description = "OK" },
                ["401"] = custom401,
                ["403"] = custom403
            }
        };

        Should.NotThrow(() => filter.Apply(operation, context));

        operation.Responses.ShouldContainKey("401");
        operation.Responses["401"].ShouldBeSameAs(custom401);
        operation.Responses.ShouldContainKey("403");
        operation.Responses["403"].ShouldBeSameAs(custom403);
        operation.Security.ShouldNotBeNull();
        operation.Security.ShouldNotBeEmpty();
    }

    private static ServiceCollection AddMerchelloToNewServiceCollection()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var cacheRefreshers = new CacheRefresherCollectionBuilder();
        var contentFinders = new ContentFinderCollectionBuilder();
        contentFinders.Append<ContentFinderByUrlNew>();

        var builder = new Mock<IUmbracoBuilder>();
        builder.SetupGet(b => b.Services).Returns(services);
        builder.SetupGet(b => b.Config).Returns(config);
        builder.Setup(b => b.WithCollectionBuilder<CacheRefresherCollectionBuilder>()).Returns(cacheRefreshers);
        builder.Setup(b => b.WithCollectionBuilder<ContentFinderCollectionBuilder>()).Returns(contentFinders);

        var previousAssemblies = Merchello.Core.Shared.Reflection.AssemblyManager.Assemblies.ToList();
        try
        {
            builder.Object.AddMerchello();
        }
        finally
        {
            if (previousAssemblies.Count > 0)
            {
                Merchello.Core.Shared.Reflection.AssemblyManager.SetAssemblies(previousAssemblies);
            }
        }

        return services;
    }

    private static ApiDescription CreateApiDescription(
        Type controllerType,
        string actionName,
        string httpMethod,
        string relativePath)
    {
        var methodInfo = controllerType.GetMethod(actionName);
        methodInfo.ShouldNotBeNull($"Expected method '{actionName}' on '{controllerType.Name}'.");

        return new ApiDescription
        {
            HttpMethod = httpMethod,
            RelativePath = relativePath,
            ActionDescriptor = new ControllerActionDescriptor
            {
                ControllerTypeInfo = controllerType.GetTypeInfo(),
                ControllerName = controllerType.Name.Replace("Controller", string.Empty, StringComparison.Ordinal),
                ActionName = actionName,
                MethodInfo = methodInfo
            }
        };
    }
}
