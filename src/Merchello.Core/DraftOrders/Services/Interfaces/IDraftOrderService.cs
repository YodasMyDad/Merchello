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
    /// Atomically releases any active temporary inventory hold on a draft order (idempotent).
    /// </summary>
    Task<bool> ReleaseInventoryHoldAsync(Guid draftOrderId, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Marks a draft order as completed and revokes its payment link after checkout payment settles.
    /// </summary>
    Task<bool> CompleteFromCheckoutAsync(Guid draftOrderId, Guid invoiceId, CancellationToken ct = default) =>
        Task.FromResult(false);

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
