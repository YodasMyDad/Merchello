using System.Net;
using System.Reflection;
using Merchello.Controllers;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Security;

/// <summary>
/// C-02: the account portal CSRF check must trust split-origin SPAs that the host actually allows
/// (registered CORS policy with credentials, or the store Website URL) and same-host requests behind a
/// TLS-terminating proxy, while every mutating action still rejects requests without the custom header.
/// </summary>
public class PostAuditAccountCsrfTests
{
    private static readonly string[] KnownMutatingActions =
    [
        nameof(CustomerAccountApiController.UpdateProfile),
        nameof(CustomerAccountApiController.ResendMarketingConfirmation),
        nameof(CustomerAccountApiController.Reorder),
        nameof(CustomerAccountApiController.CreateAddress),
        nameof(CustomerAccountApiController.UpdateAddress),
        nameof(CustomerAccountApiController.SetDefaultAddress),
        nameof(CustomerAccountApiController.DeleteAddress),
        nameof(CustomerAccountApiController.CancelSubscription),
        nameof(CustomerAccountApiController.PauseSubscription),
        nameof(CustomerAccountApiController.ResumeSubscription),
        nameof(CustomerAccountApiController.CreateSubscriptionPortalSession),
        nameof(CustomerAccountApiController.CreateReturnRequest),
        nameof(CustomerAccountApiController.SubmitReturnTracking),
        nameof(CustomerAccountApiController.CancelReturn),
        nameof(CustomerAccountApiController.SignOut),
        nameof(CustomerAccountApiController.ChangePassword),
        nameof(CustomerAccountApiController.ConfirmEmail)
    ];

    private static readonly string[] KnownVaultMutatingActions =
    [
        nameof(StorefrontSavedPaymentMethodsController.CreateSetupSession),
        nameof(StorefrontSavedPaymentMethodsController.ConfirmSetup),
        nameof(StorefrontSavedPaymentMethodsController.SetDefault),
        nameof(StorefrontSavedPaymentMethodsController.Delete)
    ];

    public static TheoryData<string> MutatingActionNames()
    {
        var data = new TheoryData<string>();
        foreach (var action in GetMutatingActions(typeof(CustomerAccountApiController)))
        {
            data.Add(action.Name);
        }

        return data;
    }

    public static TheoryData<string> VaultMutatingActionNames()
    {
        var data = new TheoryData<string>();
        foreach (var action in GetMutatingActions(typeof(StorefrontSavedPaymentMethodsController)))
        {
            data.Add(action.Name);
        }

        return data;
    }

    [Fact]
    public void C02_MutatingActionDiscovery_FindsEveryKnownMutatingAction()
    {
        var discovered = GetMutatingActions(typeof(CustomerAccountApiController)).Select(m => m.Name).ToList();

        discovered.Count.ShouldBe(discovered.Distinct(StringComparer.Ordinal).Count(), "mutating action names must be unique so the theory can address each one");
        KnownMutatingActions.ShouldBeSubsetOf(discovered);

        var discoveredVault = GetMutatingActions(typeof(StorefrontSavedPaymentMethodsController)).Select(m => m.Name).ToList();
        discoveredVault.Count.ShouldBe(discoveredVault.Distinct(StringComparer.Ordinal).Count(), "vault mutating action names must be unique so the theory can address each one");
        KnownVaultMutatingActions.ShouldBeSubsetOf(discoveredVault);
    }

    [Theory]
    [MemberData(nameof(MutatingActionNames))]
    public async Task C02_EveryMutatingAction_WithoutCsrfHeader_Returns403_AndTouchesNoService(string actionName)
    {
        var harness = new AccountControllerHarness();
        var controller = harness.Create(withRateLimiter: true);
        SetHttpContext(controller, "https", "shop.example.com", origin: "https://shop.example.com", csrfHeader: null);

        var method = GetMutatingActions(typeof(CustomerAccountApiController)).Single(m => m.Name == actionName);
        var arguments = method.GetParameters().Select(BuildArgument).ToArray();
        var invocation = method.Invoke(controller, arguments).ShouldBeAssignableTo<Task<IActionResult>>();
        var result = await invocation!;

        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden, $"{actionName} must reject a request without X-Requested-With / X-Merchello-Csrf");
        if (actionName is nameof(CustomerAccountApiController.SignOut) or nameof(CustomerAccountApiController.ConfirmEmail))
        {
            // These authorize directly against IMemberManager, because they also serve members without a customer.
            harness.CustomerService.VerifyNoOtherCalls();
        }
        else
        {
            harness.CustomerService.Verify(s => s.GetByMemberKeyAsync(harness.MemberKey, It.IsAny<CancellationToken>()), Times.Once);
            harness.CustomerService.VerifyNoOtherCalls();
        }

        harness.AccountService.VerifyNoOtherCalls();
        harness.AddressService.VerifyNoOtherCalls();
        harness.SubscriptionService.VerifyNoOtherCalls();
        harness.SavedPaymentMethodService.VerifyNoOtherCalls();
        harness.DigitalProductService.VerifyNoOtherCalls();
        harness.CheckoutMemberService.VerifyNoOtherCalls();
        harness.RateLimiter.VerifyNoOtherCalls();
    }

    [Theory]
    [MemberData(nameof(VaultMutatingActionNames))]
    public async Task P0_01_EveryVaultMutatingAction_WithoutCsrfHeader_Returns403_AndTouchesNoServiceOrRateLimiter(string actionName)
    {
        var harness = new VaultControllerHarness();
        var controller = harness.Create(withRateLimiter: true);
        SetHttpContext(controller, "https", "shop.example.com", origin: "https://shop.example.com", csrfHeader: null);

        var method = GetMutatingActions(typeof(StorefrontSavedPaymentMethodsController)).Single(m => m.Name == actionName);
        var arguments = method.GetParameters().Select(BuildArgument).ToArray();
        var invocation = method.Invoke(controller, arguments).ShouldBeAssignableTo<Task<IActionResult>>();
        var result = await invocation!;

        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden, $"{actionName} must reject a request without X-Requested-With / X-Merchello-Csrf");
        harness.CustomerService.Verify(s => s.GetByMemberKeyAsync(harness.MemberKey, It.IsAny<CancellationToken>()), Times.Once);
        harness.CustomerService.VerifyNoOtherCalls();
        harness.SavedPaymentMethodService.VerifyNoOtherCalls();
        harness.PaymentProviderManager.VerifyNoOtherCalls();
        harness.RateLimiter.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task P0_01_VaultMutatingAction_RejectsUntrustedOrigin_AndAllowsTrustedCorsOriginWithCredentials()
    {
        using var services = BuildCorsServices(o => o.AddDefaultPolicy(p => p.WithOrigins("https://spa.example").AllowCredentials()));
        var corsProvider = services.GetRequiredService<ICorsPolicyProvider>();

        var harness = new VaultControllerHarness();
        var methodId = Guid.NewGuid();
        harness.SavedPaymentMethodService
            .Setup(s => s.GetCustomerPaymentMethodsAsync(harness.CustomerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SavedPaymentMethod { Id = methodId, CustomerId = harness.CustomerId, ProviderAlias = "stripe", ProviderMethodId = "pm_1", DisplayLabel = "Visa 4242" }]);
        harness.SavedPaymentMethodService
            .Setup(s => s.SetDefaultAsync(methodId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<SavedPaymentMethod> { ResultObject = new SavedPaymentMethod { Id = methodId, CustomerId = harness.CustomerId, IsDefault = true } });

        var untrustedController = harness.Create(corsPolicyProvider: corsProvider);
        SetHttpContext(untrustedController, "https", "api.example.com", origin: "https://evil.example", csrfHeader: "fetch", secFetchSite: "cross-site");
        var rejected = await untrustedController.SetDefault(methodId, CancellationToken.None);
        rejected.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        var trustedController = harness.Create(corsPolicyProvider: corsProvider);
        SetHttpContext(trustedController, "https", "api.example.com", origin: "https://spa.example", csrfHeader: "fetch", secFetchSite: "cross-site");
        var allowed = await trustedController.SetDefault(methodId, CancellationToken.None);
        allowed.ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task C02_CrossOriginAllowedByRegisteredDefaultCorsPolicyWithCredentials_IsAllowed()
    {
        using var services = BuildCorsServices(o => o.AddDefaultPolicy(p => p.WithOrigins("https://spa.example").AllowCredentials()));
        var harness = new AccountControllerHarness();
        var controller = harness.Create(corsPolicyProvider: services.GetRequiredService<ICorsPolicyProvider>());
        SetHttpContext(controller, "https", "api.example.com", origin: "https://spa.example", csrfHeader: "XMLHttpRequest", secFetchSite: "cross-site");

        var result = await controller.Reorder(Guid.NewGuid(), CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task C02_CrossOriginAllowedByEndpointNamedCorsPolicy_IsAllowed_AndNotTrustedWithoutThatMetadata()
    {
        using var services = BuildCorsServices(o => o.AddPolicy("spa", p => p.WithOrigins("https://named-spa.example").AllowCredentials()));
        var harness = new AccountControllerHarness();
        var corsPolicyProvider = services.GetRequiredService<ICorsPolicyProvider>();

        var controller = harness.Create(corsPolicyProvider: corsPolicyProvider);
        SetHttpContext(controller, "https", "api.example.com", origin: "https://named-spa.example", csrfHeader: "XMLHttpRequest", endpointMetadata: new EnableCorsAttribute("spa"));
        var withMetadata = await controller.Reorder(Guid.NewGuid(), CancellationToken.None);
        withMetadata.ShouldBeOfType<OkObjectResult>();

        var noMetadataController = harness.Create(corsPolicyProvider: corsPolicyProvider);
        SetHttpContext(noMetadataController, "https", "api.example.com", origin: "https://named-spa.example", csrfHeader: "XMLHttpRequest");
        var withoutMetadata = await noMetadataController.Reorder(Guid.NewGuid(), CancellationToken.None);
        withoutMetadata.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task C02_EndpointDisablingCors_DoesNotTrustDefaultPolicyOrigin()
    {
        using var services = BuildCorsServices(o => o.AddDefaultPolicy(p => p.WithOrigins("https://spa.example").AllowCredentials()));
        var harness = new AccountControllerHarness();
        var controller = harness.Create(corsPolicyProvider: services.GetRequiredService<ICorsPolicyProvider>());
        SetHttpContext(controller, "https", "api.example.com", origin: "https://spa.example", csrfHeader: "XMLHttpRequest", endpointMetadata: new DisableCorsAttribute());

        var result = await controller.Reorder(Guid.NewGuid(), CancellationToken.None);

        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Theory]
    [InlineData("https://www.shop.example", true)]
    [InlineData("https://www.shop.example:8443", false)]
    [InlineData("http://www.shop.example", false)]
    [InlineData("https://evil.example", false)]
    public async Task C02_OriginMatchingStoreWebsiteUrl_IsAllowed_OtherOriginsRejected(string origin, bool expectedAllowed)
    {
        var storeSettings = new Mock<IMerchelloStoreSettingsService>();
        storeSettings
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    Store = new StoreSettings { WebsiteUrl = "https://www.shop.example/" }
                }
            });
        var harness = new AccountControllerHarness();
        var controller = harness.Create(storeSettingsService: storeSettings.Object);
        SetHttpContext(controller, "https", "api.shop.example", origin: origin, csrfHeader: "XMLHttpRequest");

        var result = await controller.Reorder(Guid.NewGuid(), CancellationToken.None);

        AssertAllowed(result, expectedAllowed);
    }

    [Fact]
    public async Task C02_UnlistedCrossOrigin_IsRejected_EvenWithCorsAndWebsiteUrlConfigured()
    {
        using var services = BuildCorsServices(o => o.AddDefaultPolicy(p => p.WithOrigins("https://spa.example").AllowCredentials()));
        var storeSettings = new Mock<IMerchelloStoreSettingsService>();
        storeSettings
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings { Store = new StoreSettings { WebsiteUrl = "https://www.shop.example" } }
            });
        var harness = new AccountControllerHarness();
        var controller = harness.Create(storeSettingsService: storeSettings.Object, corsPolicyProvider: services.GetRequiredService<ICorsPolicyProvider>());
        SetHttpContext(controller, "https", "api.example.com", origin: "https://unlisted.example", csrfHeader: "XMLHttpRequest");

        var result = await controller.Reorder(Guid.NewGuid(), CancellationToken.None);

        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task C02_WildcardCorsPolicyWithoutCredentials_IsRejected()
    {
        using var services = BuildCorsServices(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin()));
        var harness = new AccountControllerHarness();
        var controller = harness.Create(corsPolicyProvider: services.GetRequiredService<ICorsPolicyProvider>());
        SetHttpContext(controller, "https", "api.example.com", origin: "https://anything.example", csrfHeader: "XMLHttpRequest");

        var result = await controller.Reorder(Guid.NewGuid(), CancellationToken.None);

        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task C02_ListedCorsOriginWithoutCredentials_IsRejected()
    {
        using var services = BuildCorsServices(o => o.AddDefaultPolicy(p => p.WithOrigins("https://spa.example")));
        var harness = new AccountControllerHarness();
        var controller = harness.Create(corsPolicyProvider: services.GetRequiredService<ICorsPolicyProvider>());
        SetHttpContext(controller, "https", "api.example.com", origin: "https://spa.example", csrfHeader: "XMLHttpRequest");

        var result = await controller.Reorder(Guid.NewGuid(), CancellationToken.None);

        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Theory]
    [InlineData("https://shop.test", null, true)]
    [InlineData("https://shop.test:8443", null, false)]
    [InlineData("null", null, false)]
    [InlineData(null, "https://shop.test/account", true)]
    [InlineData(null, "https://shop.test:8443/account", false)]
    public async Task C02_TlsTerminatingProxy_SameHostDefaultPorts_AllowedAcrossSchemes_ExplicitOtherPortRejected(
        string? origin,
        string? referer,
        bool expectedAllowed)
    {
        var harness = new AccountControllerHarness();
        var controller = harness.Create();
        SetHttpContext(controller, "http", "shop.test", origin: origin, csrfHeader: "XMLHttpRequest", referer: referer);

        var result = await controller.Reorder(Guid.NewGuid(), CancellationToken.None);

        AssertAllowed(result, expectedAllowed);
    }

    [Fact]
    public async Task C02_CrossSiteFetchWithoutOrigin_IsRejected()
    {
        var harness = new AccountControllerHarness();
        var controller = harness.Create();
        SetHttpContext(controller, "https", "shop.example.com", origin: null, csrfHeader: "XMLHttpRequest", secFetchSite: "cross-site");

        var result = await controller.Reorder(Guid.NewGuid(), CancellationToken.None);

        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    private static void AssertAllowed(IActionResult result, bool expectedAllowed)
    {
        if (expectedAllowed)
        {
            result.ShouldBeOfType<OkObjectResult>();
        }
        else
        {
            result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        }
    }

    private static IEnumerable<MethodInfo> GetMutatingActions(Type controllerType)
        => controllerType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes(inherit: true)
                .OfType<IActionHttpMethodProvider>()
                .SelectMany(p => p.HttpMethods)
                .Any(h => h is "POST" or "PUT" or "DELETE" or "PATCH"));

    private static object? BuildArgument(ParameterInfo parameter)
    {
        var type = parameter.ParameterType;
        if (type == typeof(CancellationToken))
        {
            return CancellationToken.None;
        }

        if (type == typeof(Guid))
        {
            return Guid.NewGuid();
        }

        if (type == typeof(string))
        {
            return "value";
        }

        if (type.IsValueType)
        {
            return Activator.CreateInstance(type);
        }

        if (type.GetConstructor(Type.EmptyTypes) != null)
        {
            return Activator.CreateInstance(type);
        }

        throw new InvalidOperationException(
            $"Cannot build an argument of type {type.FullName} for parameter '{parameter.Name}'; extend {nameof(BuildArgument)} so the action can be invoked.");
    }

    private static ServiceProvider BuildCorsServices(Action<CorsOptions> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCors(configure);
        return services.BuildServiceProvider();
    }

    private static void SetHttpContext(
        ControllerBase controller,
        string scheme,
        string host,
        string? origin,
        string? csrfHeader,
        string? referer = null,
        string? secFetchSite = null,
        object? endpointMetadata = null)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.20");
        httpContext.Request.Scheme = scheme;
        httpContext.Request.Host = new HostString(host);
        httpContext.Request.Method = HttpMethods.Post;

        if (origin != null)
        {
            httpContext.Request.Headers.Origin = origin;
        }

        if (csrfHeader != null)
        {
            httpContext.Request.Headers["X-Requested-With"] = csrfHeader;
        }

        if (referer != null)
        {
            httpContext.Request.Headers.Referer = referer;
        }

        if (secFetchSite != null)
        {
            httpContext.Request.Headers["Sec-Fetch-Site"] = secFetchSite;
        }

        if (endpointMetadata != null)
        {
            httpContext.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(endpointMetadata), "account-test"));
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    private sealed class AccountControllerHarness
    {
        public Guid MemberKey { get; } = Guid.NewGuid();
        public Guid CustomerId { get; } = Guid.NewGuid();
        public Mock<ICustomerService> CustomerService { get; } = new();
        public Mock<ICustomerAccountService> AccountService { get; } = new();
        public Mock<ICustomerAddressService> AddressService { get; } = new();
        public Mock<ISubscriptionService> SubscriptionService { get; } = new();
        public Mock<ISavedPaymentMethodService> SavedPaymentMethodService { get; } = new();
        public Mock<IDigitalProductService> DigitalProductService { get; } = new();
        public Mock<ICheckoutMemberService> CheckoutMemberService { get; } = new();
        public Mock<IRateLimiter> RateLimiter { get; } = new();

        public CustomerAccountApiController Create(
            IMerchelloStoreSettingsService? storeSettingsService = null,
            ICorsPolicyProvider? corsPolicyProvider = null,
            bool withRateLimiter = false)
        {
            var memberManager = new Mock<IMemberManager>();
            memberManager
                .Setup(m => m.GetCurrentMemberAsync())
                .ReturnsAsync(new MemberIdentityUser(1)
                {
                    Key = MemberKey,
                    Email = "buyer@example.com",
                    UserName = "buyer@example.com"
                });

            CustomerService
                .Setup(c => c.GetByMemberKeyAsync(MemberKey, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Customer { Id = CustomerId, MemberKey = MemberKey, Email = "buyer@example.com" });

            AccountService
                .Setup(a => a.ReorderAsync(CustomerId, It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CustomerReorderResultDto { Success = true, AddedItemCount = 1 });

            return new CustomerAccountApiController(
                memberManager.Object,
                CustomerService.Object,
                AccountService.Object,
                AddressService.Object,
                savedPaymentMethodService: SavedPaymentMethodService.Object,
                digitalProductService: DigitalProductService.Object,
                subscriptionService: SubscriptionService.Object,
                rateLimiter: withRateLimiter ? RateLimiter.Object : null,
                storeSettingsService: storeSettingsService,
                corsPolicyProvider: corsPolicyProvider,
                checkoutMemberService: CheckoutMemberService.Object);
        }
    }

    private sealed class VaultControllerHarness
    {
        public Guid MemberKey { get; } = Guid.NewGuid();
        public Guid CustomerId { get; } = Guid.NewGuid();
        public Mock<ICustomerService> CustomerService { get; } = new();
        public Mock<ISavedPaymentMethodService> SavedPaymentMethodService { get; } = new();
        public Mock<IPaymentProviderManager> PaymentProviderManager { get; } = new();
        public Mock<IRateLimiter> RateLimiter { get; } = new();

        public StorefrontSavedPaymentMethodsController Create(
            IMerchelloStoreSettingsService? storeSettingsService = null,
            ICorsPolicyProvider? corsPolicyProvider = null,
            bool withRateLimiter = false)
        {
            var memberManager = new Mock<IMemberManager>();
            memberManager
                .Setup(m => m.GetCurrentMemberAsync())
                .ReturnsAsync(new MemberIdentityUser(1)
                {
                    Key = MemberKey,
                    Email = "buyer@example.com",
                    UserName = "buyer@example.com"
                });

            CustomerService
                .Setup(c => c.GetByMemberKeyAsync(MemberKey, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Customer { Id = CustomerId, MemberKey = MemberKey, Email = "buyer@example.com" });

            return new StorefrontSavedPaymentMethodsController(
                SavedPaymentMethodService.Object,
                CustomerService.Object,
                PaymentProviderManager.Object,
                memberManager.Object,
                rateLimiter: withRateLimiter ? RateLimiter.Object : null,
                storeSettingsService: storeSettingsService,
                corsPolicyProvider: corsPolicyProvider);
        }
    }
}
