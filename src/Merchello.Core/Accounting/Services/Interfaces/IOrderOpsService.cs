using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Accounting.Services.Interfaces;

/// <summary>
/// Companion service for Order Ops Cockpit operations: invoice tags, archiving,
/// dynamic filter options, bulk order actions, email delivery logs, resending order emails,
/// and duplicating orders to draft orders.
/// </summary>
public interface IOrderOpsService
{
    /// <summary>
    /// Gets distinct invoice tags in the active store scope for autocomplete chips.
    /// </summary>
    Task<List<string>> GetAllInvoiceTagsAsync(
        string? search = null,
        int limit = 50,
        CancellationToken ct = default);

    /// <summary>
    /// Gets store-scoped dynamic filter options (channels, source types, currencies,
    /// warehouses, custom statuses, payment providers, and tags) for the Orders List.
    /// </summary>
    Task<OrderFilterOptionsDto> GetOrderFilterOptionsAsync(CancellationToken ct = default);

    /// <summary>
    /// Replaces tags on a single invoice/order.
    /// </summary>
    Task<CrudResult<List<string>>> UpdateInvoiceTagsAsync(
        UpdateInvoiceTagsParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Archives or unarchives a single invoice/order.
    /// </summary>
    Task<CrudResult<Invoice>> SetInvoiceArchivedAsync(
        SetInvoiceArchivedParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Bulk adds and/or removes tags across selected invoices (up to 200 per batch).
    /// </summary>
    Task<CrudResult<BulkOrderActionResultDto>> BulkUpdateTagsAsync(
        BulkOrderTagsParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Bulk archives or unarchives selected invoices (up to 200 per batch).
    /// </summary>
    Task<CrudResult<BulkOrderActionResultDto>> BulkSetArchivedAsync(
        BulkOrderArchiveParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Bulk fulfills all remaining unfulfilled items on selected invoices (up to 200 per batch).
    /// </summary>
    Task<CrudResult<BulkOrderActionResultDto>> BulkFulfillAsync(
        BulkOrderFulfillParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Bulk captures authorized payments on selected invoices (up to 200 per batch).
    /// </summary>
    Task<CrudResult<BulkOrderActionResultDto>> BulkCaptureAsync(
        BulkOrderCaptureParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Bulk assigns or clears a custom order sub-status on selected invoices (up to 200 per batch).
    /// </summary>
    Task<CrudResult<BulkOrderActionResultDto>> BulkAssignCustomStatusAsync(
        BulkOrderCustomStatusParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Bulk cancels selected invoices with a required reason (up to 200 per batch).
    /// </summary>
    Task<CrudResult<BulkOrderActionResultDto>> BulkCancelAsync(
        BulkOrderCancelParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Gets outbound email delivery log entries associated with an invoice
    /// (covering invoice, order, shipment, payment, and return notifications).
    /// </summary>
    Task<List<OrderEmailDeliveryDto>> GetInvoiceEmailDeliveriesAsync(
        Guid invoiceId,
        CancellationToken ct = default);

    /// <summary>
    /// Re-queues and attempts inline delivery of a transactional order email
    /// (Order Confirmation, Invoice/Payment Receipt, or Shipping Confirmation).
    /// </summary>
    Task<CrudResult<ResendOrderEmailResultDto>> ResendOrderEmailAsync(
        ResendOrderEmailParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Duplicates an existing invoice/order into a new editable Draft Order
    /// pre-populated with customer, addresses, currency, tax settings, and line items.
    /// </summary>
    Task<CrudResult<DraftOrder>> DuplicateOrderToDraftAsync(
        DuplicateOrderToDraftParameters parameters,
        CancellationToken ct = default);
}
