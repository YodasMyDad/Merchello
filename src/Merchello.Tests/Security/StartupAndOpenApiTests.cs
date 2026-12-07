using System.Reflection;
using Merchello.AI.DependencyInjection;
using Merchello.AI.EntityAdapters;
using Merchello.AI.Security;
using Merchello.Authorization;
using Merchello.Controllers;
using Merchello.Presence;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.AI.Core.EntityAdapter;
using Umbraco.Cms.Core.DependencyInjection;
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
    public void AddMerchelloHostIntegration_RegistersBackOfficeAndStorefrontOpenApiDocuments()
    {
        var startupText = StartupSourceReader.ReadAllRegistrationSources();

        startupText.ShouldContain("AddBackOfficeOpenApiDocument(Core.Constants.ApiName");
        startupText.ShouldContain(".WithBackOfficeAuthentication()");
        startupText.ShouldContain("AddBackOfficeOpenApiDocument(Core.Constants.StorefrontApiName");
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
}
