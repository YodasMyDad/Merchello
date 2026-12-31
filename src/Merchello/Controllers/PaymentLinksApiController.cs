using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

/// <summary>
/// API controller for creating and managing payment links for invoices.
/// Allows staff to generate shareable payment URLs for customers.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class PaymentLinksApiController(
    IPaymentLinkService paymentLinkService,
    IBackOfficeSecurityAccessor backOfficeSecurityAccessor,
    IInvoiceService? invoiceService = null,
    IStoreContext? storeContext = null) : MerchelloApiControllerBase
{
    /// <summary>
    /// Create a payment link for an invoice using the specified provider.
    /// </summary>
    /// <param name="request">The payment link creation request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The created payment link info.</returns>
    [HttpPost("payment-links")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<PaymentLinkInfoDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreatePaymentLink(
        [FromBody] CreatePaymentLinkDto request,
        CancellationToken cancellationToken = default)
    {
        if (request.InvoiceId == Guid.Empty)
        {
            return BadRequest("InvoiceId is required.");
        }

        if (string.IsNullOrWhiteSpace(request.ProviderAlias))
        {
            return BadRequest("ProviderAlias is required.");
        }

        if (await EnsureInvoiceInStoreScopeAsync(request.InvoiceId, cancellationToken) is { } scopeError)
        {
            return scopeError;
        }

        var createdBy = GetStaffName();

        var result = await paymentLinkService.CreatePaymentLinkAsync(
            request.InvoiceId,
            request.ProviderAlias,
            createdBy,
            cancellationToken);

        if (CrudError(result) is { } error) return error;

        return Ok(MapToDto(result.ResultObject!));
    }

    /// <summary>
    /// Get the current payment link for an invoice (if any).
    /// </summary>
    /// <param name="invoiceId">The invoice ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The payment link info, or empty response if no link exists.</returns>
    [HttpGet("invoices/{invoiceId:guid}/payment-link")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<PaymentLinkInfoDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPaymentLink(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, cancellationToken) is { } scopeError)
        {
            return scopeError;
        }

        var linkInfo = await paymentLinkService.GetPaymentLinkForInvoiceAsync(invoiceId, cancellationToken);

        if (linkInfo is null)
        {
            return Ok(new PaymentLinkInfoDto
            {
                HasActiveLink = false,
                IsPaid = false
            });
        }

        return Ok(MapToDto(linkInfo));
    }

    /// <summary>
    /// Deactivate the payment link for an invoice.
    /// </summary>
    /// <param name="invoiceId">The invoice ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success status.</returns>
    [HttpPost("invoices/{invoiceId:guid}/payment-link/deactivate")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeactivatePaymentLink(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, cancellationToken) is { } scopeError)
        {
            return scopeError;
        }

        var result = await paymentLinkService.DeactivatePaymentLinkAsync(invoiceId, cancellationToken);

        if (CrudError(result) is { } error) return error;

        return Ok(new { success = true });
    }

    /// <summary>
    /// Allow another payment although an earlier one was never confirmed.
    /// </summary>
    /// <param name="invoiceId">The invoice ID.</param>
    /// <param name="request">The hold that the person was shown.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success status.</returns>
    [HttpPost("invoices/{invoiceId:guid}/payment-link/allow-another-payment")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AllowAnotherPayment(
        Guid invoiceId,
        [FromBody] AllowAnotherPaymentDto request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.HoldId))
        {
            return BadRequest("HoldId is required.");
        }

        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, cancellationToken) is { } scopeError)
        {
            return scopeError;
        }

        if (paymentLinkService is not IPaymentLinkConfirmationService confirmationService)
        {
            return BadRequest("This payment link service does not support confirmations.");
        }

        var result = await confirmationService.AllowAnotherPaymentAsync(
            new AllowAnotherPaymentParameters
            {
                InvoiceId = invoiceId,
                HoldId = request.HoldId,
                StaffId = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser?.Key,
                StaffName = GetStaffName() ?? "Staff"
            },
            cancellationToken);

        if (CrudError(result) is { } error) return error;

        return Ok(new { success = true });
    }

    /// <summary>
    /// Confirm that a payment link was closed at the gateway.
    /// </summary>
    /// <param name="invoiceId">The invoice ID.</param>
    /// <param name="request">The link that the person was shown.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success status.</returns>
    [HttpPost("invoices/{invoiceId:guid}/payment-link/confirm-closed")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ConfirmPaymentLinkClosed(
        Guid invoiceId,
        [FromBody] ConfirmPaymentLinkClosedDto request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.LinkId))
        {
            return BadRequest("LinkId is required.");
        }

        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, cancellationToken) is { } scopeError)
        {
            return scopeError;
        }

        if (paymentLinkService is not IPaymentLinkConfirmationService confirmationService)
        {
            return BadRequest("This payment link service does not support confirmations.");
        }

        var result = await confirmationService.ConfirmPaymentLinkClosedAsync(
            new ConfirmPaymentLinkClosedParameters
            {
                InvoiceId = invoiceId,
                LinkId = request.LinkId,
                StaffId = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser?.Key,
                StaffName = GetStaffName() ?? "Staff"
            },
            cancellationToken);

        if (CrudError(result) is { } error) return error;

        return Ok(new { success = true });
    }

    /// <summary>
    /// Get all payment providers that support payment links.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of providers that support payment links.</returns>
    [HttpGet("payment-links/providers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<List<PaymentLinkProviderDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPaymentLinkProviders(CancellationToken cancellationToken = default)
    {
        var providers = await paymentLinkService.GetPaymentLinkProvidersAsync(cancellationToken);

        var result = providers.Select(p => new PaymentLinkProviderDto
        {
            Alias = p.Alias,
            DisplayName = p.DisplayName,
            IconHtml = p.IconHtml
        }).ToList();

        return Ok(result);
    }

    private static PaymentLinkInfoDto MapToDto(PaymentLinkInfo info) => new()
    {
        PaymentUrl = info.PaymentUrl,
        ProviderAlias = info.ProviderAlias,
        ProviderDisplayName = info.ProviderDisplayName,
        CreatedAt = info.CreatedAt,
        CreatedBy = info.CreatedBy,
        Amount = info.Amount,
        CurrencyCode = info.CurrencyCode,
        IsPaid = info.IsPaid,
        IsCancelled = info.IsCancelled,
        CanBePaidAgain = info.CanBePaidAgain,
        IsRefunded = info.IsRefunded,
        IsChargedBack = info.IsChargedBack,
        IsAmountStale = info.IsAmountStale,
        HasActiveLink = info.HasActiveLink,
        PaymentHold = info.PaymentHold is { } hold
            ? new PaymentLinkHoldDto
            {
                HoldId = hold.HoldId,
                Reason = hold.Reason,
                ProviderAlias = hold.ProviderAlias,
                InvoiceNumber = hold.InvoiceNumber,
                Message = hold.Message,
                CanAllowAnotherPayment = hold.CanAllowAnotherPayment
            }
            : null,
        StillLiveLinks = info.StillLiveLinks
            .Select(link => new LivePaymentLinkDto { LinkId = link.LinkId, ProviderName = link.ProviderName, CloseFailedUtc = link.CloseFailedUtc })
            .ToList()
    };

    private string? GetStaffName()
    {
        var currentUser = backOfficeSecurityAccessor.BackOfficeSecurity?.CurrentUser;
        return currentUser?.Name ?? currentUser?.Username ?? User.Identity?.Name;
    }

    private bool IsStoreScoped =>
        storeContext != null && !storeContext.GetScopeFilter().IsUnrestrictedAllStores;

    private async Task<IActionResult?> EnsureInvoiceInStoreScopeAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        if (!IsStoreScoped || invoiceService == null)
        {
            return null;
        }

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);
        if (invoice == null || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            return NotFound("Invoice not found.");
        }

        return null;
    }
}
