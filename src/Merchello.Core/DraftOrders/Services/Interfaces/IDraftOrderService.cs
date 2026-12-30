using Merchello.Core.Accounting.Models;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.DraftOrders.Services.Interfaces;

public interface IDraftOrderService
{
    Task<CrudResult<DraftOrder>> CreateAsync(CreateDraftOrderDto dto, string? createdBy = null, CancellationToken ct = default);
    Task<CrudResult<DraftOrder>> UpdateAsync(Guid id, CreateDraftOrderDto dto, CancellationToken ct = default);
    Task<DraftOrder?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<DraftOrder?> GetByTokenAsync(string token, CancellationToken ct = default);
    Task<PaginatedList<DraftOrder>> QueryAsync(DraftOrderQueryParameters parameters, CancellationToken ct = default);
    Task<CrudResult<DraftPaymentLinkResultDto>> GeneratePaymentLinkAsync(GenerateDraftPaymentLinkParameters parameters, CancellationToken ct = default);
    Task<CrudResult<Invoice>> ConvertToInvoiceAsync(ConvertDraftOrderParameters parameters, CancellationToken ct = default);
    Task<CrudResult<DraftOrder>> CancelAsync(Guid id, CancellationToken ct = default);
    Task<int> ProcessExpirationsAsync(CancellationToken ct = default);
    Task<RenderedDocumentResult?> RenderQuotePdfAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Converts catalogue prices to the currency of a draft order, as saving them in it does. Fails when there is no exchange
    /// rate now.
    /// </summary>
    Task<CrudResult<ConvertDraftOrderPricesResultDto>> ConvertPricesAsync(
        ConvertPricesForDraftOrderParameters parameters,
        CancellationToken ct = default)
    {
        var res = new CrudResult<ConvertDraftOrderPricesResultDto>();
        res.AddErrorMessage("Converting prices for a draft order is not supported by this implementation.");
        return Task.FromResult(res);
    }

    /// <summary>
    /// Atomically releases any active temporary inventory hold on a draft order (idempotent).
    /// </summary>
    Task<bool> ReleaseInventoryHoldAsync(Guid draftOrderId, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Ends the temporary inventory hold of a draft order for an order that is being made. When the order is not made after
    /// all, give the answer to <see cref="RestoreInventoryHoldAsync"/>.
    /// </summary>
    /// <returns>The draft order as it was while it held the stock, or <c>null</c> when it held none.</returns>
    async Task<DraftOrder?> EndInventoryHoldAsync(Guid draftOrderId, CancellationToken ct = default)
    {
        await ReleaseInventoryHoldAsync(draftOrderId, ct);
        return null;
    }

    /// <summary>
    /// Holds the stock of a draft order again, until the same moment as before. Does nothing when somebody saved or ordered
    /// the draft order since its hold ended, or when the stock was sold.
    /// </summary>
    /// <param name="held">The answer of <see cref="EndInventoryHoldAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether the draft order holds its stock again.</returns>
    Task<bool> RestoreInventoryHoldAsync(DraftOrder held, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Marks a draft order as completed and revokes its payment link after checkout payment settles.
    /// </summary>
    Task<bool> CompleteFromCheckoutAsync(Guid draftOrderId, Guid invoiceId, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Classifies the payment state of the checkout invoice a draft order was converted into, so the payment link is
    /// never reused while that invoice is paid or a payment on it is still in progress.
    /// The default fails closed: any active converted invoice is reported as <see cref="DraftOrderCheckoutPaymentState.PaymentInProgress"/>.
    /// </summary>
    /// <param name="convertedInvoice">The draft's converted invoice (with payments loaded), or <c>null</c> when there is none.</param>
    DraftOrderCheckoutPaymentState GetConvertedInvoicePaymentState(Invoice? convertedInvoice) =>
        convertedInvoice is { IsDeleted: false, IsCancelled: false }
            ? DraftOrderCheckoutPaymentState.PaymentInProgress
            : DraftOrderCheckoutPaymentState.None;

    /// <summary>
    /// Deletes a non-completed draft order and releases any held inventory.
    /// </summary>
    Task<CrudResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var res = new CrudResult<bool>();
        res.AddErrorMessage("Draft order deletion is not supported by this implementation.");
        return Task.FromResult(res);
    }
}
