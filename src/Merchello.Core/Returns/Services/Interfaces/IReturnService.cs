using Merchello.Core.Returns.Dtos;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Returns.Services.Interfaces;

/// <summary>
/// Service for managing Return Merchandise Authorizations (RMAs), return reasons,
/// item-level inspection/restocking, and refund/store-credit/exchange settlement.
/// </summary>
public interface IReturnService
{
    Task<CrudResult<Return>> CreateReturnRequestAsync(
        CreateReturnRequestParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<Return>> ApproveReturnAsync(
        ApproveReturnParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<Return>> RejectReturnAsync(
        RejectReturnParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<Return>> MarkReturnInTransitAsync(
        MarkReturnInTransitParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<Return>> ReceiveReturnAsync(
        ReceiveReturnParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<Return>> ProcessRefundAsync(
        ProcessReturnRefundParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<Return>> RestockItemsAsync(
        RestockReturnItemsParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<Return>> CancelReturnAsync(
        CancelReturnParameters parameters,
        CancellationToken cancellationToken = default);

    Task<Return?> GetReturnAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    Task<Return?> GetReturnByRmaNumberAsync(
        string rmaNumber,
        CancellationToken cancellationToken = default);

    Task<List<Return>> GetReturnsForInvoiceAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);

    Task<List<Return>> GetReturnsForCustomerAsync(
        Guid customerId,
        CancellationToken cancellationToken = default);

    Task<PaginatedList<Return>> QueryReturnsAsync(
        ReturnQueryParameters parameters,
        CancellationToken cancellationToken = default);

    Task<List<ReturnReason>> GetReturnReasonsAsync(
        bool activeOnly = true,
        CancellationToken cancellationToken = default);

    Task<CrudResult<ReturnReason>> CreateReturnReasonAsync(
        CreateReturnReasonParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<ReturnReason>> UpdateReturnReasonAsync(
        UpdateReturnReasonParameters parameters,
        CancellationToken cancellationToken = default);

    Task<CrudResult<bool>> DeleteReturnReasonAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    Task<bool> CanReturnLineItemAsync(
        Guid invoiceId,
        Guid lineItemId,
        int requestedQuantity,
        CancellationToken cancellationToken = default);

    Task<ReturnEligibility> GetReturnEligibilityAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);

    Task EnsureDefaultReturnReasonsAsync(
        CancellationToken cancellationToken = default);

    string GenerateRmaNumber();

    /// <summary>
    /// Evaluates return eligibility with explicit self-service vs backoffice policy rules.
    /// </summary>
    Task<ReturnEligibility> GetReturnEligibilityAsync(
        GetReturnEligibilityParameters parameters,
        CancellationToken cancellationToken = default)
        => GetReturnEligibilityAsync(parameters.InvoiceId, cancellationToken);

    /// <summary>
    /// Atomically updates the display order of return reasons in the active store scope.
    /// </summary>
    Task<CrudResult<bool>> ReorderReturnReasonsAsync(
        List<Guid> orderedIds,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new CrudResult<bool> { ResultObject = false });

    /// <summary>
    /// Returns aggregate RMA KPI counts and totals for the active store scope.
    /// </summary>
    Task<ReturnSummaryStats> GetReturnStatsAsync(
        CancellationToken cancellationToken = default)
        => Task.FromResult(new ReturnSummaryStats());

    /// <summary>
    /// Updates internal staff notes on an existing return.
    /// </summary>
    Task<CrudResult<Return>> UpdateReturnNotesAsync(
        UpdateReturnNotesParameters parameters,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new CrudResult<Return>());

    /// <summary>
    /// The refunds that <see cref="ProcessRefundAsync"/> would make with the same parameters: what the gateways refund by
    /// themselves, and what staff have to pay back by hand. Nothing is sent or saved.
    /// </summary>
    Task<CrudResult<ReturnRefundPreviewDto>> PreviewRefundAsync(
        ProcessReturnRefundParameters parameters,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("PreviewRefundAsync is not implemented by this IReturnService implementation.");

    /// <summary>
    /// How far the refund of a return has come, or null when there is no such return.
    /// </summary>
    Task<ReturnRefundProgress?> GetRefundProgressAsync(
        Guid returnId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<ReturnRefundProgress?>(null);

    /// <summary>
    /// Builds a store-scoped <see cref="ReturnDetailDto"/> including refundable payments, customer store credit accounts,
    /// exchange invoice number, warehouse names, and store RMA policy defaults.
    /// </summary>
    Task<ReturnDetailDto> BuildReturnDetailDtoAsync(
        Return ret,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("BuildReturnDetailDtoAsync is not implemented by this IReturnService implementation.");
}
