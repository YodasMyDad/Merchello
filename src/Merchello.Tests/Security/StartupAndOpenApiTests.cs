using System.Reflection;
using Asp.Versioning;
using Merchello.AI.DependencyInjection;
using Merchello.AI.EntityAdapters;
using Merchello.AI.Security;
using Merchello.Authorization;
using Merchello.Composers;
using Merchello.Controllers;
using Merchello.Core.Data.Handlers;
using Merchello.Presence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.EntityAdapter;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Web.Common.Filters;
using Xunit;

namespace Merchello.Tests.Security;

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

        // Umbraco runs these handlers one after another in registration order while the site is already
        // serving requests. Every Merchello backoffice API answers 403 until the Administrators group has
        // the section, so the grant must not queue behind the migration, seeding or backfills.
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
