using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Extensions;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class DraftOrdersApiController(
    IDraftOrderService draftOrderService,
    ICurrencyService currencyService) : MerchelloApiControllerBase
{
    [HttpGet("draft-orders")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<DraftOrderPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDraftOrders(
        [FromQuery] DraftOrderStatus? status = null,
        [FromQuery] string? search = null,
        [FromQuery] Guid? customerId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        var paged = await draftOrderService.QueryAsync(new DraftOrderQueryParameters
        {
            Status = status,
            Search = search,
            CustomerId = customerId,
            Page = page,
            PageSize = pageSize
        }, ct);

        var items = paged.Items.Select(MapListItem).ToList();
        return Ok(new DraftOrderPageDto(items, paged.TotalItems, paged.PageIndex, pageSize));
    }

    [HttpGet("draft-orders/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<DraftOrderDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetDraftOrder(Guid id, CancellationToken ct = default)
    {
        var draft = await draftOrderService.GetByIdAsync(id, ct);
        return draft == null ? NotFound() : Ok(MapDetail(draft));
    }

    [HttpPost("draft-orders")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<DraftOrderDetailDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateDraftOrder([FromBody] CreateDraftOrderDto dto, CancellationToken ct = default)
    {
        var result = await draftOrderService.CreateAsync(dto, User?.Identity?.Name ?? "Backoffice", ct);
        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        var detail = MapSaved(result);
        return CreatedAtAction(nameof(GetDraftOrder), new { id = detail.Id }, detail);
    }

    [HttpPut("draft-orders/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<DraftOrderDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> UpdateDraftOrder(Guid id, [FromBody] CreateDraftOrderDto dto, CancellationToken ct = default)
    {
        var result = await draftOrderService.UpdateAsync(id, dto, ct);
        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        return Ok(MapSaved(result));
    }

    /// <summary>
    /// Converts catalogue prices to the currency of the draft order, so staff see what a product costs in it before they save.
    /// </summary>
    [HttpPost("draft-orders/{id:guid}/convert-prices")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ConvertDraftOrderPricesResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ConvertPrices(Guid id, [FromBody] ConvertDraftOrderPricesDto dto, CancellationToken ct = default)
    {
        var result = await draftOrderService.ConvertPricesAsync(
            new ConvertPricesForDraftOrderParameters { DraftOrderId = id, CurrencyCode = dto.CurrencyCode, Prices = dto.Prices }, ct);
        return CrudErrors(result) ?? Ok(result.ResultObject);
    }

    [HttpPost("draft-orders/{id:guid}/payment-link")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<DraftPaymentLinkResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GeneratePaymentLink(
        Guid id,
        [FromBody] GenerateDraftPaymentLinkDto? dto,
        CancellationToken ct = default)
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        var result = await draftOrderService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
        {
            DraftOrderId = id,
            ExpiryMinutes = dto?.ExpiryMinutes ?? 1440,
            CustomLandingUrl = dto?.CustomLandingUrl,
            BaseOriginUrl = origin
        }, ct);

        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        return Ok(result.ResultObject);
    }

    [HttpPost("draft-orders/{id:guid}/convert")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ConvertToOrder(
        Guid id,
        [FromBody] ConvertDraftOrderDto? dto,
        CancellationToken ct = default)
    {
        var result = await draftOrderService.ConvertToInvoiceAsync(new ConvertDraftOrderParameters
        {
            DraftOrderId = id,
            MarkAsPaid = dto?.MarkAsPaid ?? false,
            PaymentProviderAlias = dto?.PaymentProviderAlias,
            PerformedBy = User?.Identity?.Name ?? "Backoffice"
        }, ct);

        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        return Ok(new
        {
            invoiceId = result.ResultObject!.Id,
            invoiceNumber = result.ResultObject.InvoiceNumber,
            total = result.ResultObject.Total,
            warnings = GetWarnings(result)
        });
    }

    [HttpPost("draft-orders/{id:guid}/cancel")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<DraftOrderDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CancelDraftOrder(Guid id, CancellationToken ct = default)
    {
        var result = await draftOrderService.CancelAsync(id, ct);
        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        var refreshed = await draftOrderService.GetByIdAsync(id, ct);
        return Ok(MapDetail(refreshed ?? result.ResultObject!));
    }

    [HttpDelete("draft-orders/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> DeleteDraftOrder(Guid id, CancellationToken ct = default)
    {
        var result = await draftOrderService.DeleteAsync(id, ct);
        if (CrudErrors(result) is { } err)
        {
            return err;
        }

        return NoContent();
    }

    [HttpGet("draft-orders/{id:guid}/quote-pdf")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersExport)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadQuotePdf(Guid id, CancellationToken ct = default)
    {
        var pdf = await draftOrderService.RenderQuotePdfAsync(id, ct);
        if (pdf == null)
        {
            return NotFound();
        }

        return File(pdf.Content, pdf.ContentType, pdf.FileName);
    }

    private DraftOrderDetailDto MapSaved(CrudResult<DraftOrder> result)
    {
        var detail = MapDetail(result.ResultObject!);
        detail.Warnings = GetWarnings(result);
        return detail;
    }

    private static List<string> GetWarnings<T>(CrudResult<T> result) =>
        result.Messages
            .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
            .Select(m => m.Message!)
            .ToList();

    private DraftOrderListItemDto MapListItem(DraftOrder draft) => new()
    {
        Id = draft.Id,
        DraftNumber = draft.DraftNumber,
        Status = draft.Status,
        StatusLabel = draft.Status.GetStatusLabel(),
        StatusCssClass = draft.Status.GetStatusCssClass(),
        CustomerId = draft.CustomerId,
        CustomerName = draft.BillingAddress.Name,
        CustomerEmail = draft.CustomerEmail ?? draft.BillingAddress.Email,
        CurrencyCode = draft.CurrencyCode,
        CurrencySymbol = draft.CurrencySymbol,
        Total = draft.Total,
        FormattedTotal = currencyService.FormatWithSymbol(draft.Total, draft.CurrencySymbol),
        ItemCount = draft.TotalItemCount,
        ReserveInventory = draft.ReserveInventory,
        PaymentLinkExpiresAtUtc = draft.PaymentLinkExpiresAtUtc,
        ConvertedInvoiceId = draft.ConvertedInvoiceId,
        DateCreated = draft.DateCreated,
        DateUpdated = draft.DateUpdated
    };

    private DraftOrderDetailDto MapDetail(DraftOrder draft) => new()
    {
        Id = draft.Id,
        DraftNumber = draft.DraftNumber,
        Status = draft.Status,
        StatusLabel = draft.Status.GetStatusLabel(),
        StatusCssClass = draft.Status.GetStatusCssClass(),
        CustomerId = draft.CustomerId,
        CustomerName = draft.BillingAddress.Name,
        CustomerEmail = draft.CustomerEmail ?? draft.BillingAddress.Email,
        CurrencyCode = draft.CurrencyCode,
        CurrencySymbol = draft.CurrencySymbol,
        Total = draft.Total,
        FormattedTotal = currencyService.FormatWithSymbol(draft.Total, draft.CurrencySymbol),
        ItemCount = draft.TotalItemCount,
        ReserveInventory = draft.ReserveInventory,
        PaymentLinkExpiresAtUtc = draft.PaymentLinkExpiresAtUtc,
        ConvertedInvoiceId = draft.ConvertedInvoiceId,
        DateCreated = draft.DateCreated,
        DateUpdated = draft.DateUpdated,
        BillingAddress = MapAddressDto(draft.BillingAddress),
        ShippingAddress = MapAddressDto(draft.ShippingAddress),
        ShippingSameAsBilling = draft.ShippingSameAsBilling,
        TaxExempt = draft.TaxExempt,
        SelectedShippingOptionId = draft.SelectedShippingOptionId,
        ShippingName = draft.ShippingName,
        ShippingAmount = draft.ShippingAmount,
        DiscountAmount = draft.DiscountAmount,
        DiscountDescription = draft.DiscountDescription,
        SubTotal = draft.SubTotal,
        Tax = draft.Tax,
        TaxEstimate = draft.GetTaxEstimate(),
        ReserveInventoryUntilUtc = draft.ReserveInventoryUntilUtc,
        StoreCurrencyCode = draft.StoreCurrencyCode,
        StoreCurrencySymbol = currencyService.GetCurrency(draft.StoreCurrencyCode).Symbol,
        PaymentLinkToken = draft.PaymentLinkToken,
        PaymentLinkUrl = draft.PaymentLinkUrl,
        PaymentLinkLandingUrl = draft.PaymentLinkLandingUrl,
        PurchaseOrder = draft.PurchaseOrder,
        Notes = draft.Notes,
        CreatedBy = draft.CreatedBy,
        LineItems = draft.LineItems.OrderBy(li => li.SortOrder).Select(li => new DraftOrderLineItemDto
        {
            Id = li.Id,
            ProductId = li.ProductId,
            WarehouseId = li.WarehouseId,
            Sku = li.Sku,
            Name = li.Name,
            Quantity = li.Quantity,
            UnitPrice = li.UnitPrice,
            PricesIncludeTax = li.GetPricesIncludeTax(),
            Cost = li.Cost,
            IsTaxable = li.IsTaxable,
            TaxGroupId = li.TaxGroupId,
            TaxRate = li.TaxRate,
            LineItemType = li.LineItemType,
            LineTotal = currencyService.Round(li.UnitPrice * li.Quantity, draft.CurrencyCode)
        }).ToList()
    };

    private static AddressDto MapAddressDto(Address address) => new()
    {
        Name = address.Name,
        Company = address.Company,
        AddressOne = address.AddressOne,
        AddressTwo = address.AddressTwo,
        TownCity = address.TownCity,
        CountyState = address.CountyState?.Name,
        RegionCode = address.CountyState?.RegionCode,
        PostalCode = address.PostalCode,
        Country = address.Country,
        CountryCode = address.CountryCode,
        Email = address.Email,
        Phone = address.Phone
    };
}
