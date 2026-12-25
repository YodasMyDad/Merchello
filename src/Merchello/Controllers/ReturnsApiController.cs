using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Returns.Dtos;
using Merchello.Core.Returns.Extensions;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Models.Membership;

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
#pragma warning disable CS9113 // Retained for DI constructor compatibility
    IPaymentProviderManager? paymentProviderManager = null,
    IGiftCardService? giftCardService = null,
#pragma warning restore CS9113
    IRefundAuthorizationService? refundAuthorizationService = null,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null,
    IMerchelloMultiStoreService? multiStoreService = null) : MerchelloApiControllerBase
{
    [HttpGet("returns")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<ReturnPageDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetReturns(
        [FromQuery] ReturnStatus? status = null,
        [FromQuery] ReturnStatus[]? statuses = null,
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
        var effectivePage = Math.Max(1, page);
        var effectivePageSize = Math.Clamp(pageSize, 1, 100);

        var paged = await returnService.QueryReturnsAsync(new ReturnQueryParameters
        {
            Status = status,
            Statuses = statuses is { Length: > 0 } ? statuses : null,
            ReturnType = returnType,
            Search = search,
            InvoiceId = invoiceId,
            CustomerId = customerId,
            DateFrom = dateFrom,
            DateTo = dateTo,
            SortBy = sortBy,
            SortDirection = sortDirection,
            Page = effectivePage,
            PageSize = effectivePageSize
        }, ct);

        var storeNames = await GetStoreNameLookupAsync(ct);
        var items = paged.Items.Select(r => MapListItem(r, storeNames)).ToList();
        return Ok(new ReturnPageDto(items, paged.TotalItems, paged.PageIndex, effectivePageSize));
    }

    [HttpGet("returns/stats")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<ReturnStatsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetReturnStats(CancellationToken ct = default)
    {
        var stats = await returnService.GetReturnStatsAsync(ct);
        var symbol = !string.IsNullOrWhiteSpace(stats.StoreCurrencySymbol)
            ? stats.StoreCurrencySymbol
            : currencyService.GetCurrency(stats.StoreCurrencyCode).Symbol;

        return Ok(new ReturnStatsDto
        {
            TotalCount = stats.TotalCount,
            RequestedCount = stats.RequestedCount,
            ApprovedCount = stats.ApprovedCount,
            InTransitCount = stats.InTransitCount,
            ReceivedCount = stats.ReceivedCount,
            CompletedCount = stats.CompletedCount,
            RejectedCount = stats.RejectedCount,
            CancelledCount = stats.CancelledCount,
            OpenCount = stats.OpenCount,
            TotalRefundedInStoreCurrency = stats.TotalRefundedInStoreCurrency,
            FormattedTotalRefunded = currencyService.FormatWithSymbol(stats.TotalRefundedInStoreCurrency, symbol),
            TotalRestockingFeesInStoreCurrency = stats.TotalRestockingFeesInStoreCurrency,
            FormattedTotalRestockingFees = currencyService.FormatWithSymbol(stats.TotalRestockingFeesInStoreCurrency, symbol),
            StoreCurrencyCode = stats.StoreCurrencyCode,
            StoreCurrencySymbol = symbol
        });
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

        return Ok(await returnService.BuildReturnDetailDtoAsync(ret, ct));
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

        return Ok(await returnService.BuildReturnDetailDtoAsync(ret, ct));
    }

    [HttpGet("invoices/{invoiceId:guid}/returns")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<List<ReturnListItemDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetInvoiceReturns(Guid invoiceId, CancellationToken ct = default)
    {
        var items = await returnService.GetReturnsForInvoiceAsync(invoiceId, ct);
        var storeNames = await GetStoreNameLookupAsync(ct);
        return Ok(items.Select(r => MapListItem(r, storeNames)).ToList());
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
            AllowUnshippedOverride = true,
            LineItems = (dto.LineItems ?? []).Select(li => new CreateReturnLineItemParameters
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

        var detail = await returnService.BuildReturnDetailDtoAsync(result.ResultObject!, ct);
        return CreatedAtAction(nameof(GetReturn), new { id = detail.Id }, detail);
    }

    [HttpPut("returns/{id:guid}/notes")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateReturnNotes(
        Guid id,
        [FromBody] UpdateReturnNotesDto dto,
        CancellationToken ct = default)
    {
        var result = await returnService.UpdateReturnNotesAsync(new UpdateReturnNotesParameters
        {
            ReturnId = id,
            StaffNotes = dto.StaffNotes
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        var detail = await returnService.BuildReturnDetailDtoAsync(result.ResultObject!, ct);
        detail.Warnings = ExtractWarnings(result);
        return Ok(detail);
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

        var detail = await returnService.BuildReturnDetailDtoAsync(result.ResultObject!, ct);
        detail.Warnings = ExtractWarnings(result);
        return Ok(detail);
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

        var detail = await returnService.BuildReturnDetailDtoAsync(result.ResultObject!, ct);
        detail.Warnings = ExtractWarnings(result);
        return Ok(detail);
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

        var detail = await returnService.BuildReturnDetailDtoAsync(result.ResultObject!, ct);
        detail.Warnings = ExtractWarnings(result);
        return Ok(detail);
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
            LineItems = (dto.LineItems ?? []).Select(li => new ReceiveReturnLineItemParameters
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

        var detail = await returnService.BuildReturnDetailDtoAsync(result.ResultObject!, ct);
        detail.Warnings = ExtractWarnings(result);
        return Ok(detail);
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
        var itemsTotal = existing.GetItemsRefundTotal();
        var restockingFee = dto?.RestockingFee ?? existing.RestockingFee;
        var progress = await returnService.GetRefundProgressAsync(id, ct);
        var requestedAmount = dto?.OverrideRefundAmount
            ?? (dto?.RestockingFee is null ? progress?.PlannedAmount : null)
            ?? (effectiveType == ReturnType.Exchange && dto?.PaymentId is null && dto?.GiftCardId is null
                ? 0m
                : Math.Max(0m, itemsTotal - restockingFee));

        // Pre-validate cumulative per-group store-currency refund cap for ANY monetary settlement (Refund, StoreCredit, or Exchange with positive difference)
        if (effectiveType is ReturnType.Refund or ReturnType.StoreCredit || requestedAmount > 0m)
        {
            if (refundAuthorizationService == null)
            {
                return Forbid();
            }

            if (currentUser == null)
            {
                return Unauthorized("Unable to resolve authenticated backoffice user to verify refund authorization.");
            }

            // ReturnService checks the limit again, and counts what an earlier attempt of this return refunded
            if (requestedAmount > 0m && progress is not { RefundedAmount: > 0m })
            {
                var decision = await refundAuthorizationService.AuthorizeInvoiceSettlementAsync(
                    new AuthorizeInvoiceSettlementParameters
                    {
                        User = currentUser,
                        InvoiceId = existing.InvoiceId,
                        RequestedAmount = requestedAmount
                    },
                    ct);

                if (!decision.IsAllowed)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
                    {
                        Status = StatusCodes.Status403Forbidden,
                        Title = "Refund limit exceeded",
                        Detail = decision.DenialReason ?? "You are not authorized to issue a refund or store credit of this amount."
                    });
                }
            }
        }

        var result = await returnService.ProcessRefundAsync(CreateRefundParameters(id, dto, currentUser), ct);

        if (!result.Success && result.ResultObject != null)
        {
            // Part of the refund was made. The message can quote a gateway, so its words must not decide the status code
            return BadRequest(result.Messages.First(m => m.ResultMessageType == ResultMessageType.Error).Message);
        }

        if (CrudError(result) is { } error)
        {
            return error;
        }

        var detail = await returnService.BuildReturnDetailDtoAsync(result.ResultObject!, ct);
        detail.Warnings = ExtractWarnings(result);
        return Ok(detail);
    }

    /// <summary>
    /// The refunds that <see cref="ProcessRefund"/> would make with the same body. Nothing is sent or saved.
    /// </summary>
    [HttpPost("returns/{id:guid}/refund/preview")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.PaymentsRefund)]
    [ProducesResponseType<ReturnRefundPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PreviewRefund(
        Guid id,
        [FromBody] ProcessReturnRefundDto? dto = null,
        CancellationToken ct = default)
    {
        var result = await returnService.PreviewRefundAsync(
            CreateRefundParameters(id, dto, currentUserPermissionService?.GetCurrentUser()),
            ct);
        return CrudError(result) ?? Ok(result.ResultObject);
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

        var detail = await returnService.BuildReturnDetailDtoAsync(result.ResultObject!, ct);
        detail.Warnings = ExtractWarnings(result);
        return Ok(detail);
    }

    [HttpPost("returns/{id:guid}/cancel")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<ReturnDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelReturn(
        Guid id,
        [FromBody] CancelReturnDto dto,
        CancellationToken ct = default)
    {
        var currentUser = currentUserPermissionService?.GetCurrentUser();
        if (dto.RefundsNotMade is { Count: > 0 })
        {
            // This answer makes money refundable again, so it needs what the same answer on the order needs
            if (refundAuthorizationService == null)
            {
                return Forbid();
            }

            if (currentUser == null)
            {
                return Unauthorized("Unable to resolve authenticated backoffice user to verify refund authorization.");
            }

            if (!currentUserPermissionService!.HasPermission(MerchelloPermissions.Payments.Refund))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
                {
                    Status = StatusCodes.Status403Forbidden,
                    Title = "Refund permission required",
                    Detail = "The refund of this return got no clear answer from the payment gateway. Someone who may refund payments has to state that it was not made, and cancel the return."
                });
            }
        }

        var result = await returnService.CancelReturnAsync(new CancelReturnParameters
        {
            ReturnId = id,
            Reason = dto.Reason,
            RefundsNotMade = dto.RefundsNotMade ?? [],
            AuthorizingUser = currentUser,
            CancelledBy = User?.Identity?.Name ?? "Backoffice",
            IsCustomerSelfService = false
        }, ct);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        var detail = await returnService.BuildReturnDetailDtoAsync(result.ResultObject!, ct);
        detail.Warnings = ExtractWarnings(result);
        return Ok(detail);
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

    [HttpPut("return-reasons/reorder")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ReorderReturnReasons(
        [FromBody] ReorderReturnReasonsDto dto,
        CancellationToken ct = default)
    {
        var result = await returnService.ReorderReturnReasonsAsync(dto.OrderedIds ?? [], ct);
        if (CrudError(result) is { } error)
        {
            return error;
        }

        return NoContent();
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

    private async Task<Dictionary<Guid, string>> GetStoreNameLookupAsync(CancellationToken ct)
    {
        if (multiStoreService == null)
        {
            return [];
        }

        var stores = await multiStoreService.GetAllStoresAsync(includeInactive: true, ct);
        return stores.ToDictionary(s => s.Id, s => s.DisplayName);
    }

    private ReturnListItemDto MapListItem(Return ret, Dictionary<Guid, string> storeNames)
    {
        var symbol = ret.Invoice?.CurrencySymbol ?? currencyService.GetCurrency(ret.CurrencyCode).Symbol;
        return new ReturnListItemDto
        {
            Id = ret.Id,
            StoreId = ret.StoreId,
            StoreName = ret.StoreId.HasValue && storeNames.TryGetValue(ret.StoreId.Value, out var name) ? name : null,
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
            RemainingUnsettledInvoiceAmount = eligibility.RemainingUnsettledInvoiceAmount,
            FormattedRemainingUnsettledInvoiceAmount = currencyService.FormatWithSymbol(eligibility.RemainingUnsettledInvoiceAmount, symbol),
            SelfServiceEnabled = eligibility.SelfServiceEnabled,
            ReturnWindowDays = eligibility.ReturnWindowDays,
            AllowedReturnTypes = eligibility.AllowedReturnTypes,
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
                IsOrderShipped = li.IsOrderShipped,
                IsEligible = li.IsEligible,
                IneligibleReason = li.IneligibleReason
            }).ToList()
        };
    }

    private static List<string> ExtractWarnings<T>(Core.Shared.Models.CrudResult<T> result) =>
        result.Messages
            .Where(m => m.ResultMessageType == ResultMessageType.Warning && !string.IsNullOrWhiteSpace(m.Message))
            .Select(m => m.Message!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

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

    private ProcessReturnRefundParameters CreateRefundParameters(Guid id, ProcessReturnRefundDto? dto, IUser? currentUser) =>
        new()
        {
            ReturnId = id,
            PaymentId = dto?.PaymentId,
            RestockingFee = dto?.RestockingFee,
            OverrideRefundAmount = dto?.OverrideRefundAmount,
            IsManualRefund = dto?.IsManualRefund ?? false,
            ManualAmountPaid = dto?.ManualAmountPaid,
            Reason = dto?.Reason,
            ReturnTypeOverride = dto?.ReturnTypeOverride,
            GiftCardId = dto?.GiftCardId,
            ExchangeInvoiceId = dto?.ExchangeInvoiceId,
            StaffNotes = dto?.StaffNotes,
            UnconfirmedRefunds = (dto?.UnconfirmedRefunds ?? []).Select(d => new UnconfirmedRefundDecision(d.Number, d.Action)).ToList(),
            AuthorizingUser = currentUser,
            PerformedBy = User?.Identity?.Name ?? "Backoffice"
        };
}
