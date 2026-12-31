using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Returns.Extensions;
using Merchello.Core.Returns.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Retrieves read-only details for a Merchello Return Merchandise Authorization (RMA).
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetReturn,
    "Get Merchello Return Details",
    ScopeId = MerchelloAIConstants.ToolScopes.OrdersRead,
    Tags = ["merchello", "returns", "rma", "orders"])]
public sealed class GetReturnTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetReturnArgs>
{
    public override string Description =>
        "Gets full read-only details for a Merchello return (RMA) by ReturnId, including RMA number, status, return type, tracking, inspected line items, restocking status, and refund/store-credit/exchange settlement details.";

    protected override string? DescribeInvocation(GetReturnArgs args)
        => $"Loading Merchello return {args.ReturnId}";

    protected override async Task<object> ExecuteAsync(
        GetReturnArgs args,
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

        if (args.ReturnId == Guid.Empty)
        {
            return MerchelloAIToolResults.InvalidArgument("returnId must be a valid non-empty GUID.");
        }

        var returnService = scope.ServiceProvider.GetRequiredService<IReturnService>();
        var ret = await returnService.GetReturnAsync(args.ReturnId, cancellationToken);
        if (ret is null)
        {
            return MerchelloAIToolResults.NotFound($"Return '{args.ReturnId}' was not found.");
        }

        if (!await MerchelloAIToolResults.HasEntityStoreAccessAsync(scope.ServiceProvider, authorizer, ret.StoreId, cancellationToken))
        {
            return MerchelloAIToolResults.NotFound($"Return '{args.ReturnId}' was not found.");
        }

        var canReadCustomerPii = authorizer.HasPermission(MerchelloPermissions.Customers.Read);

        return new
        {
            returnId = ret.Id,
            withheld = MerchelloAIToolResults.GetWithheldCustomerNote(canReadCustomerPii),
            rmaNumber = ret.RmaNumber,
            invoiceId = ret.InvoiceId,
            invoiceNumber = ret.Invoice?.InvoiceNumber,
            orderId = ret.OrderId,
            customerId = ret.CustomerId,
            customerEmail = MerchelloAIOutputSanitizer.FormatCustomerEmail(ret.Invoice?.BillingAddress?.Email, canReadCustomerPii),
            status = ret.Status.ToString(),
            statusLabel = ret.Status.GetStatusLabel(),
            returnType = ret.ReturnType.ToString(),
            returnTypeLabel = ret.ReturnType.GetReturnTypeLabel(),
            currencyCode = ret.CurrencyCode,
            refundAmount = ret.RefundAmount,
            restockingFee = ret.RestockingFee,
            refundAmountInStoreCurrency = ret.RefundAmountInStoreCurrency,
            refundPaymentId = ret.RefundPaymentId,
            giftCardId = ret.GiftCardId,
            exchangeInvoiceId = ret.ExchangeInvoiceId,
            carrier = MerchelloAIOutputSanitizer.WrapText(ret.Carrier),
            trackingNumber = MerchelloAIOutputSanitizer.WrapText(ret.TrackingNumber),
            approvedBy = MerchelloAIOutputSanitizer.WrapText(ret.ApprovedBy),
            rejectionReason = MerchelloAIOutputSanitizer.WrapText(ret.RejectionReason),
            cancellationReason = MerchelloAIOutputSanitizer.WrapText(ret.CancellationReason),
            customerNotes = MerchelloAIOutputSanitizer.WrapText(ret.CustomerNotes),
            staffNotes = MerchelloAIOutputSanitizer.WrapText(ret.StaffNotes),
            dateRequestedUtc = ret.DateRequested,
            dateApprovedUtc = ret.DateApproved,
            dateRejectedUtc = ret.DateRejected,
            dateInTransitUtc = ret.DateInTransit,
            dateReceivedUtc = ret.DateReceived,
            dateCompletedUtc = ret.DateCompleted,
            dateCancelledUtc = ret.DateCancelled,
            lineItems = (ret.LineItems ?? []).Select(li => new
            {
                id = li.Id,
                originalLineItemId = li.OriginalLineItemId,
                productId = li.ProductId,
                sku = MerchelloAIOutputSanitizer.WrapText(li.Sku),
                name = MerchelloAIOutputSanitizer.WrapText(li.Name),
                quantityRequested = li.QuantityRequested,
                quantityReceived = li.QuantityReceived,
                quantityRestocked = li.QuantityRestocked,
                unitPrice = li.UnitPrice,
                refundAmount = li.RefundAmount,
                condition = li.Condition.ToString(),
                shouldRestock = li.ShouldRestock,
                reasonName = MerchelloAIOutputSanitizer.WrapText(li.ReturnReason?.Name),
                customerComments = MerchelloAIOutputSanitizer.WrapText(li.CustomerComments)
            }).ToList()
        };
    }
}
