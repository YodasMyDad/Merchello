using System.Reflection;
using System.Text.Json.Nodes;
using Merchello.AI.Security;
using Merchello.Automate.Actions.Base;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Base;
using Merchello.Automate.Triggers.Customers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.AI.Core.EntityAdapter;
using Umbraco.AI.Core.Tools;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Actions.Middleware;
using Umbraco.Automate.Core.Security;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Audit;

public class AuditCompanionAndUcpRegressionTests
{
    private static readonly Type[] DisallowedScopedServicePrefixes = [];

    [Fact]
    public void MerchelloAI_AllAdaptersAndTools_AreSingletonSafe_NoDirectScopedMerchelloServices()
    {
        var aiAssembly = typeof(MerchelloAIToolAuthorizer).Assembly;
        var singletonTypes = aiAssembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface &&
                (typeof(IAIEntityAdapter).IsAssignableFrom(t) || typeof(IAITool).IsAssignableFrom(t)))
            .ToList();

        singletonTypes.Count.ShouldBeGreaterThanOrEqualTo(30);

        foreach (var type in singletonTypes)
        {
            foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            {
                foreach (var param in ctor.GetParameters())
                {
                    var pType = param.ParameterType;
                    var ns = pType.Namespace ?? string.Empty;
                    if (ns.StartsWith("Merchello.Core.", StringComparison.Ordinal) &&
                        pType.IsInterface &&
                        pType != typeof(IMerchelloAIToolAuthorizer))
                    {
                        Assert.Fail(
                            $"Singleton {type.Name} injects scoped Merchello.Core service '{pType.Name}' directly instead of resolving via IServiceScopeFactory.");
                    }
                }
            }
        }
    }

    [Fact]
    public async Task MerchelloAI_ToolAuthorizer_FailsClosedOnMissingOrUnauthorizedActiveStore()
    {
        var restrictedStore = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "vip-eu",
            DisplayName = "VIP EU",
            IsActive = true
        };

        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        userMock.SetupGet(u => u.Username).Returns("editor");

        var securityMock = new Mock<IBackOfficeSecurity>();
        securityMock.SetupGet(s => s.CurrentUser).Returns(userMock.Object);

        var accessorMock = new Mock<IBackOfficeSecurityAccessor>();
        accessorMock.SetupGet(a => a.BackOfficeSecurity).Returns(securityMock.Object);

        var permissionEvaluator = new Mock<IMerchelloPermissionEvaluator>();
        permissionEvaluator.Setup(e => e.HasStoreAccess(userMock.Object, restrictedStore)).Returns(false);

        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore.Setup(m => m.GetStoreByIdAsync(restrictedStore.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(restrictedStore);
        multiStore.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((MerchelloStore?)null);

        var storeContext = new Mock<IStoreContext>();
        storeContext.SetupGet(s => s.CurrentStoreId).Returns(restrictedStore.Id);

        var authorizer = new MerchelloAIToolAuthorizer(
            accessorMock.Object,
            permissionEvaluator.Object,
            multiStore.Object,
            storeContext.Object);

        // Passing Guid.Empty resolves the active store and denies unauthorized user (fail-closed)
        (await authorizer.HasStoreAccessAsync(Guid.Empty)).ShouldBeFalse();
        // Missing store also fails closed
        (await authorizer.HasStoreAccessAsync(Guid.NewGuid())).ShouldBeFalse();
    }

    [Fact]
    public void MerchelloAutomate_AllTriggersAndActions_AreSingletonSafe_AndPrivacySafe()
    {
        var automateAssembly = typeof(MerchelloAutomateAuthorizationMiddleware).Assembly;
        var triggerAndActionTypes = automateAssembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface &&
                (typeof(IAction).IsAssignableFrom(t) ||
                 t.BaseType is { IsGenericType: true } bt &&
                 bt.GetGenericTypeDefinition().Name.StartsWith("MerchelloNotificationTriggerBase", StringComparison.Ordinal)))
            .ToList();

        triggerAndActionTypes.Count.ShouldBeGreaterThan(50);

        foreach (var type in triggerAndActionTypes)
        {
            foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            {
                foreach (var param in ctor.GetParameters())
                {
                    var pType = param.ParameterType;
                    var ns = pType.Namespace ?? string.Empty;
                    if (ns.StartsWith("Merchello.Core.", StringComparison.Ordinal) &&
                        pType.IsInterface &&
                        pType != typeof(IStoreContext))
                    {
                        Assert.Fail(
                            $"Singleton {type.Name} injects scoped Merchello.Core service '{pType.Name}' directly instead of resolving via IServiceScopeFactory.");
                    }
                }
            }
        }

        // CustomerErasedTriggerOutput MUST remain strictly zero-PII
        var erasedPropNames = typeof(CustomerErasedTriggerOutput)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToList();
        erasedPropNames.ShouldNotContain(n => n.Contains("Email", StringComparison.OrdinalIgnoreCase));
        erasedPropNames.ShouldNotContain(n => n.Contains("Name", StringComparison.OrdinalIgnoreCase));
        erasedPropNames.ShouldNotContain(n => n.Contains("Phone", StringComparison.OrdinalIgnoreCase));
        erasedPropNames.ShouldNotContain(n => n.Contains("Address", StringComparison.OrdinalIgnoreCase));

        // DigitalProductDeliveredTriggerOutput MUST NOT expose signed HMAC tokens/URLs
        var digitalOutputType = automateAssembly.GetTypes()
            .Single(t => t.Name == "DigitalProductDeliveredTriggerOutput");
        var digitalPropNames = digitalOutputType
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToList();
        digitalPropNames.ShouldNotContain(n => n.Contains("Token", StringComparison.OrdinalIgnoreCase));
        digitalPropNames.ShouldNotContain(n => n.Contains("DownloadUrl", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MerchelloAutomate_AuthorizationMiddleware_DeniesUnauthorizedStoreId()
    {
        var restrictedStoreId = Guid.NewGuid();
        var serviceAccount = Mock.Of<IUser>();

        var authorizerMock = new Mock<IMerchelloAutomateAuthorizer>();
        authorizerMock
            .Setup(a => a.AuthorizeActionAsync(
                It.IsAny<ActionContext>(),
                It.IsAny<IReadOnlyList<string>>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Success);
        authorizerMock
            .Setup(a => a.ResolveServiceAccountAsync(It.IsAny<ActionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(serviceAccount);
        authorizerMock
            .Setup(a => a.AuthorizeStoreAccessAsync(serviceAccount, restrictedStoreId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AutomationAuthorizationResult.Fail("Store access denied."));

        var middleware = new MerchelloAutomateAuthorizationMiddleware(authorizerMock.Object);

        var nextCalled = false;
        var dummyAction = Mock.Of<IAction>(a => a.Alias == "merchello.orders.cancel");
        var context = new ActionContext
        {
            AutomationId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            StepId = Guid.NewGuid(),
            Action = dummyAction,
            ActionAlias = "merchello.orders.cancel",
            Settings = new Dictionary<string, object?> { ["StoreId"] = restrictedStoreId.ToString() }
        };

        var result = await middleware.ApplyAsync(
            context,
            (_, _) =>
            {
                nextCalled = true;
                return Task.FromResult(ActionResult.Success());
            },
            CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        nextCalled.ShouldBeFalse();
    }

    [Fact]
    public void UcpOrderMapper_GrossPricedInvoice_DoesNotDoubleTax_AndEmitsPaymentFeeAsFee()
    {
        var currencyService = new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));
        var mapper = new UcpOrderMapper(currencyService);

        // Gross £19.99 product (embedded 20% VAT = £3.33, net £16.66) + £1.50 payment fee = £21.49 total
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = "INV-UCP-GROSS-1",
            CurrencyCode = "GBP",
            SubTotal = 19.99m,
            Discount = 0m,
            Tax = 3.33m,
            Total = 21.49m,
            PricesIncludeTax = true,
            Orders =
            [
                new Order
                {
                    Id = Guid.NewGuid(),
                    ShippingCost = 0m,
                    LineItems =
                    [
                        new LineItem
                        {
                            Id = Guid.NewGuid(),
                            Name = "Gross Tee",
                            Sku = "TEE-1",
                            LineItemType = LineItemType.Product,
                            Quantity = 1,
                            Amount = 19.99m,
                            IsTaxable = true,
                            TaxRate = 20m
                        },
                        new LineItem
                        {
                            Id = Guid.NewGuid(),
                            Name = "Card Surcharge",
                            Sku = "PAYMENT-FEE",
                            LineItemType = LineItemType.PaymentFee,
                            Quantity = 1,
                            Amount = 1.50m,
                            IsTaxable = false
                        }
                    ]
                }
            ]
        };

        var ucpOrder = mapper.MapInvoiceToUcpOrder(invoice, "2026-08-25", "https://shop.test");
        var totals = ucpOrder["totals"]!.AsArray();

        long GetAmount(string type) => totals
            .Where(t => t?["type"]?.GetValue<string>() == type)
            .Sum(t => t!["amount"]!.GetValue<long>());

        var totalMinor = GetAmount("total");
        var nonTotalSum = totals
            .Where(t => t?["type"]?.GetValue<string>() != "total")
            .Sum(t => t!["amount"]!.GetValue<long>());

        totalMinor.ShouldBe(2149L);
        GetAmount("fee").ShouldBe(150L);
        GetAmount("tax").ShouldBe(333L);
        // Critical UCP invariant: sum of non-total buckets MUST equal total (no double-counting VAT!)
        nonTotalSum.ShouldBe(totalMinor);
    }
}
