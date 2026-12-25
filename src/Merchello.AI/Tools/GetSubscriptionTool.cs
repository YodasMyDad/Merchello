using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Retrieves read-only details for a recurring Merchello subscription including dunning state,
/// billing schedule, capabilities, and renewal invoice history.
/// Singleton-safe: resolves all scoped services inside <see cref="IServiceScopeFactory"/>.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetSubscription,
    "Get Merchello Subscription Details",
    ScopeId = MerchelloAIConstants.ToolScopes.OrdersRead,
    Tags = ["merchello", "subscriptions", "recurring", "billing", "orders"])]
public sealed class GetSubscriptionTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetSubscriptionArgs>
{
    public override string Description =>
        "Gets full read-only details for a Merchello recurring subscription by SubscriptionId, including status, billing cadence, pricing, dunning failures, provider capabilities, and renewal invoice history.";

    protected override string? DescribeInvocation(GetSubscriptionArgs args)
        => $"Loading Merchello subscription {args.SubscriptionId}";

    protected override async Task<object> ExecuteAsync(
        GetSubscriptionArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Orders.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Orders.Read);
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            args.StoreKey,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return resolvedStore.ErrorResult;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        if (args.SubscriptionId == Guid.Empty)
        {
            return MerchelloAIToolResults.InvalidArgument("subscriptionId must be a valid non-empty GUID.");
        }

        var subscriptionService = scope.ServiceProvider.GetService<ISubscriptionService>();
        if (subscriptionService is null)
        {
            return MerchelloAIToolResults.NotFound($"Subscription '{args.SubscriptionId}' was not found.");
        }

        var detail = await subscriptionService.GetDetailByIdAsync(args.SubscriptionId, cancellationToken);
        if (detail is null)
        {
            return MerchelloAIToolResults.NotFound($"Subscription '{args.SubscriptionId}' was not found.");
        }

        if (!await MerchelloAIToolResults.HasEntityStoreAccessAsync(scope.ServiceProvider, authorizer, detail.StoreId, cancellationToken))
        {
            return MerchelloAIToolResults.NotFound($"Subscription '{args.SubscriptionId}' was not found.");
        }

        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);

        return new
        {
            subscriptionId = detail.Id,
            withheld = MerchelloAIToolResults.GetWithheldCustomerNote(canReadCustomerPii),
            customerId = detail.CustomerId,
            customerEmail = MerchelloAIOutputSanitizer.FormatCustomerEmail(detail.CustomerEmail, canReadCustomerPii),
            customerName = canReadCustomerPii ? MerchelloAIOutputSanitizer.WrapText(detail.CustomerName) : null,
            productId = detail.ProductId,
            productName = MerchelloAIOutputSanitizer.WrapText(detail.ProductName),
            productSku = MerchelloAIOutputSanitizer.WrapText(detail.ProductSku),
            isDigitalProduct = detail.IsDigitalProduct,
            planName = MerchelloAIOutputSanitizer.WrapText(detail.PlanName),
            paymentProviderAlias = detail.PaymentProviderAlias,
            status = detail.Status.ToString(),
            statusLabel = detail.StatusLabel,
            billingInterval = detail.BillingInterval.ToString(),
            billingIntervalCount = detail.BillingIntervalCount,
            amount = detail.Amount,
            currencyCode = detail.CurrencyCode,
            amountInStoreCurrency = detail.AmountInStoreCurrency,
            quantity = detail.Quantity,
            hasTrial = detail.HasTrial,
            trialEndsAtUtc = detail.TrialEndsAt,
            currentPeriodStartUtc = detail.CurrentPeriodStart,
            currentPeriodEndUtc = detail.CurrentPeriodEnd,
            nextBillingDateUtc = detail.NextBillingDate,
            cancelAtPeriodEnd = detail.CancelAtPeriodEnd,
            cancelledAtUtc = detail.CancelledAt,
            endedAtUtc = detail.EndedAt,
            cancellationReason = MerchelloAIOutputSanitizer.WrapText(detail.CancellationReason),
            isPaused = detail.IsPaused,
            pausedAtUtc = detail.PausedAt,
            resumeAtUtc = detail.ResumeAt,
            paymentFailureCount = detail.PaymentFailureCount,
            lastPaymentFailedAtUtc = detail.LastPaymentFailedAtUtc,
            lastPaymentFailureReason = MerchelloAIOutputSanitizer.WrapText(detail.LastPaymentFailureReason),
            capabilities = detail.Capabilities,
            dateCreatedUtc = detail.DateCreated,
            dateUpdatedUtc = detail.DateUpdated,
            invoices = detail.Invoices.Select(inv => new
            {
                id = inv.Id,
                invoiceId = inv.InvoiceId,
                invoiceNumber = inv.InvoiceNumber,
                total = inv.Total,
                currencyCode = inv.CurrencyCode,
                periodStartUtc = inv.PeriodStart,
                periodEndUtc = inv.PeriodEnd,
                dateCreatedUtc = inv.DateCreated
            }).ToList()
        };
    }
}
