using Asp.Versioning;
using FluentValidation;
using Merchello.Authorization;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Accounting.Validators;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Reporting.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.AddressLookup.Services.Parameters;
using Merchello.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class OrdersApiController(
    IPaymentService paymentService,
    IInvoiceService invoiceService,
    IInvoiceEditService invoiceEditService,
    ICustomerService customerService,
    IFulfilmentSubmissionService fulfilmentSubmissionService,
    IShipmentService shipmentService,
    IReportingService reportingService,
    IStatementService statementService,
    IProductService productService,
    IAddressLookupService addressLookupService,
    IOrdersDtoMapper ordersDtoMapper,
    IOrdersRequestMapper ordersRequestMapper,
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
    IOrderDocumentRenderer? orderDocumentRenderer = null,
    IOrderExportRenderer? orderExportRenderer = null,
    Merchello.Core.Checkout.Services.Interfaces.ICustomLineItemFileService? customLineItemFileService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IOrderOpsService? orderOpsService = null,
    IOrderHoldService? orderHoldService = null) : MerchelloApiControllerBase
{
    internal const int MaxBatchPrintInvoiceIds = 200;
    internal const int MaxBatchExportInvoiceIds = 1000;
    internal const int MaxBulkBatchSize = 200;

    /// <summary>
    /// Get paginated list of orders/invoices
    /// </summary>
    [HttpGet("orders")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<OrderPageDto>(StatusCodes.Status200OK)]
    public async Task<OrderPageDto> GetOrders([FromQuery] OrderQueryDto query, CancellationToken ct)
    {
        var parameters = ordersRequestMapper.MapInvoiceQuery(query);

        // Execute query using service with real DB paging
        var result = await invoiceService.QueryInvoices(parameters, ct);

        // Map to DTOs
        var items = result.Items.Select(ordersDtoMapper.MapToListItem).ToList();

        // Populate store badges when multiple stores exist so All Stores views clearly identify each order's store
        if (multiStoreService != null && items.Count > 0)
        {
            var stores = await multiStoreService.GetAllStoresAsync(includeInactive: true, ct);
            if (stores.Count > 1)
            {
                var storeById = stores.ToDictionary(s => s.Id);
                var defaultStore = stores.FirstOrDefault(s => s.IsDefault) ?? stores[0];
                foreach (var item in items)
                {
                    var owner = item.StoreId.HasValue && storeById.TryGetValue(item.StoreId.Value, out var matched)
                        ? matched
                        : defaultStore;
                    item.StoreKey = owner.StoreKey;
                    item.StoreName = !string.IsNullOrWhiteSpace(owner.DisplayName)
                        ? owner.DisplayName
                        : (!string.IsNullOrWhiteSpace(owner.StoreName) ? owner.StoreName : owner.StoreKey);
                }
            }
        }

        // Batch-check credit limits for account customers
        var customerIds = result.Items
            .Where(i => i.CustomerId != Guid.Empty)
            .Select(i => i.CustomerId)
            .Distinct()
            .ToList();

        if (customerIds.Count > 0)
        {
            var customers = await customerService.GetByIdsAsync(customerIds, ct);
            var creditCustomers = customers
                .Where(c => c.HasAccountTerms && c.CreditLimit.HasValue)
                .ToList();

            if (creditCustomers.Count > 0)
            {
                var balances = await statementService.GetOutstandingBalancesAsync(
                    creditCustomers.Select(c => c.Id),
                    ct);
                var exceededIds = balances
                    .Where(kvp => kvp.Value.CreditLimitExceeded)
                    .Select(kvp => kvp.Key)
                    .ToHashSet();

                var invoiceCustomerMap = result.Items.ToDictionary(i => i.Id, i => i.CustomerId);
                foreach (var item in items)
                {
                    if (invoiceCustomerMap.TryGetValue(item.Id, out var custId) && exceededIds.Contains(custId))
                        item.CreditLimitExceeded = true;
                }
            }
        }

        return new OrderPageDto
        {
            Items = items,
            Page = result.PageIndex,
            PageSize = query.PageSize,
            TotalItems = result.TotalItems,
            TotalPages = result.TotalPages
        };
    }

    /// <summary>
    /// Get order statistics for today
    /// </summary>
    [HttpGet("orders/stats")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersReadOrReportsRead)]
    [ProducesResponseType<OrderStatsDto>(StatusCodes.Status200OK)]
    public async Task<OrderStatsDto> GetOrderStats(CancellationToken ct)
    {
        return await reportingService.GetOrderStatsAsync(ct);
    }

    /// <summary>
    /// Get dashboard statistics with monthly metrics and percentage changes
    /// </summary>
    [HttpGet("orders/dashboard-stats")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersReadOrReportsRead)]
    [ProducesResponseType<DashboardStatsDto>(StatusCodes.Status200OK)]
    public async Task<DashboardStatsDto> GetDashboardStats(CancellationToken ct)
    {
        return await reportingService.GetDashboardStatsAsync(ct);
    }

    private const int MaxExportDateRangeDays = 730;

    /// <summary>
    /// Export orders within a date range for CSV generation
    /// </summary>
    [HttpPost("orders/export")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersExport)]
    [ProducesResponseType<List<OrderExportItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ExportOrders(
        [FromBody] ExportOrderDto request,
        CancellationToken cancellationToken)
    {
        if (request.FromDate > request.ToDate)
        {
            return BadRequest("From date must be before or equal to To date");
        }

        if ((request.ToDate.Date - request.FromDate.Date).TotalDays > MaxExportDateRangeDays)
        {
            return BadRequest($"Export date range cannot exceed {MaxExportDateRangeDays} days.");
        }

        try
        {
            return Ok(await reportingService.GetOrdersForExportAsync(
                request.FromDate,
                request.ToDate,
                cancellationToken));
        }
        catch (OrderExportTooLargeException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Get order/invoice details by ID
    /// </summary>
    [HttpGet("orders/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<OrderDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrder(Guid id, CancellationToken ct)
    {
        var invoice = await invoiceService.GetInvoiceAsync(id, ct);

        if (invoice == null || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            return NotFound();
        }

        // Lookup shipping option names for delivery method display
        var shippingOptionIds = invoice.Orders?.Select(o => o.ShippingOptionId).Distinct().ToList() ?? [];
        var shippingOptionNames = await invoiceService.GetShippingOptionNamesAsync(shippingOptionIds, ct);

        // Lookup product images for line items
        var productIds = invoice.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct() ?? [];
        var productImages = await productService.GetProductImagesAsync(productIds, ct);

        var detail = await ordersDtoMapper.MapToDetailAsync(invoice, shippingOptionNames, productImages, ct);

        // Get customer order count by billing email
        var billingEmail = invoice.BillingAddress?.Email;
        if (!string.IsNullOrWhiteSpace(billingEmail))
        {
            detail.CustomerOrderCount = await invoiceService.GetInvoiceCountByBillingEmailAsync(billingEmail, ct);
        }

        // Populate customer account terms and credit limit status
        if (invoice.CustomerId != Guid.Empty)
        {
            var customer = await customerService.GetByIdAsync(invoice.CustomerId, ct);
            if (customer != null)
            {
                detail.HasAccountTerms = customer.HasAccountTerms;
                if (customer is { HasAccountTerms: true, CreditLimit: not null })
                {
                    var balance = await statementService.GetOutstandingBalanceAsync(invoice.CustomerId, ct);
                    detail.CreditLimitExceeded = balance.CreditLimitExceeded;
                }
            }
        }

        if (orderOpsService != null)
        {
            detail.EmailDeliveries = await orderOpsService.GetInvoiceEmailDeliveriesAsync(id, ct);
        }

        if (orderHoldService != null && detail.Orders.Any(o => o.Status == OrderStatus.OnHold))
        {
            detail.AddHolds(await orderHoldService.GetHoldsAsync(id, ct));
        }

        return Ok(detail);
    }

    /// <summary>
    /// Get a single warehouse-level fulfillment order summary by order ID.
    /// </summary>
    [HttpGet("orders/fulfillment-orders/{orderId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<FulfillmentOrderLookupDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetFulfillmentOrder(Guid orderId, CancellationToken ct)
    {
        var order = await invoiceService.GetOrderWithDetailsAsync(orderId, ct);
        if (order == null)
        {
            return NotFound("Order not found");
        }

        var invoice = order.Invoice;
        if (invoice == null && order.InvoiceId != Guid.Empty)
        {
            invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
        }

        if (invoice == null || invoice.IsDeleted || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            return NotFound("Order not found");
        }

        var lookup = await ordersDtoMapper.MapToFulfillmentOrderLookupAsync(order, invoice, ct);
        return Ok(lookup);
    }

    /// <summary>
    /// Soft-delete multiple orders/invoices
    /// </summary>
    [HttpPost("orders/delete")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersDelete)]
    [ProducesResponseType<DeleteOrdersResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> DeleteOrders([FromBody] DeleteOrdersDto request, CancellationToken ct)
    {
        if (request.Ids == null || request.Ids.Count == 0)
        {
            return BadRequest("At least one order ID is required");
        }

        if (request.Ids.Count > MaxBulkBatchSize)
        {
            return BadRequest($"Cannot delete more than {MaxBulkBatchSize} orders at once.");
        }

        var result = invoiceService is IInvoiceDeletionService deletionService
            ? await deletionService.DeleteInvoicesAsync(request.Ids, ct)
            : new InvoiceDeletionResult { DeletedCount = await invoiceService.SoftDeleteInvoicesAsync(request.Ids, ct) };

        return Ok(new DeleteOrdersResultDto
        {
            DeletedCount = result.DeletedCount,
            Refused = result.Refused
                .Select(r => new DeleteOrderRefusalDto { InvoiceId = r.InvoiceId, InvoiceNumber = r.InvoiceNumber, Reason = r.Reason })
                .ToList()
        });
    }

    /// <summary>
    /// Cancel an invoice and all its unfulfilled orders
    /// </summary>
    [HttpPost("orders/{invoiceId:guid}/cancel")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<CancelInvoiceResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelInvoice(Guid invoiceId, [FromBody] CancelInvoiceDto request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return BadRequest("Cancellation reason is required");
        }

        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;

        var result = await invoiceService.CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = invoiceId,
            Reason = request.Reason,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (result.Messages.Any(m => m.ResultMessageType == ResultMessageType.Error))
        {
            var errorMessage = result.Messages.First(m => m.ResultMessageType == ResultMessageType.Error).Message;
            if (errorMessage?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return NotFound(new CancelInvoiceResultDto
                {
                    Success = false,
                    ErrorMessage = errorMessage
                });
            }

            return BadRequest(new CancelInvoiceResultDto
            {
                Success = false,
                ErrorMessage = errorMessage
            });
        }

        var warningMessage = result.Messages
            .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Warning)?.Message;
        if (!string.IsNullOrWhiteSpace(warningMessage))
        {
            return BadRequest(new CancelInvoiceResultDto
            {
                Success = false,
                ErrorMessage = warningMessage
            });
        }

        return Ok(new CancelInvoiceResultDto
        {
            Success = true,
            CancelledOrderCount = result.ResultObject
        });
    }

    /// <summary>
    /// Add a note to an invoice timeline
    /// </summary>
    [HttpPost("orders/{invoiceId:guid}/notes")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<InvoiceNoteDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AddNote(Guid invoiceId, [FromBody] AddInvoiceNoteDto request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            return BadRequest("Note text is required");
        }

        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        // Get current backoffice user if available
        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var authorId = currentUser?.Key;
        var authorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name;

        var result = await invoiceService.AddNoteAsync(new AddInvoiceNoteParameters
        {
            InvoiceId = invoiceId,
            Text = request.Text,
            VisibleToCustomer = request.IsVisibleToCustomer,
            AuthorId = authorId,
            AuthorName = authorName
        }, ct);

        if (CrudError(result) is { } error) return error;

        var note = result.ResultObject!;
        return Ok(new InvoiceNoteDto
        {
            Date = note.DateCreated,
            Text = note.Description ?? string.Empty,
            AuthorId = note.AuthorId,
            Author = note.Author,
            IsVisibleToCustomer = note.VisibleToCustomer
        });
    }

    /// <summary>
    /// Update billing address for an invoice
    /// </summary>
    [HttpPut("orders/{invoiceId:guid}/billing-address")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<AddressDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateBillingAddress(Guid invoiceId, [FromBody] AddressDto request, CancellationToken ct)
    {
        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var address = ordersDtoMapper.MapDtoToAddress(request);
        var result = await invoiceService.UpdateBillingAddressAsync(invoiceId, address, ct);

        if (result.ResultObject == null)
        {
            return NotFound("Invoice not found");
        }

        return Ok(ordersDtoMapper.MapAddress(result.ResultObject));
    }

    /// <summary>
    /// Update shipping address for an invoice
    /// </summary>
    [HttpPut("orders/{invoiceId:guid}/shipping-address")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<AddressDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateShippingAddress(Guid invoiceId, [FromBody] AddressDto request, CancellationToken ct)
    {
        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var address = ordersDtoMapper.MapDtoToAddress(request);
        var result = await invoiceService.UpdateShippingAddressAsync(invoiceId, address, ct);

        if (result.ResultObject == null)
        {
            return NotFound("Invoice not found");
        }

        return Ok(ordersDtoMapper.MapAddress(result.ResultObject));
    }

    /// <summary>
    /// Update a non-protected extended data property on an invoice/order.
    /// </summary>
    [HttpPut("orders/{invoiceId:guid}/extended-data")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<Dictionary<string, object>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateOrderExtendedDataProperty(
        Guid invoiceId,
        [FromBody] UpdateOrderExtendedDataDto request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Alias))
        {
            return BadRequest("Property alias is required.");
        }

        if (InternalInvoiceFields.Contains(request.Alias))
        {
            return BadRequest($"'{request.Alias.Trim()}' is a field that Merchello keeps itself. It cannot be changed here.");
        }

        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var result = await invoiceService.UpdateExtendedDataPropertyAsync(invoiceId, request.Alias, request.Value, ct);
        if (!result.Success)
        {
            var errorMessage = result.Messages.FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message;
            if (errorMessage?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true)
            {
                return NotFound(errorMessage);
            }
            return BadRequest(errorMessage ?? "Unable to update order property.");
        }

        return Ok(result.ResultObject ?? new Dictionary<string, object>());
    }

    /// <summary>
    /// Update purchase order number for an invoice
    /// </summary>
    [HttpPut("orders/{invoiceId:guid}/purchase-order")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<UpdatePurchaseOrderResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdatePurchaseOrder(Guid invoiceId, [FromBody] UpdatePurchaseOrderDto request, CancellationToken ct)
    {
        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var result = await invoiceService.UpdatePurchaseOrderAsync(invoiceId, request.PurchaseOrder, ct);

        if (result.Messages.Any(m => m.ResultMessageType == ResultMessageType.Error))
        {
            return NotFound("Invoice not found");
        }

        return Ok(new UpdatePurchaseOrderResultDto { PurchaseOrder = result.ResultObject });
    }

    // ============================================
    // Invoice Editing Endpoints
    // ============================================

    /// <summary>
    /// Get invoice data prepared for editing
    /// </summary>
    [HttpGet("orders/{invoiceId:guid}/edit")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<InvoiceForEditDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetInvoiceForEdit(Guid invoiceId, CancellationToken ct)
    {
        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var invoiceData = await invoiceEditService.GetInvoiceForEditAsync(invoiceId, ct);

        if (invoiceData == null)
        {
            return NotFound("Invoice not found");
        }

        return Ok(invoiceData);
    }

    /// <summary>
    /// Preview calculated totals for proposed invoice changes without persisting.
    /// This is the single source of truth for all invoice calculations.
    /// Frontend should call this instead of calculating locally.
    /// </summary>
    [HttpPost("orders/{invoiceId:guid}/preview-edit")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<PreviewEditResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> PreviewEditInvoice(Guid invoiceId, [FromBody] EditInvoiceDto request, CancellationToken ct)
    {
        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var result = await invoiceEditService.PreviewInvoiceEditAsync(invoiceId, request, ct);

        if (result == null)
        {
            return NotFound("Invoice not found");
        }

        return Ok(result);
    }

    /// <summary>
    /// Preview calculated discount amount for a line item.
    /// This is the single source of truth for discount calculations.
    /// Frontend should call this instead of calculating locally.
    /// </summary>
    [HttpPost("orders/preview-discount")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<PreviewDiscountResultDto>(StatusCodes.Status200OK)]
    public async Task<PreviewDiscountResultDto> PreviewDiscount([FromBody] PreviewDiscountRequestDto request, CancellationToken ct)
    {
        return await invoiceEditService.PreviewDiscountAsync(request, ct);
    }

    /// <summary>
    /// Edit an invoice (update quantities, apply discounts, add custom items, etc.)
    /// </summary>
    [HttpPut("orders/{invoiceId:guid}/edit")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<EditInvoiceResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> EditInvoice(Guid invoiceId, [FromBody] EditInvoiceDto request, CancellationToken ct)
    {
        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        // Get current backoffice user
        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var authorId = currentUser?.Key;
        var authorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name;

        var result = await invoiceEditService.EditInvoiceAsync(new EditInvoiceParameters
        {
            InvoiceId = invoiceId,
            Request = request,
            AuthorId = authorId,
            AuthorName = authorName
        }, ct);

        if (!result.Success)
        {
            var errorMessage = result.ErrorMessage ?? "Failed to edit invoice";
            return errorMessage.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(errorMessage)
                : BadRequest(errorMessage);
        }

        return Ok(result.Data);
    }

    // ============================================
    // Fulfillment Endpoints
    // ============================================

    /// <summary>
    /// Get fulfillment summary for an invoice (used in fulfillment dialog)
    /// </summary>
    [HttpGet("orders/{invoiceId:guid}/fulfillment-summary")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<FulfillmentSummaryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetFulfillmentSummary(Guid invoiceId, CancellationToken ct)
    {
        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var summary = await shipmentService.GetFulfillmentSummaryAsync(invoiceId, ct);

        if (summary == null)
        {
            return NotFound();
        }

        return Ok(summary);
    }

    /// <summary>
    /// Explicitly release an order to Supplier Direct fulfilment.
    /// </summary>
    /// <param name="orderId">The order to release.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="isConfirmedNotReceived">
    /// Set to true only after somebody checked that the supplier does not have the order. Needed when an earlier release
    /// was interrupted.
    /// </param>
    [HttpPost("orders/{orderId:guid}/fulfillment/release")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersFulfil)]
    [ProducesResponseType<ReleaseFulfillmentResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ReleaseOrderFulfillment(
        Guid orderId,
        CancellationToken ct,
        [FromQuery] bool isConfirmedNotReceived = false)
    {
        if (await EnsureOrderInStoreScopeAsync(orderId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var result = await fulfilmentSubmissionService.SubmitOrderAsync(
            new SubmitFulfilmentOrderParameters
            {
                OrderId = orderId,
                Source = FulfilmentSubmissionSource.ExplicitRelease,
                RequirePaidInvoice = true,
                IsConfirmedNotReceived = isConfirmedNotReceived
            },
            ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        if (result.ResultObject == null)
        {
            return BadRequest("Order release did not return an order result.");
        }

        var order = result.ResultObject;
        var alreadyReleased = result.Messages.Any(m =>
            m.ResultMessageType == ResultMessageType.Warning &&
            m.Message?.Contains("already been submitted", StringComparison.OrdinalIgnoreCase) == true);
        var released = !alreadyReleased && !string.IsNullOrWhiteSpace(order.FulfilmentProviderReference);
        var message = result.Messages
            .FirstOrDefault(m =>
                m.ResultMessageType == ResultMessageType.Success ||
                m.ResultMessageType == ResultMessageType.Warning)?.Message
            ?? (alreadyReleased
                ? "Order has already been released to fulfilment."
                : "Order released to fulfilment provider.");

        return Ok(new ReleaseFulfillmentResultDto
        {
            OrderId = order.Id,
            Released = released,
            AlreadyReleased = alreadyReleased,
            Message = message ?? string.Empty,
            FulfilmentProviderReference = order.FulfilmentProviderReference
        });
    }

    /// <summary>
    /// Retry a failed fulfilment submission for an order.
    /// </summary>
    /// <param name="orderId">The order to send again.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="isConfirmedNotReceived">
    /// Set to true only after somebody checked that the provider does not have the order. Needed when an earlier attempt
    /// was interrupted.
    /// </param>
    [HttpPost("orders/{orderId:guid}/fulfillment/retry")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersFulfil)]
    [ProducesResponseType<RetryFulfillmentResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RetryOrderFulfillment(
        Guid orderId,
        CancellationToken ct,
        [FromQuery] bool isConfirmedNotReceived = false)
    {
        if (await EnsureOrderInStoreScopeAsync(orderId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var result = isConfirmedNotReceived
            ? await fulfilmentSubmissionService.RetryOrderAsync(
                new RetryFulfilmentOrderParameters { OrderId = orderId, IsConfirmedNotReceived = true }, ct)
            : await fulfilmentSubmissionService.RetryOrderAsync(orderId, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        if (result.ResultObject == null)
        {
            return BadRequest("Order retry did not return an order result.");
        }

        var order = result.ResultObject;
        var alreadySubmitted = result.Messages.Any(m =>
            m.ResultMessageType == ResultMessageType.Warning &&
            m.Message?.Contains("already been submitted", StringComparison.OrdinalIgnoreCase) == true);
        var submitted = !alreadySubmitted && !string.IsNullOrWhiteSpace(order.FulfilmentProviderReference);
        var message = result.Messages
            .FirstOrDefault(m =>
                m.ResultMessageType == ResultMessageType.Success ||
                m.ResultMessageType == ResultMessageType.Warning)?.Message
            ?? (alreadySubmitted
                ? "Order has already been submitted to fulfilment."
                : "Order submitted to fulfilment provider.");

        return Ok(new RetryFulfillmentResultDto
        {
            OrderId = order.Id,
            Submitted = submitted,
            AlreadySubmitted = alreadySubmitted,
            Message = message ?? string.Empty,
            FulfilmentProviderReference = order.FulfilmentProviderReference
        });
    }

    /// <summary>
    /// Release an order that is on hold.
    /// </summary>
    [HttpPost("orders/{orderId:guid}/hold/release")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<OrderHoldResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReleaseOrderHold(Guid orderId, [FromBody] ReleaseOrderHoldDto request, CancellationToken ct)
    {
        if (orderHoldService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order hold service is not configured.");
        }

        if (await EnsureOrderInStoreScopeAsync(orderId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderHoldService.ReleaseAsync(new ReleaseOrderHoldParameters
        {
            OrderId = orderId,
            HoldVersion = request.HoldVersion,
            AcknowledgedWarnings = (request.AcknowledgedWarnings ?? [])
                .Select(name => Enum.TryParse<OrderHoldWarning>(name, out var warning) ? warning : (OrderHoldWarning?)null)
                .OfType<OrderHoldWarning>()
                .ToList(),
            Reason = request.Reason,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        return OrderHoldResponse(orderId, result);
    }

    /// <summary>
    /// Put an order on hold until staff release it.
    /// </summary>
    [HttpPost("orders/{orderId:guid}/hold")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<OrderHoldResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> PlaceOrderHold(Guid orderId, [FromBody] PlaceOrderHoldDto request, CancellationToken ct)
    {
        if (orderHoldService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order hold service is not configured.");
        }

        if (await EnsureOrderInStoreScopeAsync(orderId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderHoldService.PlaceAsync(new PlaceOrderHoldParameters
        {
            OrderId = orderId,
            Reason = request.Reason,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        return OrderHoldResponse(orderId, result);
    }

    private IActionResult OrderHoldResponse(Guid orderId, CrudResult<OrderStatus?> result)
    {
        if (CrudError(result) is { } error)
        {
            return error;
        }

        return result.ResultObject is { } status
            ? Ok(new OrderHoldResultDto { OrderId = orderId, Status = status, StatusLabel = status.ToLabel() })
            : Conflict(result.Messages.FirstOrDefault()?.Message);
    }

    /// <summary>
    /// Create a shipment for an order
    /// </summary>
    [HttpPost("orders/{orderId:guid}/shipments")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersFulfil)]
    [ProducesResponseType<ShipmentDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreateShipment(Guid orderId, [FromBody] CreateShipmentDto request, CancellationToken ct)
    {
        if (request.LineItems == null || request.LineItems.Count == 0)
        {
            return BadRequest("At least one line item is required");
        }

        if (await EnsureOrderInStoreScopeAsync(orderId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var parameters = ordersRequestMapper.MapCreateShipmentParameters(orderId, request);

        var result = await shipmentService.CreateShipmentAsync(parameters, ct);

        if (CrudError(result) is { } error) return error;

        var shipment = result.ResultObject!;
        var productImages = await GetProductImagesForShipment(shipment, ct);
        return Ok(ordersDtoMapper.MapToShipmentDetail(shipment, productImages));
    }

    /// <summary>
    /// Get shipment details by ID
    /// </summary>
    [HttpGet("shipments/{shipmentId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<ShipmentDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetShipment(Guid shipmentId, CancellationToken ct)
    {
        if (await EnsureShipmentInStoreScopeAsync(shipmentId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var shipment = await shipmentService.GetShipmentByIdAsync(shipmentId, ct);
        if (shipment == null)
        {
            return NotFound("Shipment not found");
        }

        var productImages = await GetProductImagesForShipment(shipment, ct);
        return Ok(ordersDtoMapper.MapToShipmentDetail(shipment, productImages));
    }

    /// <summary>
    /// Update shipment tracking information
    /// </summary>
    [HttpPut("shipments/{shipmentId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersFulfil)]
    [ProducesResponseType<ShipmentDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateShipment(Guid shipmentId, [FromBody] UpdateShipmentDto request, CancellationToken ct)
    {
        if (await EnsureShipmentInStoreScopeAsync(shipmentId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var parameters = ordersRequestMapper.MapUpdateShipmentParameters(shipmentId, request);

        var result = await shipmentService.UpdateShipmentAsync(parameters, ct);

        if (CrudError(result) is { } error) return error;
        if (result.ResultObject == null) return NotFound("Shipment not found");

        var productImages = await GetProductImagesForShipment(result.ResultObject, ct);
        return Ok(ordersDtoMapper.MapToShipmentDetail(result.ResultObject, productImages));
    }

    /// <summary>
    /// Update shipment status (e.g., Preparing -> Shipped -> Delivered)
    /// </summary>
    [HttpPut("shipments/{shipmentId:guid}/status")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersFulfil)]
    [ProducesResponseType<ShipmentDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateShipmentStatus(Guid shipmentId, [FromBody] UpdateShipmentStatusDto request, CancellationToken ct)
    {
        if (await EnsureShipmentInStoreScopeAsync(shipmentId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var parameters = ordersRequestMapper.MapUpdateShipmentStatusParameters(shipmentId, request);
        if (request.NewStatus == ShipmentStatus.PickedUp)
        {
            var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
            parameters.PickupConfirmedByUser = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name;
        }

        var result = await shipmentService.UpdateShipmentStatusAsync(parameters, ct);

        if (CrudError(result) is { } error) return error;
        if (result.ResultObject == null) return NotFound("Shipment not found");

        var productImages = await GetProductImagesForShipment(result.ResultObject, ct);
        return Ok(ordersDtoMapper.MapToShipmentDetail(result.ResultObject, productImages));
    }

    /// <summary>
    /// Delete a shipment (releases items back to unfulfilled)
    /// </summary>
    [HttpDelete("shipments/{shipmentId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersFulfil)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteShipment(Guid shipmentId, CancellationToken ct)
    {
        if (await EnsureShipmentInStoreScopeAsync(shipmentId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var success = await shipmentService.DeleteShipmentAsync(shipmentId, ct);

        if (!success)
        {
            return NotFound();
        }

        return NoContent();
    }

    // ============================================
    // Manual Order Creation Endpoints
    // ============================================

    /// <summary>
    /// Create a new manual order from the admin backoffice
    /// </summary>
    [HttpPost("orders/manual")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<CreateManualOrderResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateManualOrder([FromBody] CreateManualOrderDto request, CancellationToken ct)
    {
        var validation = await new CreateManualOrderDtoValidator().ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return BadRequest((object)validation.Errors[0].ErrorMessage);
        }

        // Get current backoffice user
        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var authorId = currentUser?.Key;
        var authorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name;

        var result = await invoiceService.CreateManualOrderAsync(
            request,
            authorId,
            authorName,
            ct);

        if (!result.Success)
        {
            return BadRequest(result.ErrorMessage ?? "Failed to create manual order");
        }

        return Ok(result.Data);
    }

    /// <summary>
    /// Search for customers by email or name for order creation
    /// </summary>
    [HttpGet("orders/customer-lookup")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWriteOrCustomersRead)]
    [ProducesResponseType<List<CustomerLookupResultDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SearchCustomers(
        [FromQuery] string? email,
        [FromQuery] string? name,
        CancellationToken ct)
    {
        var results = await customerService.SearchCustomersAsync(email, name, ct: ct);
        return Ok(results);
    }

    /// <summary>
    /// Search product variants by name or SKU for custom item autocomplete in order edit.
    /// </summary>
    [HttpGet("orders/product-autocomplete")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CatalogReadOrOrdersRead)]
    [ProducesResponseType<List<OrderProductAutocompleteDto>>(StatusCodes.Status200OK)]
    public async Task<List<OrderProductAutocompleteDto>> SearchProductsForOrder(
        [FromQuery] string? query,
        [FromQuery] int limit = 10,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var trimmedQuery = query.Trim();
        var clampedLimit = Math.Clamp(limit, 1, 25);
        var fetchSize = Math.Clamp(clampedLimit * 3, clampedLimit, 75);

        var result = await productService.QueryProducts(new ProductQueryParameters
        {
            CurrentPage = 1,
            AmountPerPage = fetchSize,
            Search = trimmedQuery,
            AllVariants = true,
            NoTracking = true,
            OrderBy = ProductOrderBy.ProductRoot
        }, ct);

        return result.Items
            .Select(product => new
            {
                Product = product,
                RootName = product.ProductRoot?.RootName ?? product.Name ?? "Unnamed Product",
                VariantName = product.Name ?? product.ProductRoot?.RootName ?? "Unnamed Product"
            })
            .OrderByDescending(x => string.Equals(x.Product.Sku, trimmedQuery, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.Product.Sku != null &&
                x.Product.Sku.StartsWith(trimmedQuery, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.RootName.StartsWith(trimmedQuery, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => x.VariantName.StartsWith(trimmedQuery, StringComparison.OrdinalIgnoreCase))
            .ThenBy(x => x.RootName)
            .ThenBy(x => x.Product.Sku)
            .Take(clampedLimit)
            .Select(x => new OrderProductAutocompleteDto
            {
                Id = x.Product.Id,
                ProductRootId = x.Product.ProductRootId,
                RootName = x.RootName,
                Name = x.VariantName,
                Sku = x.Product.Sku,
                Price = x.Product.GetEffectiveSalePricing().EffectivePrice,
                Cost = x.Product.CostOfGoods,
                TaxGroupId = x.Product.ProductRoot?.TaxGroupId,
                IsPhysicalProduct = !(x.Product.ProductRoot?.IsDigitalProduct ?? false),
                ImageUrl = x.Product.Images.FirstOrDefault() ?? x.Product.ProductRoot?.RootImages.FirstOrDefault()
            })
            .ToList();
    }

    /// <summary>
    /// Get all orders for a customer by their billing email address
    /// </summary>
    [HttpGet("orders/customer/{email}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersReadOrCustomersRead)]
    [ProducesResponseType<List<OrderListItemDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCustomerOrders(string email, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return Ok(Array.Empty<OrderListItemDto>());
        }

        // URL decode the email in case it contains special characters
        var decodedEmail = Uri.UnescapeDataString(email);

        var invoices = await invoiceService.GetInvoicesByBillingEmailAsync(decodedEmail, ct);

        // Map to DTOs
        var items = invoices.Select(ordersDtoMapper.MapToListItem).ToList();

        return Ok(items);
    }

    // ============================================
    // Address Lookup Endpoints (Backoffice)
    // ============================================

    /// <summary>
    /// Get address lookup configuration for the backoffice order creation UI.
    /// </summary>
    [HttpGet("orders/address-lookup/config")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<AddressLookupClientConfigDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAddressLookupConfig(CancellationToken ct)
    {
        var config = await addressLookupService.GetClientConfigAsync(null, ct);
        return Ok(config);
    }

    /// <summary>
    /// Get address lookup suggestions for a query (backoffice - no rate limiting).
    /// </summary>
    [HttpPost("orders/address-lookup/suggestions")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<AddressLookupSuggestionsResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetAddressLookupSuggestions(
        [FromBody] AddressLookupSuggestionsRequestDto request,
        CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Query))
        {
            return BadRequest(new AddressLookupSuggestionsResponseDto
            {
                Success = false,
                ErrorMessage = "Query is required."
            });
        }

        var result = await addressLookupService.GetSuggestionsAsync(new AddressLookupSuggestionsParameters
        {
            Query = request.Query,
            CountryCode = request.CountryCode,
            Limit = request.Limit,
            SessionId = request.SessionId
        }, ct);

        return Ok(new AddressLookupSuggestionsResponseDto
        {
            Success = result.Success,
            ErrorMessage = result.ErrorMessage,
            Suggestions = result.Suggestions?.Select(s => new AddressLookupSuggestionDto
            {
                Id = s.Id,
                Label = s.Label,
                Description = s.Description
            }).ToList() ?? []
        });
    }

    /// <summary>
    /// Resolve an address lookup suggestion into a full address (backoffice - no rate limiting).
    /// </summary>
    [HttpPost("orders/address-lookup/resolve")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<AddressLookupResolveResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ResolveAddressLookup(
        [FromBody] AddressLookupResolveRequestDto request,
        CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Id))
        {
            return BadRequest(new AddressLookupResolveResponseDto
            {
                Success = false,
                ErrorMessage = "Address id is required."
            });
        }

        var result = await addressLookupService.ResolveAddressAsync(new AddressLookupResolveParameters
        {
            Id = request.Id!,
            CountryCode = request.CountryCode,
            SessionId = request.SessionId
        }, ct);

        return Ok(new AddressLookupResolveResponseDto
        {
            Success = result.Success,
            ErrorMessage = result.ErrorMessage,
            Address = result.Address != null ? new AddressLookupAddressDto
            {
                Company = result.Address.Company,
                AddressOne = result.Address.AddressOne,
                AddressTwo = result.Address.AddressTwo,
                TownCity = result.Address.TownCity,
                CountyState = result.Address.CountyState,
                RegionCode = result.Address.RegionCode,
                PostalCode = result.Address.PostalCode,
                Country = result.Address.Country,
                CountryCode = result.Address.CountryCode
            } : null
        });
    }

    // ============================================
    // Discount Endpoints
    // ============================================

    /// <summary>
    /// Apply a promotional discount to an existing invoice
    /// </summary>
    [HttpPost("orders/{invoiceId:guid}/apply-discount")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ApplyDiscountResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ApplyDiscount(Guid invoiceId, [FromBody] ApplyDiscountDto request, CancellationToken ct)
    {
        if (request.DiscountId == Guid.Empty)
        {
            return BadRequest("Discount ID is required");
        }

        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;

        var result = await invoiceService.ApplyPromotionalDiscountAsync(new ApplyPromotionalDiscountParameters
        {
            InvoiceId = invoiceId,
            DiscountId = request.DiscountId,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (result.Messages.Any(m => m.ResultMessageType == ResultMessageType.Error))
        {
            var errorMessage = result.Messages.First(m => m.ResultMessageType == ResultMessageType.Error).Message ?? "An error occurred";
            return errorMessage.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(new ApplyDiscountResultDto { Success = false, ErrorMessage = errorMessage })
                : BadRequest(new ApplyDiscountResultDto { Success = false, ErrorMessage = errorMessage });
        }

        return Ok(new ApplyDiscountResultDto
        {
            Success = true,
            NewTotal = result.ResultObject?.Total
        });
    }

    private async Task<Dictionary<Guid, string?>> GetProductImagesForShipment(Shipment shipment, CancellationToken ct)
    {
        var productIds = shipment.LineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        if (productIds.Count == 0)
        {
            return [];
        }

        return await productService.GetProductImagesAsync(productIds, ct);
    }

    /// <summary>
    /// Get paginated list of outstanding (unpaid) invoices across all account customers
    /// </summary>
    [HttpGet("orders/outstanding")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<OutstandingOrdersPageDto>(StatusCodes.Status200OK)]
    public async Task<OutstandingOrdersPageDto> GetOutstandingOrders(
        [FromQuery] Guid? customerId = null,
        [FromQuery] bool accountCustomersOnly = true,
        [FromQuery] bool? overdueOnly = null,
        [FromQuery] int? dueWithinDays = null,
        [FromQuery] string? search = null,
        [FromQuery] string sortBy = "dueDate",
        [FromQuery] string sortDirection = "asc",
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var parameters = ordersRequestMapper.MapOutstandingInvoicesQuery(
            customerId,
            accountCustomersOnly,
            overdueOnly,
            dueWithinDays,
            search,
            sortBy,
            sortDirection,
            page,
            pageSize);

        var result = await statementService.GetOutstandingInvoicesPagedAsync(parameters, ct);

        return new OutstandingOrdersPageDto
        {
            Items = result.Items.ToList(),
            Page = result.PageIndex,
            PageSize = pageSize,
            TotalItems = result.TotalItems,
            TotalPages = result.TotalPages
        };
    }

    /// <summary>
    /// Mark multiple invoices as paid (batch operation for offline payments)
    /// </summary>
    [HttpPost("orders/batch-mark-paid")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<BatchMarkAsPaidResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BatchMarkAsPaid([FromBody] BatchMarkAsPaidDto dto, CancellationToken ct)
    {
        if (dto.InvoiceIds == null || dto.InvoiceIds.Count == 0)
        {
            return BadRequest("No invoice IDs provided.");
        }

        if (string.IsNullOrWhiteSpace(dto.PaymentMethod))
        {
            return BadRequest("Payment method is required.");
        }

        var parameters = ordersRequestMapper.MapBatchMarkAsPaidParameters(dto);
        if (IsStoreScoped)
        {
            var scopedInvoiceIds = await FilterInvoiceIdsInStoreScopeAsync(parameters.InvoiceIds, ct);
            if (scopedInvoiceIds.Count == 0)
            {
                return NotFound("No matching invoices found.");
            }

            parameters = new BatchMarkAsPaidParameters
            {
                InvoiceIds = scopedInvoiceIds,
                PaymentMethod = parameters.PaymentMethod,
                Reference = parameters.Reference,
                DateReceived = parameters.DateReceived
            };
        }

        var result = await paymentService.BatchMarkAsPaidAsync(parameters, ct);

        var response = new BatchMarkAsPaidResultDto
        {
            SuccessCount = result.ResultObject?.Count ?? 0,
            Messages = result.Messages.Select(m => m.Message ?? "").ToList(),
            PaymentIds = result.ResultObject?.Select(p => p.Id).ToList() ?? []
        };

        if (!result.Success)
        {
            return BadRequest(response);
        }

        return Ok(response);
    }

    /// <summary>
    /// Download a printable PDF invoice for a single order/invoice.
    /// </summary>
    [HttpGet("orders/{invoiceId:guid}/invoice-pdf")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "application/pdf")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetInvoicePdf(
        Guid invoiceId,
        [FromQuery] string? templateAlias = null,
        CancellationToken ct = default)
    {
        if (orderDocumentRenderer == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order document renderer is not registered.");
        }

        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var rendered = await orderDocumentRenderer.RenderInvoicePdfAsync(invoiceId, templateAlias, ct);
        if (rendered == null)
        {
            return NotFound("Invoice not found.");
        }

        return File(rendered.Content, rendered.ContentType, rendered.FileName);
    }

    /// <summary>
    /// Download a printable PDF packing slip for a specific fulfillment order.
    /// </summary>
    [HttpGet("orders/{orderId:guid}/packing-slip-pdf")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, "application/pdf")]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPackingSlipPdf(
        Guid orderId,
        [FromQuery] bool hidePrices = true,
        [FromQuery] string? templateAlias = null,
        CancellationToken ct = default)
    {
        if (orderDocumentRenderer == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order document renderer is not registered.");
        }

        if (await EnsureOrderInStoreScopeAsync(orderId, ct) is { } scopeError)
        {
            return scopeError;
        }

        var rendered = await orderDocumentRenderer.RenderPackingSlipPdfAsync(orderId, hidePrices, templateAlias, ct);
        if (rendered == null)
        {
            return NotFound("Order not found.");
        }

        return File(rendered.Content, rendered.ContentType, rendered.FileName);
    }

    /// <summary>
    /// Batch-print one or more invoices/orders using a selected print template (Invoice PDF, Packing Slip PDF, Pick List PDF, or custom print view).
    /// </summary>
    [HttpPost("orders/batch-print")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> BatchPrintOrders(
        [FromBody] BatchPrintOrdersDto dto,
        CancellationToken ct = default)
    {
        if (orderDocumentRenderer == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order document renderer is not registered.");
        }

        if (dto.InvoiceIds == null || dto.InvoiceIds.Count == 0)
        {
            return BadRequest("At least one invoice ID is required.");
        }

        if (dto.InvoiceIds.Count > MaxBatchPrintInvoiceIds)
        {
            return BadRequest($"Batch print is limited to {MaxBatchPrintInvoiceIds} invoices at a time.");
        }

        var invoiceIds = dto.InvoiceIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (invoiceIds.Count == 0)
        {
            return BadRequest("At least one valid invoice ID is required.");
        }

        if (IsStoreScoped)
        {
            invoiceIds = await FilterInvoiceIdsInStoreScopeAsync(invoiceIds, ct);
            if (invoiceIds.Count == 0)
            {
                return NotFound("No matching invoices found.");
            }
        }

        var rendered = await orderDocumentRenderer.RenderBatchPrintAsync(new RenderOrderDocumentParameters
        {
            InvoiceIds = invoiceIds,
            TemplateId = dto.TemplateId,
            TemplateAlias = dto.TemplateAlias,
            HidePrices = dto.HidePrices
        }, ct);

        if (rendered == null)
        {
            return NotFound("No matching invoices found.");
        }

        return File(rendered.Content, rendered.ContentType, rendered.FileName);
    }

    /// <summary>
    /// Batch-export one or more orders/invoices using a selected export template (CSV, XML, JSON, or custom export view).
    /// </summary>
    [HttpPost("orders/batch-export")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersExport)]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> BatchExportOrders(
        [FromBody] BatchExportOrdersDto dto,
        CancellationToken ct = default)
    {
        if (orderExportRenderer == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order export renderer is not registered.");
        }

        if (dto.InvoiceIds == null || dto.InvoiceIds.Count == 0)
        {
            return BadRequest("At least one invoice ID is required.");
        }

        if (dto.InvoiceIds.Count > MaxBatchExportInvoiceIds)
        {
            return BadRequest($"Batch export is limited to {MaxBatchExportInvoiceIds} invoices at a time.");
        }

        var exportInvoiceIds = dto.InvoiceIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (exportInvoiceIds.Count == 0)
        {
            return BadRequest("At least one valid invoice ID is required.");
        }

        if (IsStoreScoped)
        {
            exportInvoiceIds = await FilterInvoiceIdsInStoreScopeAsync(exportInvoiceIds, ct);
            if (exportInvoiceIds.Count == 0)
            {
                return NotFound("No matching invoices found.");
            }
        }

        var rendered = await orderExportRenderer.RenderExportAsync(new RenderOrderExportParameters
        {
            InvoiceIds = exportInvoiceIds,
            TemplateId = dto.TemplateId,
            TemplateAlias = dto.TemplateAlias,
            FormatOverride = dto.FormatOverride
        }, ct);

        if (rendered == null)
        {
            return NotFound("No matching invoices found.");
        }

        return File(rendered.Content, rendered.ContentType, rendered.FileName);
    }

    /// <summary>
    /// Downloads a customer-uploaded personalization file referenced by an opaque token on an order line item (P5.3).
    /// Requires OrdersRead permission; files are never served from public wwwroot paths.
    /// </summary>
    [HttpGet("orders/custom-uploads/{token}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadCustomLineItemUpload(
        string token,
        CancellationToken ct = default)
    {
        if (customLineItemFileService == null)
        {
            return NotFound("Custom file upload service is not registered.");
        }

        if (!customLineItemFileService.IsValidToken(token) ||
            !await invoiceService.IsCustomUploadTokenInActiveStoreAsync(token, ct))
        {
            return NotFound("Custom upload not found.");
        }

        var file = await customLineItemFileService.ReadUploadAsync(token, ct);
        if (file == null)
        {
            return NotFound("Custom upload not found.");
        }

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(file.Value.Content, file.Value.ContentType, file.Value.FileName);
    }

    /// <summary>
    /// Get store-scoped dynamic filter options for the Orders List cockpit.
    /// </summary>
    [HttpGet("orders/filter-options")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<OrderFilterOptionsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetOrderFilterOptions(CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var options = await orderOpsService.GetOrderFilterOptionsAsync(ct);
        return Ok(options);
    }

    /// <summary>
    /// Get distinct order tags in the active store scope for autocomplete.
    /// </summary>
    [HttpGet("orders/tags")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<List<string>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetOrderTags(
        [FromQuery] string? search = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var tags = await orderOpsService.GetAllInvoiceTagsAsync(search, limit, ct);
        return Ok(tags);
    }

    /// <summary>
    /// Replace tags on a single order/invoice.
    /// </summary>
    [HttpPut("orders/{invoiceId:guid}/tags")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<List<string>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateOrderTags(
        Guid invoiceId,
        [FromBody] UpdateOrderTagsDto request,
        CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var scopeFailure = await EnsureInvoiceInStoreScopeAsync(invoiceId, ct);
        if (scopeFailure != null)
        {
            return scopeFailure;
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderOpsService.UpdateInvoiceTagsAsync(new UpdateInvoiceTagsParameters
        {
            InvoiceId = invoiceId,
            Tags = request?.Tags ?? [],
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (!result.Success)
        {
            return NotFound(result.Messages.FirstOrDefault()?.Message ?? "Invoice not found.");
        }

        return Ok(result.ResultObject ?? []);
    }

    /// <summary>
    /// Archive or unarchive a single order/invoice.
    /// </summary>
    [HttpPut("orders/{invoiceId:guid}/archive")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ArchiveOrder(
        Guid invoiceId,
        [FromBody] ArchiveOrderDto request,
        CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var scopeFailure = await EnsureInvoiceInStoreScopeAsync(invoiceId, ct);
        if (scopeFailure != null)
        {
            return scopeFailure;
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderOpsService.SetInvoiceArchivedAsync(new SetInvoiceArchivedParameters
        {
            InvoiceId = invoiceId,
            IsArchived = request?.IsArchived ?? true,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return NotFound(result.Messages.FirstOrDefault()?.Message ?? "Invoice not found.");
        }

        return Ok(new
        {
            isArchived = result.ResultObject.IsArchived,
            archivedAtUtc = result.ResultObject.ArchivedAtUtc
        });
    }

    /// <summary>
    /// Get outbound email delivery logs associated with an order/invoice.
    /// </summary>
    [HttpGet("orders/{invoiceId:guid}/email-deliveries")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<List<OrderEmailDeliveryDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOrderEmailDeliveries(Guid invoiceId, CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var scopeFailure = await EnsureInvoiceInStoreScopeAsync(invoiceId, ct);
        if (scopeFailure != null)
        {
            return scopeFailure;
        }

        var deliveries = await orderOpsService.GetInvoiceEmailDeliveriesAsync(invoiceId, ct);
        return Ok(deliveries);
    }

    /// <summary>
    /// Resend a transactional order email (order confirmation, invoice, or shipping confirmation).
    /// </summary>
    [HttpPost("orders/{invoiceId:guid}/resend-email")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ResendOrderEmailResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResendOrderEmail(
        Guid invoiceId,
        [FromBody] ResendOrderEmailDto request,
        CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var scopeFailure = await EnsureInvoiceInStoreScopeAsync(invoiceId, ct);
        if (scopeFailure != null)
        {
            return scopeFailure;
        }

        var emailType = (request?.EmailType ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "orderconfirmation" or "order_confirmation" or "confirmation" => OrderEmailType.OrderConfirmation,
            "invoice" or "receipt" or "payment" => OrderEmailType.Invoice,
            "shippingconfirmation" or "shipping_confirmation" or "shipping" => OrderEmailType.ShippingConfirmation,
            _ => (OrderEmailType?)null
        };

        if (!emailType.HasValue)
        {
            return BadRequest("Unsupported email type. Use 'orderConfirmation', 'invoice', or 'shippingConfirmation'.");
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderOpsService.ResendOrderEmailAsync(new ResendOrderEmailParameters
        {
            InvoiceId = invoiceId,
            EmailType = emailType.Value,
            ShipmentId = request?.ShipmentId,
            RecipientEmail = request?.RecipientEmail,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to resend email.");
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Duplicate an existing order/invoice into a new editable Draft Order.
    /// </summary>
    [HttpPost("orders/{invoiceId:guid}/duplicate")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<DuplicateOrderResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DuplicateOrder(Guid invoiceId, CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var scopeFailure = await EnsureInvoiceInStoreScopeAsync(invoiceId, ct);
        if (scopeFailure != null)
        {
            return scopeFailure;
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderOpsService.DuplicateOrderToDraftAsync(new DuplicateOrderToDraftParameters
        {
            InvoiceId = invoiceId,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to duplicate order.");
        }

        var draft = result.ResultObject;
        return Ok(new DuplicateOrderResultDto
        {
            DraftOrderId = draft.Id,
            DraftNumber = draft.DraftNumber,
            LineItemCount = draft.LineItems?.Count ?? 0,
            Warnings = result.Messages
                .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
                .Select(m => m.Message!)
                .ToList()
        });
    }

    /// <summary>
    /// Bulk add or remove tags on selected orders/invoices.
    /// </summary>
    [HttpPost("orders/bulk/tags")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<BulkOrderActionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BulkUpdateOrderTags([FromBody] BulkOrderTagsDto request, CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderOpsService.BulkUpdateTagsAsync(new BulkOrderTagsParameters
        {
            InvoiceIds = request?.InvoiceIds ?? [],
            AddTags = request?.AddTags ?? [],
            RemoveTags = request?.RemoveTags ?? [],
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to update tags.");
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Bulk archive or unarchive selected orders/invoices.
    /// </summary>
    [HttpPost("orders/bulk/archive")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<BulkOrderActionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BulkArchiveOrders([FromBody] BulkOrderArchiveDto request, CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderOpsService.BulkSetArchivedAsync(new BulkOrderArchiveParameters
        {
            InvoiceIds = request?.InvoiceIds ?? [],
            IsArchived = request?.IsArchived ?? true,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to update archive status.");
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Bulk fulfill remaining unshipped items across selected orders/invoices.
    /// </summary>
    [HttpPost("orders/bulk/fulfill")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersFulfil)]
    [ProducesResponseType<BulkOrderActionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BulkFulfillOrders([FromBody] BulkOrderFulfillDto request, CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderOpsService.BulkFulfillAsync(new BulkOrderFulfillParameters
        {
            InvoiceIds = request?.InvoiceIds ?? [],
            Carrier = request?.Carrier,
            MarkAsShipped = request?.MarkAsShipped ?? true,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to fulfill orders.");
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Bulk capture authorized payments across selected orders/invoices.
    /// </summary>
    [HttpPost("orders/bulk/capture")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<BulkOrderActionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BulkCaptureOrders([FromBody] BulkOrderCaptureDto request, CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderOpsService.BulkCaptureAsync(new BulkOrderCaptureParameters
        {
            InvoiceIds = request?.InvoiceIds ?? [],
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to capture payments.");
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Bulk assign or clear a custom order sub-status across selected orders/invoices.
    /// </summary>
    [HttpPost("orders/bulk/custom-status")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<BulkOrderActionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BulkAssignOrderCustomStatus([FromBody] BulkOrderCustomStatusDto request, CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderOpsService.BulkAssignCustomStatusAsync(new BulkOrderCustomStatusParameters
        {
            InvoiceIds = request?.InvoiceIds ?? [],
            CustomOrderStatusId = request?.CustomOrderStatusId,
            SyncMappedOrderStatus = request?.SyncMappedOrderStatus ?? true,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to assign custom status.");
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Bulk cancel selected orders/invoices with a required reason.
    /// </summary>
    [HttpPost("orders/bulk/cancel")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<BulkOrderActionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BulkCancelOrders([FromBody] BulkOrderCancelDto request, CancellationToken ct)
    {
        if (orderOpsService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order operations service is not configured.");
        }

        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        var result = await orderOpsService.BulkCancelAsync(new BulkOrderCancelParameters
        {
            InvoiceIds = request?.InvoiceIds ?? [],
            Reason = request?.Reason ?? string.Empty,
            AuthorId = currentUser?.Key,
            AuthorName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            return BadRequest(result.Messages.FirstOrDefault()?.Message ?? "Failed to cancel orders.");
        }

        return Ok(result.ResultObject);
    }

    private bool IsStoreScoped =>
        storeContext != null && !storeContext.GetScopeFilter().IsUnrestrictedAllStores;

    private async Task<IActionResult?> EnsureInvoiceInStoreScopeAsync(Guid invoiceId, CancellationToken ct)
    {
        if (!IsStoreScoped)
        {
            return null;
        }

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
        if (invoice == null || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            return NotFound("Invoice not found");
        }

        return null;
    }

    private async Task<IActionResult?> EnsureOrderInStoreScopeAsync(Guid orderId, CancellationToken ct)
    {
        if (!IsStoreScoped)
        {
            return null;
        }

        var order = await invoiceService.GetOrderWithDetailsAsync(orderId, ct);
        if (order == null)
        {
            return NotFound("Order not found");
        }

        var invoice = order.Invoice;
        if (invoice == null && order.InvoiceId != Guid.Empty)
        {
            invoice = await invoiceService.GetInvoiceAsync(order.InvoiceId, ct);
        }

        if (invoice == null || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            return NotFound("Order not found");
        }

        return null;
    }

    private async Task<IActionResult?> EnsureShipmentInStoreScopeAsync(Guid shipmentId, CancellationToken ct)
    {
        if (!IsStoreScoped)
        {
            return null;
        }

        var invoiceId = await invoiceService.GetInvoiceIdForShipmentAsync(shipmentId, ct);
        if (!invoiceId.HasValue)
        {
            return NotFound("Shipment not found");
        }

        return await EnsureInvoiceInStoreScopeAsync(invoiceId.Value, ct);
    }

    private async Task<List<Guid>> FilterInvoiceIdsInStoreScopeAsync(IEnumerable<Guid> invoiceIds, CancellationToken ct)
    {
        var distinctIds = invoiceIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (!IsStoreScoped)
        {
            return distinctIds;
        }

        var allowed = new List<Guid>(distinctIds.Count);
        foreach (var invoiceId in distinctIds)
        {
            var invoice = await invoiceService.GetInvoiceAsync(invoiceId, ct);
            if (invoice != null && invoice.StoreId.MatchesStoreScope(storeContext))
            {
                allowed.Add(invoiceId);
            }
        }

        return allowed;
    }
}
