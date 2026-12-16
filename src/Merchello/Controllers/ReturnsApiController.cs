using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Returns.Dtos;
using Merchello.Core.Returns.Extensions;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Backoffice API controller for managing Return Merchandise Authorizations (RMAs),
/// return reasons, item-level inspection/restocking, and refund/store-credit/exchange settlement.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class ReturnsApiController(
    IReturnService returnService,
    ICurrencyService currencyService,
    IPaymentProviderManager? paymentProviderManager = null,
    IGiftCardService? giftCardService = null,
    IRefundAuthorizationService? refundAuthorizationService = null,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null) : MerchelloApiControllerBase
{
    [HttpGet("returns")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<ReturnPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetReturns(
        [FromQuery] ReturnStatus? status = null,
        [FromQuery] ReturnType? returnType = null,
        [FromQuery] string? search = null,
        [FromQuery] Guid? invoiceId = null,
        [FromQuery] Guid? customerId = null,
        [FromQuery] DateTime? dateFrom = null,
        [FromQuery] DateTime? dateTo = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDirection = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 25,
        CancellationToken ct = default)
    {
        var paged = await returnService.QueryReturnsAsync(new ReturnQueryParameters
        {
            Status = status,
            ReturnType = returnType,
            Search = search,
            InvoiceId = invoiceId,
            CustomerId = customerId,
            DateFrom = dateFrom,
            DateTo = dateTo,
            SortBy = sortBy,
            SortDirection = sortDirection,
            Page = page,
            PageSize = pageSize
        }, ct);

        var items = paged.Items.Select(MapListItem).ToList();
        return Ok(new ReturnPageDto(items, paged.TotalItems, paged.PageIndex, pageSize));
    }

    [HttpGet("returns/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetReturn(Guid id, CancellationToken ct = default)
    {
        var ret = await returnService.GetReturnAsync(id, ct);
        if (ret == null)
        {
            return NotFound();
        }

        return Ok(await MapDetailAsync(ret, ct));
    }

    [HttpGet("returns/by-rma/{rmaNumber}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetReturnByRmaNumber(string rmaNumber, CancellationToken ct = default)
    {
        var ret = await returnService.GetReturnByRmaNumberAsync(rmaNumber, ct);
        if (ret == null)
        {
            return NotFound();
        }

        return Ok(await MapDetailAsync(ret, ct));
    }

    [HttpGet("invoices/{invoiceId:guid}/returns")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<List<ReturnListItemDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetInvoiceReturns(Guid invoiceId, CancellationToken ct = default)
    {
        var items = await returnService.GetReturnsForInvoiceAsync(invoiceId, ct);
        return Ok(items.Select(MapListItem).ToList());
    }

    [HttpGet("invoices/{invoiceId:guid}/return-eligibility")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<ReturnEligibilityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetReturnEligibility(Guid invoiceId, CancellationToken ct = default)
    {
        var eligibility = await returnService.GetReturnEligibilityAsync(invoiceId, ct);
        if (!eligibility.IsEligible &&
            string.Equals(eligibility.IneligibleReason, "Invoice not found.", StringComparison.OrdinalIgnoreCase))
        {
            return NotFound();
        }

        return Ok(MapEligibility(eligibility));
    }

    [HttpPost("invoices/{invoiceId:guid}/returns")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreateReturn(
        Guid invoiceId,
        [FromBody] CreateReturnRequestDto dto,
        CancellationToken ct = default)
    {
        var result = await returnService.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = invoiceId,
            OrderId = dto.OrderId,
            ReturnType = dto.ReturnType,
            CustomerNotes = dto.CustomerNotes,
            StaffNotes = dto.StaffNotes,
            AutoApprove = dto.AutoApprove,
            ApprovedBy = User?.Identity?.Name ?? "Backoffice",
            IsCustomerSelfService = false,
            LineItems = dto.LineItems.Select(li => new CreateReturnLineItemParameters
            {
                OriginalLineItemId = li.OriginalLineItemId,
                QuantityRequested = li.QuantityRequested,
                ReturnReasonId = li.ReturnReasonId,
                CustomerComments = li.CustomerComments
            }).ToList()
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        var detail = await MapDetailAsync(result.ResultObject!, ct);
        return CreatedAtAction(nameof(GetReturn), new { id = detail.Id }, detail);
    }

    [HttpPost("returns/{id:guid}/approve")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ApproveReturn(
        Guid id,
        [FromBody] ApproveReturnDto? dto = null,
        CancellationToken ct = default)
    {
        var result = await returnService.ApproveReturnAsync(new ApproveReturnParameters
        {
            ReturnId = id,
            ApprovedBy = User?.Identity?.Name ?? "Backoffice",
            Carrier = dto?.Carrier,
            TrackingNumber = dto?.TrackingNumber,
            StaffNotes = dto?.StaffNotes,
            ReturnType = dto?.ReturnType
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(await MapDetailAsync(result.ResultObject!, ct));
    }

    [HttpPost("returns/{id:guid}/reject")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RejectReturn(
        Guid id,
        [FromBody] RejectReturnDto dto,
        CancellationToken ct = default)
    {
        var result = await returnService.RejectReturnAsync(new RejectReturnParameters
        {
            ReturnId = id,
            RejectionReason = dto.RejectionReason,
            StaffNotes = dto.StaffNotes,
            RejectedBy = User?.Identity?.Name ?? "Backoffice"
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(await MapDetailAsync(result.ResultObject!, ct));
    }

    [HttpPost("returns/{id:guid}/in-transit")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> MarkReturnInTransit(
        Guid id,
        [FromBody] MarkReturnInTransitDto dto,
        CancellationToken ct = default)
    {
        var result = await returnService.MarkReturnInTransitAsync(new MarkReturnInTransitParameters
        {
            ReturnId = id,
            Carrier = dto.Carrier,
            TrackingNumber = dto.TrackingNumber,
            StaffNotes = dto.StaffNotes,
            IsCustomerSelfService = false
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(await MapDetailAsync(result.ResultObject!, ct));
    }

    [HttpPost("returns/{id:guid}/receive")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ReceiveReturn(
        Guid id,
        [FromBody] ReceiveReturnDto dto,
        CancellationToken ct = default)
    {
        var result = await returnService.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = id,
            StaffNotes = dto.StaffNotes,
            AutoRestock = dto.AutoRestock,
            ReceivedBy = User?.Identity?.Name ?? "Backoffice",
            LineItems = dto.LineItems.Select(li => new ReceiveReturnLineItemParameters
            {
                ReturnLineItemId = li.ReturnLineItemId,
                QuantityReceived = li.QuantityReceived,
                Condition = li.Condition,
                ShouldRestock = li.ShouldRestock
            }).ToList()
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(await MapDetailAsync(result.ResultObject!, ct));
    }

    [HttpPost("returns/{id:guid}/refund")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.PaymentsRefund)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ProcessRefund(
        Guid id,
        [FromBody] ProcessReturnRefundDto? dto = null,
        CancellationToken ct = default)
    {
        var existing = await returnService.GetReturnAsync(id, ct);
        if (existing == null)
        {
            return NotFound("Return not found.");
        }

        var currentUser = currentUserPermissionService?.GetCurrentUser();
        var effectiveType = dto?.ReturnTypeOverride ?? existing.ReturnType;

        // Pre-validate per-group store-currency refund cap before mutating payment/store credit
        if (refundAuthorizationService != null && effectiveType is ReturnType.Refund or ReturnType.StoreCredit)
        {
            if (currentUser == null)
            {
                return Unauthorized("Unable to resolve authenticated backoffice user to verify refund authorization.");
            }

            var payments = existing.Invoice?.Payments ?? [];
            var targetPayment = dto?.PaymentId.HasValue == true
                ? payments.FirstOrDefault(p => p.Id == dto.PaymentId.Value)
                : payments.FirstOrDefault(p =>
                    p.PaymentType == PaymentType.Payment &&
                    p.PaymentSuccess &&
                    p.CaptureStatus == PaymentCaptureStatus.Captured);

            if (targetPayment != null)
            {
                var itemsTotal = existing.GetItemsRefundTotal();
                var restockingFee = dto?.RestockingFee ?? existing.RestockingFee;
                var requestedAmount = dto?.OverrideRefundAmount ?? Math.Max(0m, itemsTotal - restockingFee);

                var decision = await refundAuthorizationService.AuthorizeRefundAsync(
                    new AuthorizeRefundParameters
                    {
                        User = currentUser,
                        PaymentId = targetPayment.Id,
                        RequestedAmount = requestedAmount
                    },
                    ct);

                if (!decision.IsAllowed)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
                    {
                        Status = StatusCodes.Status403Forbidden,
                        Title = "Refund limit exceeded",
                        Detail = decision.DenialReason ?? "You are not authorized to issue a refund of this amount."
                    });
                }
            }
        }

        var result = await returnService.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = id,
            PaymentId = dto?.PaymentId,
            RestockingFee = dto?.RestockingFee,
            OverrideRefundAmount = dto?.OverrideRefundAmount,
            IsManualRefund = dto?.IsManualRefund ?? false,
            Reason = dto?.Reason,
            ReturnTypeOverride = dto?.ReturnTypeOverride,
            GiftCardId = dto?.GiftCardId,
            ExchangeInvoiceId = dto?.ExchangeInvoiceId,
            StaffNotes = dto?.StaffNotes,
            AuthorizingUser = currentUser,
            PerformedBy = User?.Identity?.Name ?? "Backoffice"
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(await MapDetailAsync(result.ResultObject!, ct));
    }

    [HttpPost("returns/{id:guid}/restock")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RestockItems(
        Guid id,
        [FromBody] RestockReturnItemsDto? dto = null,
        CancellationToken ct = default)
    {
        var result = await returnService.RestockItemsAsync(new RestockReturnItemsParameters
        {
            ReturnId = id,
            PerformedBy = User?.Identity?.Name ?? "Backoffice",
            LineItems = dto?.LineItems?.Select(li => new RestockReturnLineItemParameters
            {
                ReturnLineItemId = li.ReturnLineItemId,
                QuantityToRestock = li.QuantityToRestock,
                WarehouseId = li.WarehouseId
            }).ToList()
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(await MapDetailAsync(result.ResultObject!, ct));
    }

    [HttpPost("returns/{id:guid}/cancel")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelReturn(
        Guid id,
        [FromBody] CancelReturnDto dto,
        CancellationToken ct = default)
    {
        var result = await returnService.CancelReturnAsync(new CancelReturnParameters
        {
            ReturnId = id,
            Reason = dto.Reason,
            CancelledBy = User?.Identity?.Name ?? "Backoffice",
            IsCustomerSelfService = false
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(await MapDetailAsync(result.ResultObject!, ct));
    }

    [HttpGet("return-reasons")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsReadOrCatalogReadOrOrdersRead)]
    [ProducesResponseType<List<ReturnReasonDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetReturnReasons(
        [FromQuery] bool activeOnly = false,
        CancellationToken ct = default)
    {
        var reasons = await returnService.GetReturnReasonsAsync(activeOnly, ct);
        return Ok(reasons.Select(MapReason).ToList());
    }

    [HttpPost("return-reasons")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ReturnReasonDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateReturnReason(
        [FromBody] CreateReturnReasonDto dto,
        CancellationToken ct = default)
    {
        var result = await returnService.CreateReturnReasonAsync(new CreateReturnReasonParameters
        {
            Name = dto.Name,
            Description = dto.Description,
            RequiresCustomerComment = dto.RequiresCustomerComment,
            IsActive = dto.IsActive,
            SortOrder = dto.SortOrder
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        var mapped = MapReason(result.ResultObject!);
        return StatusCode(StatusCodes.Status201Created, mapped);
    }

    [HttpPut("return-reasons/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType<ReturnReasonDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateReturnReason(
        Guid id,
        [FromBody] UpdateReturnReasonDto dto,
        CancellationToken ct = default)
    {
        var result = await returnService.UpdateReturnReasonAsync(new UpdateReturnReasonParameters
        {
            Id = id,
            Name = dto.Name,
            Description = dto.Description,
            RequiresCustomerComment = dto.RequiresCustomerComment,
            IsActive = dto.IsActive,
            SortOrder = dto.SortOrder
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        return Ok(MapReason(result.ResultObject!));
    }

    [HttpDelete("return-reasons/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteReturnReason(Guid id, CancellationToken ct = default)
    {
        var result = await returnService.DeleteReturnReasonAsync(id, ct);
        if (CrudError(result) is { } error)
        {
            return error;
        }

        return NoContent();
    }

    private ReturnListItemDto MapListItem(Return ret)
    {
        var symbol = ret.Invoice?.CurrencySymbol ?? currencyService.GetCurrency(ret.CurrencyCode).Symbol;
        var items = ret.LineItems ?? [];
        return new ReturnListItemDto
        {
            Id = ret.Id,
            InvoiceId = ret.InvoiceId,
            InvoiceNumber = ret.Invoice?.InvoiceNumber ?? string.Empty,
            CustomerId = ret.CustomerId,
            CustomerName = ret.Invoice?.BillingAddress?.Name,
            CustomerEmail = ret.Invoice?.BillingAddress?.Email,
            RmaNumber = ret.RmaNumber,
            Status = ret.Status,
            StatusLabel = ret.Status.GetStatusLabel(),
            StatusCssClass = ret.Status.GetStatusCssClass(),
            ReturnType = ret.ReturnType,
            ReturnTypeLabel = ret.ReturnType.GetReturnTypeLabel(),
            RefundAmount = ret.RefundAmount,
            FormattedRefundAmount = currencyService.FormatWithSymbol(ret.RefundAmount, symbol),
            RestockingFee = ret.RestockingFee,
            CurrencyCode = ret.CurrencyCode,
            CurrencySymbol = symbol,
            ItemCount = ret.GetRequestedItemCount(),
            ReceivedItemCount = ret.GetReceivedItemCount(),
            RestockedItemCount = ret.GetRestockedItemCount(),
            DateRequested = ret.DateRequested,
            DateCompleted = ret.DateCompleted
        };
    }

    private async Task<ReturnDetailDto> MapDetailAsync(Return ret, CancellationToken ct)
    {
        var symbol = ret.Invoice?.CurrencySymbol ?? currencyService.GetCurrency(ret.CurrencyCode).Symbol;
        var storeCurrencyCode = ret.Invoice?.StoreCurrencyCode ?? ret.CurrencyCode;
        var storeSymbol = currencyService.GetCurrency(storeCurrencyCode).Symbol;
        var items = ret.LineItems ?? [];

        string? giftCardMaskedCode = null;
        if (ret.GiftCardId.HasValue && giftCardService != null)
        {
            var card = await giftCardService.GetGiftCardAsync(ret.GiftCardId.Value, ct);
            if (card != null)
            {
                giftCardMaskedCode = giftCardService.MaskCode(card.Code);
            }
        }

        var refundablePayments = new List<ReturnRefundablePaymentDto>();
        foreach (var payment in (ret.Invoice?.Payments ?? [])
            .Where(p => p.PaymentType == PaymentType.Payment && p.PaymentSuccess && p.CaptureStatus == PaymentCaptureStatus.Captured))
        {
            var remaining = payment.GetRemainingRefundableAmount(currencyService);
            if (remaining <= 0m)
            {
                continue;
            }

            var supportsAuto = false;
            var supportsPartial = true;
            if (paymentProviderManager != null && !string.IsNullOrWhiteSpace(payment.PaymentProviderAlias))
            {
                var provider = await paymentProviderManager.GetProviderAsync(payment.PaymentProviderAlias, requireEnabled: false, ct);
                if (provider != null)
                {
                    supportsAuto = provider.Metadata.SupportsRefunds;
                    supportsPartial = provider.Metadata.SupportsPartialRefunds;
                }
            }

            refundablePayments.Add(new ReturnRefundablePaymentDto
            {
                PaymentId = payment.Id,
                ProviderAlias = payment.PaymentProviderAlias,
                PaymentMethod = payment.PaymentMethod,
                TransactionId = payment.TransactionId,
                OriginalAmount = payment.Amount,
                RefundableAmount = remaining,
                FormattedRefundableAmount = currencyService.FormatWithSymbol(remaining, symbol),
                CurrencyCode = payment.CurrencyCode,
                SupportsAutomaticRefund = supportsAuto,
                SupportsPartialRefunds = supportsPartial,
                DateCreated = payment.DateCreated
            });
        }

        var canRestockAny = ret.Status is ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed &&
            items.Any(li => li.ShouldRestock && li.Condition.IsResellable() && li.ProductId.HasValue && li.QuantityReceived > li.QuantityRestocked);

        return new ReturnDetailDto
        {
            Id = ret.Id,
            InvoiceId = ret.InvoiceId,
            InvoiceNumber = ret.Invoice?.InvoiceNumber ?? string.Empty,
            OrderId = ret.OrderId,
            CustomerId = ret.CustomerId,
            CustomerName = ret.Invoice?.BillingAddress?.Name,
            CustomerEmail = ret.Invoice?.BillingAddress?.Email,
            RmaNumber = ret.RmaNumber,
            Status = ret.Status,
            StatusLabel = ret.Status.GetStatusLabel(),
            StatusCssClass = ret.Status.GetStatusCssClass(),
            ReturnType = ret.ReturnType,
            ReturnTypeLabel = ret.ReturnType.GetReturnTypeLabel(),
            CustomerNotes = ret.CustomerNotes,
            StaffNotes = ret.StaffNotes,
            ApprovedBy = ret.ApprovedBy,
            RejectionReason = ret.RejectionReason,
            CancellationReason = ret.CancellationReason,
            Carrier = ret.Carrier,
            TrackingNumber = ret.TrackingNumber,
            RefundAmount = ret.RefundAmount,
            FormattedRefundAmount = currencyService.FormatWithSymbol(ret.RefundAmount, symbol),
            RestockingFee = ret.RestockingFee,
            FormattedRestockingFee = currencyService.FormatWithSymbol(ret.RestockingFee, symbol),
            CurrencyCode = ret.CurrencyCode,
            CurrencySymbol = symbol,
            StoreCurrencyCode = storeCurrencyCode,
            StoreCurrencySymbol = storeSymbol,
            RefundAmountInStoreCurrency = ret.RefundAmountInStoreCurrency,
            FormattedRefundAmountInStoreCurrency = ret.RefundAmountInStoreCurrency.HasValue
                ? currencyService.FormatWithSymbol(ret.RefundAmountInStoreCurrency.Value, storeSymbol)
                : null,
            PricesIncludeTax = ret.Invoice?.PricesIncludeTax ?? false,
            RefundPaymentId = ret.RefundPaymentId,
            RefundTransactionId = ret.RefundPayment?.TransactionId,
            GiftCardId = ret.GiftCardId,
            GiftCardMaskedCode = giftCardMaskedCode,
            ExchangeInvoiceId = ret.ExchangeInvoiceId,
            ItemCount = ret.GetRequestedItemCount(),
            DateRequested = ret.DateRequested,
            DateApproved = ret.DateApproved,
            DateRejected = ret.DateRejected,
            DateReceived = ret.DateReceived,
            DateCompleted = ret.DateCompleted,
            DateCancelled = ret.DateCancelled,
            CanApprove = ret.Status is ReturnStatus.Requested or ReturnStatus.Pending,
            CanReject = ret.Status is ReturnStatus.Requested or ReturnStatus.Pending,
            CanMarkInTransit = ret.Status is ReturnStatus.Approved or ReturnStatus.InTransit,
            CanReceive = ret.Status is ReturnStatus.Approved or ReturnStatus.InTransit,
            CanRestock = canRestockAny,
            CanRefund = ret.Status is ReturnStatus.Received or ReturnStatus.Processing && !ret.RefundPaymentId.HasValue && !ret.GiftCardId.HasValue,
            CanCancel = ret.Status is not (ReturnStatus.Completed or ReturnStatus.Rejected or ReturnStatus.Cancelled),
            LineItems = items.Select(li => new ReturnLineItemDto
            {
                Id = li.Id,
                OriginalLineItemId = li.OriginalLineItemId,
                ProductId = li.ProductId,
                WarehouseId = li.WarehouseId,
                Sku = li.Sku,
                Name = li.Name,
                QuantityRequested = li.QuantityRequested,
                QuantityReceived = li.QuantityReceived,
                QuantityRestocked = li.QuantityRestocked,
                UnitPrice = li.UnitPrice,
                FormattedUnitPrice = currencyService.FormatWithSymbol(li.UnitPrice, symbol),
                RefundAmount = li.RefundAmount,
                FormattedRefundAmount = currencyService.FormatWithSymbol(li.RefundAmount, symbol),
                ReturnReasonId = li.ReturnReasonId,
                ReturnReasonName = li.ReturnReason?.Name,
                CustomerComments = li.CustomerComments,
                Condition = li.Condition,
                ConditionLabel = li.Condition.GetConditionLabel(),
                ShouldRestock = li.ShouldRestock,
                CanRestock = ret.Status is ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed &&
                             li.ShouldRestock &&
                             li.Condition.IsResellable() &&
                             li.ProductId.HasValue &&
                             li.QuantityReceived > li.QuantityRestocked
            }).ToList(),
            RefundablePayments = refundablePayments
        };
    }

    private ReturnEligibilityDto MapEligibility(ReturnEligibility eligibility)
    {
        var symbol = !string.IsNullOrWhiteSpace(eligibility.CurrencySymbol)
            ? eligibility.CurrencySymbol
            : currencyService.GetCurrency(eligibility.CurrencyCode).Symbol;

        return new ReturnEligibilityDto
        {
            InvoiceId = eligibility.InvoiceId,
            InvoiceNumber = eligibility.InvoiceNumber,
            IsEligible = eligibility.IsEligible,
            IneligibleReason = eligibility.IneligibleReason,
            CurrencyCode = eligibility.CurrencyCode,
            CurrencySymbol = symbol,
            PricesIncludeTax = eligibility.PricesIncludeTax,
            RemainingRefundablePaymentAmount = eligibility.RemainingRefundablePaymentAmount,
            FormattedRemainingRefundablePaymentAmount = currencyService.FormatWithSymbol(eligibility.RemainingRefundablePaymentAmount, symbol),
            LineItems = eligibility.LineItems.Select(li => new ReturnLineItemEligibilityDto
            {
                LineItemId = li.LineItemId,
                OrderId = li.OrderId,
                ProductId = li.ProductId,
                WarehouseId = li.WarehouseId,
                Sku = li.Sku,
                Name = li.Name,
                QuantityOrdered = li.QuantityOrdered,
                QuantityAlreadyReturned = li.QuantityAlreadyReturned,
                QuantityReturnable = li.QuantityReturnable,
                UnitPrice = li.UnitPrice,
                EffectiveRefundableUnitAmount = li.EffectiveRefundableUnitAmount,
                FormattedEffectiveRefundableUnitAmount = currencyService.FormatWithSymbol(li.EffectiveRefundableUnitAmount, symbol),
                IsEligible = li.IsEligible,
                IneligibleReason = li.IneligibleReason
            }).ToList()
        };
    }

    private static ReturnReasonDto MapReason(ReturnReason reason) => new()
    {
        Id = reason.Id,
        Name = reason.Name,
        Description = reason.Description,
        RequiresCustomerComment = reason.RequiresCustomerComment,
        IsActive = reason.IsActive,
        SortOrder = reason.SortOrder,
        DateCreated = reason.DateCreated
    };
}
