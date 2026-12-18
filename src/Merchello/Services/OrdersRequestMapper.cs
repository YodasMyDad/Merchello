using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Services.Parameters;

namespace Merchello.Services;

public class OrdersRequestMapper : IOrdersRequestMapper
{
    public InvoiceQueryParameters MapInvoiceQuery(OrderQueryDto query)
    {
        var parameters = new InvoiceQueryParameters
        {
            CurrentPage = query.Page,
            AmountPerPage = query.PageSize,
            Search = query.Search,
            OrderBy = MapOrderBy(query.SortBy, query.SortDir),
            DateFrom = query.DateFrom,
            DateTo = NormalizeEndOfDayIfDateOnly(query.DateTo),
            CustomOrderStatusId = query.CustomOrderStatusId,
            Channel = string.IsNullOrWhiteSpace(query.Channel) ? null : query.Channel.Trim(),
            SourceType = string.IsNullOrWhiteSpace(query.SourceType) ? null : query.SourceType.Trim(),
            WarehouseId = query.WarehouseId,
            PaymentProviderAlias = string.IsNullOrWhiteSpace(query.PaymentProvider) ? null : query.PaymentProvider.Trim(),
            CurrencyCode = string.IsNullOrWhiteSpace(query.Currency) ? null : query.Currency.Trim().ToUpperInvariant(),
            Tag = string.IsNullOrWhiteSpace(query.Tag) ? null : query.Tag.Trim()
        };

        if (!string.IsNullOrWhiteSpace(query.ArchivedStatus))
        {
            parameters.ArchiveStatusFilter = query.ArchivedStatus.Trim().ToLowerInvariant() switch
            {
                "archived" => InvoiceArchiveStatusFilter.Archived,
                "all" => InvoiceArchiveStatusFilter.All,
                _ => InvoiceArchiveStatusFilter.Active
            };
        }

        if (!string.IsNullOrEmpty(query.PaymentStatus))
        {
            parameters.PaymentStatusFilter = query.PaymentStatus.ToLower() switch
            {
                Constants.QueryFilters.PaymentStatus.Paid => InvoicePaymentStatusFilter.Paid,
                Constants.QueryFilters.PaymentStatus.Unpaid => InvoicePaymentStatusFilter.Unpaid,
                _ => InvoicePaymentStatusFilter.All
            };
        }

        if (!string.IsNullOrEmpty(query.FulfillmentStatus))
        {
            parameters.FulfillmentStatusFilter = query.FulfillmentStatus.ToLower() switch
            {
                Constants.QueryFilters.FulfillmentStatus.Fulfilled => InvoiceFulfillmentStatusFilter.Fulfilled,
                Constants.QueryFilters.FulfillmentStatus.Unfulfilled => InvoiceFulfillmentStatusFilter.Unfulfilled,
                _ => InvoiceFulfillmentStatusFilter.All
            };
        }

        if (!string.IsNullOrEmpty(query.CancellationStatus))
        {
            parameters.CancellationStatusFilter = query.CancellationStatus.ToLower() switch
            {
                Constants.QueryFilters.CancellationStatus.Cancelled => InvoiceCancellationStatusFilter.Cancelled,
                Constants.QueryFilters.CancellationStatus.Active => InvoiceCancellationStatusFilter.Active,
                _ => InvoiceCancellationStatusFilter.All
            };
        }

        return parameters;
    }

    public CreateShipmentParameters MapCreateShipmentParameters(Guid orderId, CreateShipmentDto request) =>
        new()
        {
            OrderId = orderId,
            LineItems = request.LineItems,
            Carrier = request.Carrier,
            TrackingNumber = request.TrackingNumber,
            TrackingUrl = SanitizeTrackingUrl(request.TrackingUrl, preserveEmpty: false),
            MarkAsShipped = request.MarkAsShipped,
            MarkAsReadyForPickup = request.MarkAsReadyForPickup
        };

    public UpdateShipmentParameters MapUpdateShipmentParameters(Guid shipmentId, UpdateShipmentDto request) =>
        new()
        {
            ShipmentId = shipmentId,
            Carrier = request.Carrier,
            TrackingNumber = request.TrackingNumber,
            TrackingUrl = SanitizeTrackingUrl(request.TrackingUrl, preserveEmpty: true),
            ActualDeliveryDate = request.ActualDeliveryDate,
            ClearActualDeliveryDate = request.ClearActualDeliveryDate
        };

    public UpdateShipmentStatusParameters MapUpdateShipmentStatusParameters(Guid shipmentId, UpdateShipmentStatusDto request) =>
        new()
        {
            ShipmentId = shipmentId,
            NewStatus = request.NewStatus,
            Carrier = request.Carrier,
            TrackingNumber = request.TrackingNumber,
            TrackingUrl = SanitizeTrackingUrl(request.TrackingUrl, preserveEmpty: true),
            PickedUpBy = request.PickedUpBy
        };

    public OutstandingInvoicesQueryParameters MapOutstandingInvoicesQuery(
        Guid? customerId,
        bool accountCustomersOnly,
        bool? overdueOnly,
        int? dueWithinDays,
        string? search,
        string sortBy,
        string sortDirection,
        int page,
        int pageSize) =>
        new()
        {
            CustomerId = customerId,
            AccountCustomersOnly = accountCustomersOnly,
            OverdueOnly = overdueOnly,
            DueWithinDays = dueWithinDays,
            Search = search,
            SortBy = sortBy,
            SortDirection = sortDirection,
            Page = page,
            PageSize = pageSize
        };

    public BatchMarkAsPaidParameters MapBatchMarkAsPaidParameters(BatchMarkAsPaidDto dto) =>
        new()
        {
            InvoiceIds = dto.InvoiceIds,
            PaymentMethod = dto.PaymentMethod,
            Reference = dto.Reference,
            DateReceived = dto.DateReceived
        };

    private static string? SanitizeTrackingUrl(string? trackingUrl, bool preserveEmpty)
    {
        if (trackingUrl is null)
        {
            return null;
        }

        var trimmed = trackingUrl.Trim();
        if (trimmed.Length == 0)
        {
            return preserveEmpty ? string.Empty : null;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               !string.IsNullOrEmpty(uri.Host) &&
               (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            ? trimmed
            : null;
    }

    private static DateTime? NormalizeEndOfDayIfDateOnly(DateTime? dateTo)
    {
        if (!dateTo.HasValue)
        {
            return null;
        }

        var value = dateTo.Value;
        return value.TimeOfDay == TimeSpan.Zero
            ? value.Date.AddDays(1).AddTicks(-1)
            : value;
    }

    private static InvoiceOrderBy MapOrderBy(string? sortBy, string? sortDir)
    {
        var isAsc = sortDir?.ToLower() == Constants.QueryFilters.SortDirection.Ascending;
        return sortBy?.ToLower() switch
        {
            Constants.QueryFilters.SortBy.Total => isAsc ? InvoiceOrderBy.TotalAsc : InvoiceOrderBy.TotalDesc,
            Constants.QueryFilters.SortBy.Customer => isAsc ? InvoiceOrderBy.CustomerAsc : InvoiceOrderBy.CustomerDesc,
            Constants.QueryFilters.SortBy.InvoiceNumber => isAsc ? InvoiceOrderBy.InvoiceNumberAsc : InvoiceOrderBy.InvoiceNumberDesc,
            _ => isAsc ? InvoiceOrderBy.DateAsc : InvoiceOrderBy.DateDesc
        };
    }
}
