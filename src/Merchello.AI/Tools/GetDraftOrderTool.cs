using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Retrieves full read-only details for a Merchello draft order or B2B quote.
/// Never exposes raw payment link tokens.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetDraftOrder,
    "Get Merchello Draft Order",
    ScopeId = MerchelloAIConstants.ToolScopes.OrdersRead,
    Tags = ["merchello", "draft-orders", "quotes", "orders", "b2b"])]
public sealed class GetDraftOrderTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetDraftOrderArgs>
{
    public override string Description =>
        "Gets details, line items, totals, inventory reservation status, and conversion status for a Merchello draft order or quote by DraftOrderId.";

    protected override string? DescribeInvocation(GetDraftOrderArgs args)
        => $"Loading Merchello draft order {args.DraftOrderId}";

    protected override async Task<object> ExecuteAsync(
        GetDraftOrderArgs args,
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

        if (args.DraftOrderId == Guid.Empty)
        {
            return MerchelloAIToolResults.InvalidArgument("draftOrderId must be a valid non-empty GUID.");
        }

        var draftOrderService = scope.ServiceProvider.GetRequiredService<IDraftOrderService>();
        var draft = await draftOrderService.GetByIdAsync(args.DraftOrderId, cancellationToken);
        if (draft is null)
        {
            return MerchelloAIToolResults.NotFound($"Draft order '{args.DraftOrderId}' was not found.");
        }

        if (!await MerchelloAIToolResults.HasEntityStoreAccessAsync(scope.ServiceProvider, authorizer, draft.StoreId, cancellationToken))
        {
            return MerchelloAIToolResults.NotFound($"Draft order '{args.DraftOrderId}' was not found.");
        }

        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);

        return new
        {
            draftOrderId = draft.Id,
            withheld = MerchelloAIToolResults.GetWithheldCustomerNote(canReadCustomerPii),
            draftNumber = draft.DraftNumber,
            status = draft.Status.ToString(),
            customerId = draft.CustomerId,
            customerEmail = MerchelloAIOutputSanitizer.FormatCustomerEmail(draft.CustomerEmail, canReadCustomerPii),
            currencyCode = draft.CurrencyCode,
            taxExempt = draft.TaxExempt,
            subTotal = draft.SubTotal,
            discountAmount = draft.DiscountAmount,
            shippingAmount = draft.ShippingAmount,
            tax = draft.Tax,
            total = draft.Total,
            reserveInventory = draft.ReserveInventory,
            reserveInventoryUntilUtc = draft.ReserveInventoryUntilUtc,
            hasActivePaymentLink = !string.IsNullOrWhiteSpace(draft.PaymentLinkToken) &&
                (!draft.PaymentLinkExpiresAtUtc.HasValue || draft.PaymentLinkExpiresAtUtc.Value > DateTime.UtcNow),
            paymentLinkExpiresAtUtc = draft.PaymentLinkExpiresAtUtc,
            convertedInvoiceId = draft.ConvertedInvoiceId,
            purchaseOrder = MerchelloAIOutputSanitizer.WrapText(draft.PurchaseOrder),
            notes = MerchelloAIOutputSanitizer.WrapText(draft.Notes),
            dateCreatedUtc = draft.DateCreated,
            dateUpdatedUtc = draft.DateUpdated,
            lineItems = draft.LineItems.OrderBy(li => li.SortOrder).Select(li => new
            {
                lineItemId = li.Id,
                productId = li.ProductId,
                sku = MerchelloAIOutputSanitizer.WrapText(li.Sku),
                name = MerchelloAIOutputSanitizer.WrapText(li.Name),
                quantity = li.Quantity,
                unitPrice = li.UnitPrice,
                isTaxable = li.IsTaxable,
                taxRate = li.TaxRate
            }).ToList()
        };
    }
}
