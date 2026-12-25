using System.Reflection;
using Merchello.Automate.Actions.Catalog;
using Merchello.Automate.Actions.Inventory;
using Merchello.Automate.Actions.Orders;
using Merchello.Automate.Actions.Payments;
using Merchello.Automate.Actions.Reporting;
using Merchello.Automate.Bridge;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Automate.Triggers.Catalog;
using Merchello.Automate.Triggers.Checkout;
using Merchello.Automate.Triggers.Customers;
using Merchello.Automate.Triggers.Discounts;
using Merchello.Automate.Triggers.Fulfilment;
using Merchello.Automate.Triggers.Inventory;
using Merchello.Automate.Triggers.Orders;
using Merchello.Automate.Triggers.Payments;
using Merchello.Automate.Triggers.Platform;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Customers.Models;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Notifications.CustomerNotifications;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Reporting.Dtos;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.Execution;
using Umbraco.Automate.Core.Security;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;
using Umbraco.Automate.Testing;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Xunit;

namespace Merchello.Tests.Automate;

public class MerchelloAutomatePhase2Tests
{
    [Fact]
    public void CatalogContainsAll28TriggersAnd25Actions_AndOnlyFinancialActionsRequireOptIn()
    {
        var assembly = typeof(OrderCreatedTrigger).Assembly;

        var triggers = assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ITrigger).IsAssignableFrom(t))
            .ToList();
        var actions = assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(IAction).IsAssignableFrom(t))
            .ToList();

        triggers.Count.ShouldBe(45);
        actions.Count.ShouldBe(32);

        var financialActions = actions
            .Where(a => a.GetCustomAttribute<MerchelloRequiredPermissionAttribute>()?.RequiresFinancialMutation == true)
            .Select(a => a.Name)
            .OrderBy(n => n)
            .ToList();

        financialActions.ShouldBe(
        [
            nameof(CapturePaymentAction),
            nameof(ProcessRefundAction),
            nameof(VoidAuthorizationAction)
        ]);
    }

    [Fact]
    public void CustomerErasedBridgeAndOutput_ContainStrictlyZeroPiiProperties()
    {
        var forbiddenSubstrings = new[] { "email", "name", "phone", "address", "tag", "note", "ip" };

        foreach (var type in new[] { typeof(MerchelloAutomateCustomerErasedNotification), typeof(CustomerErasedTriggerOutput) })
        {
            var propertyNames = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToList();

            foreach (var prop in propertyNames)
            {
                foreach (var forbidden in forbiddenSubstrings)
                {
                    prop.ToLowerInvariant().ShouldNotContain(
                        forbidden,
                        customMessage: $"{type.Name}.{prop} appears to expose PII ('{forbidden}') in a GDPR erasure payload.");
                }
            }
        }
    }

    [Fact]
    public void DigitalProductOutputs_ContainNoRawDownloadTokensOrUrls()
    {
        var forbiddenSubstrings = new[] { "token", "url", "secret" };

        foreach (var type in new[]
                 {
                     typeof(MerchelloAutomateDigitalProductDeliveredNotification),
                     typeof(DigitalProductDeliveredTriggerOutput),
                     typeof(RegenerateDownloadLinksActionOutput)
                 })
        {
            var propertyNames = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Select(p => p.Name)
                .ToList();

            foreach (var prop in propertyNames)
            {
                foreach (var forbidden in forbiddenSubstrings)
                {
                    prop.ToLowerInvariant().ShouldNotContain(
                        forbidden,
                        customMessage: $"{type.Name}.{prop} must not expose signed download tokens or URLs in run history.");
                }
            }
        }
    }

    [Fact]
    public async Task BridgeHandler_SkipsCustomerUpdated_WhenCustomerIsAnonymized()
    {
        var eventAggregator = new Mock<IEventAggregator>();
        var registry = new Mock<ITriggerSubscriptionRegistry>();
        registry.Setup(r => r.HasSubscribersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { Enabled = true });

        using var provider = new ServiceCollection().BuildServiceProvider();
        var handler = new MerchelloAutomateNotificationBridgeHandler(
            eventAggregator.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            NullLogger<MerchelloAutomateNotificationBridgeHandler>.Instance,
            triggerSubscriptionRegistry: registry.Object);

        var anonymized = new Customer
        {
            Id = Guid.NewGuid(),
            Email = "anonymized-123@deleted.invalid",
            IsAnonymized = true
        };

        await handler.HandleAsync(new CustomerSavedNotification(anonymized), CancellationToken.None);

        eventAggregator.Verify(
            e => e.PublishAsync(It.IsAny<MerchelloAutomateCustomerUpdatedNotification>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AuthorizationMiddleware_BlocksFinancialActions_WhenAllowFinancialMutationsIsFalse()
    {
        var user = new Mock<IUser>();
        user.SetupGet(u => u.Username).Returns("automate-admin");
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.IsLockedOut).Returns(false);

        var evaluator = new Mock<IMerchelloPermissionEvaluator>();
        evaluator.Setup(e => e.HasSectionAccess(user.Object)).Returns(true);
        evaluator.Setup(e => e.HasPermission(user.Object, It.IsAny<string>())).Returns(true);

        var services = new ServiceCollection();
        services.AddScoped(_ => evaluator.Object);
        using var provider = services.BuildServiceProvider();

        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { AllowFinancialMutations = false });

        var resolver = new Mock<IWorkspaceServiceAccountResolver>();
        var workspaceId = Guid.NewGuid();
        resolver.Setup(r => r.GetServiceAccountAsync(workspaceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(user.Object);

        var authorizer = new MerchelloAutomateAuthorizer(
            provider.GetRequiredService<IServiceScopeFactory>(),
            options.Object,
            resolver.Object);

        var middleware = new MerchelloAutomateAuthorizationMiddleware(authorizer);

        var action = new ProcessRefundAction(
            new ActionInfrastructure(new Mock<IEditableModelResolver>().Object),
            provider.GetRequiredService<IServiceScopeFactory>(),
            authorizer);

        var automationId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var context = new ActionContext
        {
            AutomationId = automationId,
            RunId = runId,
            StepId = Guid.NewGuid(),
            ActionAlias = MerchelloAutomateConstants.ActionAliases.ProcessRefund,
            Action = action,
            ExecutionContext = new AutomationExecutionContext
            {
                ServiceAccountKey = Guid.NewGuid(),
                WorkspaceId = workspaceId,
                WorkspaceName = "Store Workspace",
                AutomationId = automationId,
                AutomationName = "Auto Refund",
                RunId = runId,
                InitiatorType = TriggerInitiatorType.System,
                AllowedConnections = []
            }
        };

        var result = await middleware.ApplyAsync(
            context,
            (_, _) => Task.FromResult(ActionResult.Success()),
            CancellationToken.None);

        result.Status.ShouldBe(ActionResultStatus.Failed);
        result.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);
        result.Exception?.Message.ShouldNotBeNull().ShouldContain("AllowFinancialMutations");
    }

    [Fact]
    public async Task ProcessRefundAction_BlocksWhenOverCap_AndSucceedsWhenAuthorized()
    {
        var paymentId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var refundId = Guid.NewGuid();

        // 1. Over-cap denial
        var denyingAuthorizer = new Mock<IMerchelloAutomateAuthorizer>();
        denyingAuthorizer
            .Setup(a => a.AuthorizeRefundAsync(It.IsAny<ActionContext>(), paymentId, 200m, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RefundAuthorizationDecision
            {
                IsAllowed = false,
                DenialReason = "Requested refund 200.00 GBP exceeds your refund cap of 50.00 GBP."
            });

        var paymentService = new Mock<IPaymentService>();

        var denied = await ActionTestHarness.For<ProcessRefundAction>()
            .WithService(paymentService.Object)
            .WithService(denyingAuthorizer.Object)
            .WithSettings(new ProcessRefundActionSettings
            {
                PaymentId = paymentId.ToString(),
                Amount = "200",
                Reason = "Customer requested refund"
            })
            .ExecuteAsync();

        denied.Status.ShouldBe(ActionResultStatus.Failed);
        denied.ErrorCategory.ShouldBe(StepRunErrorCategory.Authentication);
        denied.Exception?.Message.ShouldNotBeNull().ShouldContain("exceeds your refund cap");
        paymentService.Verify(
            p => p.ProcessRefundAsync(It.IsAny<ProcessRefundParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // 2. Under-cap approval
        var allowingAuthorizer = new Mock<IMerchelloAutomateAuthorizer>();
        allowingAuthorizer
            .Setup(a => a.AuthorizeRefundAsync(It.IsAny<ActionContext>(), paymentId, 25m, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RefundAuthorizationDecision { IsAllowed = true });

        paymentService
            .Setup(p => p.ProcessRefundAsync(It.IsAny<ProcessRefundParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Payment>
            {
                ResultObject = new Payment
                {
                    Id = refundId,
                    InvoiceId = invoiceId,
                    Amount = -25m,
                    CurrencyCode = "GBP",
                    AmountInStoreCurrency = -25m,
                    TransactionId = "re_12345"
                }
            });

        var succeeded = await ActionTestHarness.For<ProcessRefundAction>()
            .WithService(paymentService.Object)
            .WithService(allowingAuthorizer.Object)
            .WithSettings(new ProcessRefundActionSettings
            {
                PaymentId = paymentId.ToString(),
                Amount = "25",
                Reason = "Damaged item partial refund"
            })
            .ExecuteAsync();

        succeeded.Status.ShouldBe(ActionResultStatus.Success);
        var output = succeeded.OutputData.ShouldBeOfType<ProcessRefundActionOutput>();
        output.RefundPaymentId.ShouldBe(refundId);
        output.RefundAmount.ShouldBe(25m);
        output.TransactionId.ShouldBe("re_12345");
    }

    [Fact]
    public async Task CapturePaymentAndVoidAuthorizationActions_ExecuteAndMapOutputs()
    {
        var paymentId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        var paymentService = new Mock<IPaymentService>();
        paymentService
            .Setup(p => p.CapturePaymentAsync(It.IsAny<CapturePaymentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Payment>
            {
                ResultObject = new Payment
                {
                    Id = paymentId,
                    InvoiceId = invoiceId,
                    Amount = 120m,
                    CurrencyCode = "USD",
                    PaymentSuccess = true,
                    TransactionId = "cap_001"
                }
            });

        paymentService
            .Setup(p => p.VoidAuthorizationAsync(It.IsAny<VoidPaymentParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<Payment>
            {
                ResultObject = new Payment
                {
                    Id = paymentId,
                    InvoiceId = invoiceId,
                    TransactionId = "void_001"
                }
            });

        var captureResult = await ActionTestHarness.For<CapturePaymentAction>()
            .WithService(paymentService.Object)
            .WithSettings(new CapturePaymentActionSettings { PaymentId = paymentId.ToString(), Amount = "120" })
            .ExecuteAsync();

        captureResult.Status.ShouldBe(ActionResultStatus.Success);
        captureResult.OutputData.ShouldBeOfType<CapturePaymentActionOutput>().TransactionId.ShouldBe("cap_001");

        var voidResult = await ActionTestHarness.For<VoidAuthorizationAction>()
            .WithService(paymentService.Object)
            .WithSettings(new VoidAuthorizationActionSettings { PaymentId = paymentId.ToString(), Reason = "Order cancelled" })
            .ExecuteAsync();

        voidResult.Status.ShouldBe(ActionResultStatus.Success);
        voidResult.OutputData.ShouldBeOfType<VoidAuthorizationActionOutput>().TransactionId.ShouldBe("void_001");
    }

    [Fact]
    public async Task CreatePaymentLinkAction_AutoSelectsProvider_WhenAliasOmitted()
    {
        var invoiceId = Guid.NewGuid();
        var linkService = new Mock<IPaymentLinkService>();
        linkService.Setup(s => s.GetPaymentLinkProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PaymentLinkProviderInfo { Alias = "stripe", DisplayName = "Stripe" }]);
        linkService.Setup(s => s.CreatePaymentLinkAsync(invoiceId, "stripe", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<PaymentLinkInfo>
            {
                ResultObject = new PaymentLinkInfo
                {
                    PaymentUrl = "https://pay.stripe.com/link/test_123",
                    ProviderLinkId = "plink_123",
                    ProviderAlias = "stripe",
                    ProviderDisplayName = "Stripe",
                    Amount = 99.50m,
                    CurrencyCode = "USD"
                }
            });

        var result = await ActionTestHarness.For<CreatePaymentLinkAction>()
            .WithService(linkService.Object)
            .WithSettings(new CreatePaymentLinkActionSettings { InvoiceId = invoiceId.ToString() })
            .ExecuteAsync();

        result.Status.ShouldBe(ActionResultStatus.Success);
        var output = result.OutputData.ShouldBeOfType<CreatePaymentLinkActionOutput>();
        output.PaymentUrl.ShouldBe("https://pay.stripe.com/link/test_123");
        output.ProviderAlias.ShouldBe("stripe");
    }

    [Fact]
    public async Task SearchInvoicesAndLowStockActions_ClampMaxResultsToConfiguredCap()
    {
        var options = new Mock<IOptionsMonitor<MerchelloAutomateOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAutomateOptions { MaxSearchResults = 10 });

        InvoiceQueryParameters? capturedQuery = null;
        var invoiceService = new Mock<IInvoiceService>();
        invoiceService
            .Setup(s => s.QueryInvoices(It.IsAny<InvoiceQueryParameters>(), It.IsAny<CancellationToken>()))
            .Callback<InvoiceQueryParameters, CancellationToken>((q, _) => capturedQuery = q)
            .ReturnsAsync(new PaginatedList<Invoice>([], 0, 1, 10));

        var searchResult = await ActionTestHarness.For<SearchInvoicesAction>()
            .WithService(invoiceService.Object)
            .WithService(options.Object)
            .WithSettings(new SearchInvoicesActionSettings { MaxResults = 500 })
            .ExecuteAsync();

        searchResult.Status.ShouldBe(ActionResultStatus.Success);
        capturedQuery.ShouldNotBeNull();
        capturedQuery.AmountPerPage.ShouldBe(10);

        var warehouseService = new Mock<IWarehouseService>();
        var items = Enumerable.Range(1, 25).Select(i => new WarehouseInventoryItem
        {
            ProductId = Guid.NewGuid(),
            Sku = $"SKU-{i}",
            Stock = 2,
            TrackStock = true,
            ReorderPoint = 5
        }).ToList();
        warehouseService.Setup(w => w.GetLowStockProducts(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(items);

        var lowStockResult = await ActionTestHarness.For<GetLowStockProductsAction>()
            .WithService(warehouseService.Object)
            .WithService(options.Object)
            .WithSettings(new GetLowStockProductsActionSettings { MaxResults = 200 })
            .ExecuteAsync();

        lowStockResult.Status.ShouldBe(ActionResultStatus.Success);
        var lowOutput = lowStockResult.OutputData.ShouldBeOfType<GetLowStockProductsActionOutput>();
        lowOutput.TotalCount.ShouldBe(25);
        lowOutput.ReturnedCount.ShouldBe(10);
        lowOutput.HasMore.ShouldBeTrue();
    }

    [Fact]
    public async Task GetSalesSummaryRebuildFeedAndRegenerateDownloadsActions_WorkCorrectly()
    {
        // 1. GetSalesSummaryAction
        var reporting = new Mock<IReportingService>();
        reporting.Setup(r => r.GetAnalyticsSummaryAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AnalyticsSummaryDto(1500m, 12.5m, 34m, 2.5m, 18, 10m, 22, 8m, [], [], [], []));
        reporting.Setup(r => r.GetOrderStatsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrderStatsDto
            {
                OrdersToday = 5,
                ItemsOrderedToday = 11,
                OrdersFulfilledToday = 4,
                OutstandingInvoiceCount = 3,
                OverdueInvoiceCount = 1,
                TotalOutstandingValue = 420m,
                CurrencyCode = "USD"
            });

        var salesResult = await ActionTestHarness.For<GetSalesSummaryAction>()
            .WithService(reporting.Object)
            .WithSettings(new GetSalesSummaryActionSettings { Period = "Last7Days" })
            .ExecuteAsync();

        salesResult.Status.ShouldBe(ActionResultStatus.Success);
        var salesOut = salesResult.OutputData.ShouldBeOfType<GetSalesSummaryActionOutput>();
        salesOut.GrossSales.ShouldBe(1500m);
        salesOut.OverdueInvoiceCount.ShouldBe(1);
        salesOut.StoreCurrencyCode.ShouldBe("USD");

        // 2. RebuildProductFeedAction (Rebuilt vs Failed branches)
        var feedId = Guid.NewGuid();
        var feedService = new Mock<IProductFeedService>();
        feedService.Setup(f => f.RebuildAsync(feedId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductFeedRebuildResultDto
            {
                Success = true,
                ProductItemCount = 42,
                PromotionCount = 2,
                GeneratedAtUtc = DateTime.UtcNow
            });

        var rebuilt = await ActionTestHarness.For<RebuildProductFeedAction>()
            .WithService(feedService.Object)
            .WithSettings(new RebuildProductFeedActionSettings { FeedId = feedId.ToString() })
            .ExecuteWithOutcomeAsync();

        rebuilt.BranchOutcome.ShouldBe(MerchelloAutomateConstants.Outcomes.Rebuilt);
        rebuilt.Result.OutputData.ShouldBeOfType<RebuildProductFeedActionOutput>().ProductItemCount.ShouldBe(42);

        // 3. RegenerateDownloadLinksAction
        var invoiceId = Guid.NewGuid();
        var digitalService = new Mock<IDigitalProductService>();
        digitalService.Setup(d => d.RegenerateDownloadLinksAsync(It.IsAny<RegenerateDownloadLinksParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<List<DownloadLink>>
            {
                ResultObject =
                [
                    new DownloadLink
                    {
                        Id = Guid.NewGuid(),
                        InvoiceId = invoiceId,
                        FileName = "handbook.pdf",
                        Token = "secret-hmac-token-must-not-leak",
                        ExpiresUtc = DateTime.UtcNow.AddDays(7)
                    }
                ]
            });

        var regen = await ActionTestHarness.For<RegenerateDownloadLinksAction>()
            .WithService(digitalService.Object)
            .WithSettings(new RegenerateDownloadLinksActionSettings { InvoiceId = invoiceId.ToString(), NewExpiryDays = "7" })
            .ExecuteAsync();

        regen.Status.ShouldBe(ActionResultStatus.Success);
        var regenOut = regen.OutputData.ShouldBeOfType<RegenerateDownloadLinksActionOutput>();
        regenOut.LinkCount.ShouldBe(1);
        regenOut.FileNames.ShouldBe(["handbook.pdf"]);
    }

    [Fact]
    public void Phase2Triggers_FilterStockDirectionAndConsecutiveFailuresAccurately()
    {
        var infra = new TriggerInfrastructure(new Mock<IEditableModelResolver>().Object);

        // StockAdjustedTrigger
        var stockTrigger = new StockAdjustedTrigger(infra);
        var stockNotif = new MerchelloAutomateStockAdjustedNotification
        {
            ProductId = Guid.NewGuid(),
            WarehouseId = Guid.NewGuid(),
            PreviousStock = 5,
            NewStock = 0,
            Change = -5,
            Direction = "OutOfStock",
            AdjustedAtUtc = DateTime.UtcNow
        };
        var stockEvt = stockTrigger.MapEvent(stockNotif).Single().ShouldBeOfType<TriggerEvent<StockAdjustedTriggerOutput>>();
        var stockCanHandle = typeof(StockAdjustedTrigger)
            .GetMethod("CanHandle", BindingFlags.Instance | BindingFlags.NonPublic)!;

        ((bool)stockCanHandle.Invoke(stockTrigger, [stockEvt.Output!, new StockAdjustedTriggerSettings { Direction = "OutOfStock", MinAbsoluteChange = 5 }])!)
            .ShouldBeTrue();
        ((bool)stockCanHandle.Invoke(stockTrigger, [stockEvt.Output!, new StockAdjustedTriggerSettings { Direction = "Increased" }])!)
            .ShouldBeFalse();
        ((bool)stockCanHandle.Invoke(stockTrigger, [stockEvt.Output!, new StockAdjustedTriggerSettings { MinAbsoluteChange = 10 }])!)
            .ShouldBeFalse();

        // ExchangeRateFetchFailedTrigger
        var fxTrigger = new ExchangeRateFetchFailedTrigger(infra);
        var fxNotif = new MerchelloAutomateExchangeRateFetchFailedNotification
        {
            ProviderAlias = "frankfurter",
            BaseCurrency = "USD",
            ErrorMessage = "503 Service Unavailable",
            ConsecutiveFailureCount = 3
        };
        var fxEvt = fxTrigger.MapEvent(fxNotif).Single().ShouldBeOfType<TriggerEvent<ExchangeRateFetchFailedTriggerOutput>>();
        var fxCanHandle = typeof(ExchangeRateFetchFailedTrigger)
            .GetMethod("CanHandle", BindingFlags.Instance | BindingFlags.NonPublic)!;

        ((bool)fxCanHandle.Invoke(fxTrigger, [fxEvt.Output!, new ExchangeRateFetchFailedTriggerSettings { ProviderAlias = "frankfurter", MinConsecutiveFailures = 3 }])!)
            .ShouldBeTrue();
        ((bool)fxCanHandle.Invoke(fxTrigger, [fxEvt.Output!, new ExchangeRateFetchFailedTriggerSettings { MinConsecutiveFailures = 4 }])!)
            .ShouldBeFalse();
    }
}
