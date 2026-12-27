using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Authorization.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Dtos;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// API controller for managing payments in the backoffice
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class PaymentsApiController(
    IPaymentService paymentService,
    IInvoiceService invoiceService,
    ICurrencyService currencyService,
    IPaymentProviderManager paymentProviderManager,
    IRefundAuthorizationService? refundAuthorizationService = null,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null,
    IStoreContext? storeContext = null,
    IUnconfirmedRefundService? unconfirmedRefundService = null) : MerchelloApiControllerBase
{
    private readonly ICurrencyService _currencyService = currencyService;
    private readonly IPaymentProviderManager _paymentProviderManager = paymentProviderManager;
    /// <summary>
    /// Get all payments for an invoice
    /// </summary>
    [HttpGet("invoices/{invoiceId:guid}/payments")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<List<PaymentDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetInvoicePayments(Guid invoiceId, CancellationToken cancellationToken = default)
    {
        if (IsStoreScoped)
        {
            if (await EnsureInvoiceInStoreScopeAsync(invoiceId, cancellationToken) is { } scopeError)
            {
                return scopeError;
            }
        }
        else
        {
            // Verify invoice exists
            var invoiceExists = await invoiceService.InvoiceExistsAsync(invoiceId, cancellationToken);

            if (!invoiceExists)
            {
                return NotFound("Invoice not found.");
            }
        }

        var payments = await paymentService.GetPaymentsForInvoiceAsync(invoiceId, cancellationToken);

        // Return top-level payments plus any orphan refunds/chargebacks not attached to a parent payment
        var topLevelPayments = payments.Where(p =>
            p.PaymentType == PaymentType.Payment ||
            (p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund or PaymentType.Chargeback && !p.ParentPaymentId.HasValue));
        var toAnswer = unconfirmedRefundService == null
            ? null
            : await unconfirmedRefundService.GetPaymentsToAnswerAsync(invoiceId, cancellationToken);
        var result = new List<PaymentDto>();
        foreach (var payment in topLevelPayments)
        {
            var dto = await MapToPaymentDtoAsync(payment, cancellationToken);
            dto.HasUnconfirmedRefund = toAnswer?.Contains(payment.Id) == true;
            result.Add(dto);
        }

        return Ok(result);
    }

    /// <summary>
    /// Get a specific payment by ID
    /// </summary>
    [HttpGet("payments/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<PaymentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPayment(Guid id, CancellationToken cancellationToken = default)
    {
        var (payment, scopeError) = await EnsurePaymentInStoreScopeAsync(id, cancellationToken);
        if (scopeError != null)
        {
            return scopeError;
        }

        return Ok(await MapToPaymentDtoAsync(payment!, cancellationToken));
    }

    /// <summary>
    /// Get payment status for an invoice
    /// </summary>
    [HttpGet("invoices/{invoiceId:guid}/payment-status")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<PaymentStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPaymentStatus(Guid invoiceId, CancellationToken cancellationToken = default)
    {
        // Get invoice
        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, cancellationToken);

        if (invoice == null || !invoice.StoreId.MatchesStoreScope(storeContext))
        {
            return NotFound("Invoice not found.");
        }

        var payments = await paymentService.GetPaymentsForInvoiceAsync(invoiceId, cancellationToken);

        // Use centralized payment status calculation from PaymentService (includes store currency)
        var details = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

        // Calculate balance status (backend-provided to avoid frontend logic duplication)
        var (balanceStatus, balanceStatusCssClass, balanceStatusLabel) = InvoiceBalanceRule.Describe(invoice, details);

        return Ok(new PaymentStatusDto
        {
            InvoiceId = invoiceId,
            CurrencyCode = invoice.CurrencyCode,
            CurrencySymbol = invoice.CurrencySymbol,
            StoreCurrencyCode = invoice.StoreCurrencyCode,
            StoreCurrencySymbol = _currencyService.GetCurrency(invoice.StoreCurrencyCode).Symbol,
            Status = details.Status,
            StatusDisplay = details.StatusDisplay,
            StatusCssClass = details.Status.GetPaymentStatusCssClass(),
            InvoiceTotal = invoice.Total,
            InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
            TotalPaid = details.TotalPaid,
            TotalPaidInStoreCurrency = details.TotalPaidInStoreCurrency,
            TotalAuthorized = details.TotalAuthorized,
            TotalAuthorizedInStoreCurrency = details.TotalAuthorizedInStoreCurrency,
            HasActiveDispute = details.HasActiveDispute,
            TotalRefunded = details.TotalRefunded,
            TotalRefundedInStoreCurrency = details.TotalRefundedInStoreCurrency,
            TotalChargedBack = details.TotalChargedBack,
            TotalChargedBackInStoreCurrency = details.TotalChargedBackInStoreCurrency,
            NetPayment = details.NetPayment,
            NetPaymentInStoreCurrency = details.NetPaymentInStoreCurrency,
            BalanceDue = details.BalanceDue,
            BalanceDueInStoreCurrency = details.BalanceDueInStoreCurrency,
            CreditDue = details.CreditDue,
            CreditDueInStoreCurrency = details.CreditDueInStoreCurrency,
            BalanceStatus = balanceStatus,
            BalanceStatusCssClass = balanceStatusCssClass,
            BalanceStatusLabel = balanceStatusLabel,
            MaxRiskScore = details.MaxRiskScore,
            MaxRiskScoreSource = details.MaxRiskScoreSource,
            RiskLevel = details.RiskLevel,
            IsCancelled = invoice.IsCancelled,
            CanRecordPayment = ManualPaymentRule.IsOffered(invoice, payments.ToList(), paymentService)
        });
    }

    /// <summary>
    /// Get the form fields for recording manual payments.
    /// Used by backoffice modals to get payment method options from the provider.
    /// </summary>
    [HttpGet("payments/manual/form-fields")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersRead)]
    [ProducesResponseType<List<CheckoutFormFieldDto>>(StatusCodes.Status200OK)]
    public IActionResult GetManualPaymentFormFields()
    {
        // Return the manual payment form fields
        // These match what ManualPaymentProvider.GetManualPaymentFormFields() returns
        var result = new List<CheckoutFormFieldDto>
        {
            new()
            {
                Key = Constants.FormFields.PaymentMethod,
                Label = "Payment Method",
                FieldType = "select",
                IsRequired = true,
                Options =
                [
                    new SelectOption { Value = "cash", Label = "Cash" },
                    new SelectOption { Value = "check", Label = "Check" },
                    new SelectOption { Value = "bank_transfer", Label = "Bank Transfer" },
                    new SelectOption { Value = "credit_card_manual", Label = "Credit Card (Manual)" },
                    new SelectOption { Value = "paypal_manual", Label = "PayPal (Manual)" },
                    new SelectOption { Value = "other", Label = "Other" }
                ]
            },
            new()
            {
                Key = Constants.FormFields.Reference,
                Label = "Reference Number",
                Description = "Check number, transaction reference, etc.",
                FieldType = "text",
                IsRequired = false,
                Placeholder = "e.g., CHK-12345"
            },
            new()
            {
                Key = Constants.FormFields.Notes,
                Label = "Notes",
                FieldType = "textarea",
                IsRequired = false
            }
        };

        return Ok(result);
    }

    /// <summary>
    /// Record a manual/offline payment
    /// </summary>
    [HttpPost("invoices/{invoiceId:guid}/payments/manual")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<PaymentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RecordManualPayment(
        Guid invoiceId,
        [FromBody] RecordManualPaymentDto request,
        CancellationToken cancellationToken = default)
    {
        // PaymentMethod is required at controller level (basic input validation)
        // Amount validation is handled by PaymentService (business rule - single source of truth)
        if (string.IsNullOrWhiteSpace(request.PaymentMethod))
        {
            return BadRequest("PaymentMethod is required.");
        }

        if (await EnsureInvoiceInStoreScopeAsync(invoiceId, cancellationToken) is { } scopeError)
        {
            return scopeError;
        }

        var result = await paymentService.RecordManualPaymentAsync(
            new RecordManualPaymentParameters
            {
                InvoiceId = invoiceId,
                Amount = request.Amount,
                PaymentMethod = request.PaymentMethod,
                Reference = request.Reference,
                DateReceived = request.DateReceived,
                Description = request.Description,
                IdempotencyKey = request.IdempotencyKey
            },
            cancellationToken);

        if (CrudError(result) is { } error) return error;

        return Ok(await MapToPaymentDtoAsync(result.ResultObject!, cancellationToken));
    }

    /// <summary>
    /// Process a refund for a payment
    /// </summary>
    [HttpPost("payments/{id:guid}/refund")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.PaymentsRefund)]
    [ProducesResponseType<PaymentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ProcessRefund(
        Guid id,
        [FromBody] ProcessRefundDto request,
        CancellationToken cancellationToken = default)
    {
        if (request.Amount.HasValue && request.Amount.Value <= 0)
        {
            return BadRequest("Refund amount must be greater than zero.");
        }

        if (IsStoreScoped)
        {
            var (_, scopeError) = await EnsurePaymentInStoreScopeAsync(id, cancellationToken);
            if (scopeError != null)
            {
                return scopeError;
            }
        }

        var currentUser = currentUserPermissionService?.GetCurrentUser();

        // Enforce per-group refund cap (in store currency) before touching any payment provider.
        // Authoritative re-evaluation also runs inside PaymentService's per-invoice refund lock.
        if (refundAuthorizationService == null)
        {
            return Forbid();
        }

        if (currentUser == null)
        {
            return Unauthorized("Unable to resolve authenticated backoffice user to verify refund authorization.");
        }

        var decision = await refundAuthorizationService.AuthorizeRefundAsync(
            new AuthorizeRefundParameters
            {
                User = currentUser,
                PaymentId = id,
                RequestedAmount = request.Amount
            },
            cancellationToken);

        if (!decision.IsAllowed)
        {
            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = "Refund limit exceeded",
                Detail = decision.DenialReason ?? "You are not authorized to issue a refund of this amount."
            };
            problem.Extensions["requestedAmountInStoreCurrency"] = decision.RequestedAmountInStoreCurrency;
            problem.Extensions["existingRefundedInStoreCurrency"] = decision.ExistingRefundedInStoreCurrency;
            problem.Extensions["maxRefundAmount"] = decision.EffectiveCap.MaxRefundAmount;
            problem.Extensions["storeCurrencyCode"] = decision.StoreCurrencyCode;
            problem.Extensions["enforcePerInvoiceCumulative"] = decision.EffectiveCap.EnforcePerInvoiceCumulative;

            return StatusCode(StatusCodes.Status403Forbidden, problem);
        }

        // Reason validation is handled by PaymentService (business rule - single source of truth)
        Core.Shared.Models.CrudResult<Payment> result;

        if (request.IsManualRefund)
        {
            // Manual refund - delegate full remaining ceiling calculation to PaymentService inside the refund lock
            result = await paymentService.RecordManualRefundAsync(new RecordManualRefundParameters
            {
                PaymentId = id,
                Amount = request.Amount ?? 0m,
                RefundRemainingBalance = !request.Amount.HasValue,
                Reason = request.Reason,
                IdempotencyKey = request.IdempotencyKey,
                AuthorizingUser = currentUser
            }, cancellationToken);
        }
        else
        {
            // Process refund via provider
            result = await paymentService.ProcessRefundAsync(new ProcessRefundParameters
            {
                PaymentId = id,
                Amount = request.Amount,
                Reason = request.Reason,
                IdempotencyKey = request.IdempotencyKey,
                AuthorizingUser = currentUser
            }, cancellationToken);
        }

        if (!result.Success)
        {
            var errorMessage = result.Messages
                .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message;
            if (IsRefundAuthorizationError(errorMessage))
            {
                return RefundLimitExceeded(errorMessage);
            }

            if (CrudError(result) is { } error) return error;
        }

        return Ok(await MapToPaymentDtoAsync(result.ResultObject!, cancellationToken));
    }

    /// <summary>
    /// Record what became of a refund that got no clear answer from the payment gateway, or send it again.
    /// </summary>
    [HttpPost("payments/{id:guid}/unconfirmed-refunds/{refundId:guid}/resolve")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.PaymentsRefund)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResolveUnconfirmedRefund(
        Guid id,
        Guid refundId,
        [FromBody] ResolveUnconfirmedRefundDto request,
        CancellationToken cancellationToken = default)
    {
        var (_, scopeError) = await EnsurePaymentInStoreScopeAsync(id, cancellationToken);
        if (scopeError != null)
        {
            return scopeError;
        }

        if (unconfirmedRefundService == null || refundAuthorizationService == null)
        {
            return Forbid();
        }

        if (currentUserPermissionService?.GetCurrentUser() is not { } currentUser)
        {
            return Unauthorized("Unable to resolve authenticated backoffice user to verify refund authorization.");
        }

        var result = await unconfirmedRefundService.ResolveAsync(new ResolveUnconfirmedRefundParameters
        {
            PaymentId = id,
            RefundId = refundId,
            Action = request.Action,
            AuthorizingUser = currentUser
        }, cancellationToken);
        var errorMessage = result.Messages.FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message;
        if (IsRefundAuthorizationError(errorMessage))
        {
            return RefundLimitExceeded(errorMessage);
        }

        return CrudError(result) ?? NoContent();
    }

    /// <summary>
    /// Manually resolves an open payment dispute (won or lost) or marks a lost chargeback as won on appeal.
    /// Used for gateways that do not emit a resolution webhook (such as Quickpay disputes or WorldPay reversals).
    /// </summary>
    [HttpPost("payments/{id:guid}/dispute/resolve")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<PaymentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResolveDispute(
        Guid id,
        [FromBody] ResolvePaymentDisputeDto? request,
        CancellationToken cancellationToken = default)
    {
        var (_, scopeError) = await EnsurePaymentInStoreScopeAsync(id, cancellationToken);
        if (scopeError != null)
        {
            return scopeError;
        }

        if (request == null || string.IsNullOrWhiteSpace(request.Outcome))
        {
            return BadRequest("Dispute outcome ('won' or 'lost') is required.");
        }

        if (currentUserPermissionService?.GetCurrentUser() is not { } currentUser)
        {
            return Unauthorized("Unable to resolve authenticated backoffice user.");
        }

        var resolvedBy = !string.IsNullOrWhiteSpace(currentUser.Name)
            ? currentUser.Name
            : currentUser.Username;

        var result = await paymentService.ResolvePaymentDisputeManuallyAsync(new ResolvePaymentDisputeParameters
        {
            PaymentId = id,
            Outcome = request.Outcome,
            Amount = request.Amount,
            Reason = request.Reason,
            ResolvedBy = resolvedBy
        }, cancellationToken);

        if (CrudError(result) is { } error)
        {
            return error;
        }

        var dto = await MapToPaymentDtoAsync(result.ResultObject!, cancellationToken);
        return Ok(dto);
    }

    /// <summary>
    /// Preview a refund calculation without processing it.
    /// Returns calculated amounts and provider capabilities for UI preview.
    /// </summary>
    [HttpPost("payments/{id:guid}/preview-refund")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.PaymentsRefund)]
    [ProducesResponseType<RefundPreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PreviewRefund(
        Guid id,
        [FromBody] PreviewRefundRequestDto? request,
        CancellationToken cancellationToken = default)
    {
        if (IsStoreScoped)
        {
            var (_, scopeError) = await EnsurePaymentInStoreScopeAsync(id, cancellationToken);
            if (scopeError != null)
            {
                return scopeError;
            }
        }

        var result = await paymentService.PreviewRefundAsync(new PreviewRefundParameters
        {
            PaymentId = id,
            Amount = request?.Amount,
            Percentage = request?.Percentage,
            ViewingUser = currentUserPermissionService?.GetCurrentUser()
        }, cancellationToken);

        if (CrudError(result) is { } error) return error;

        var preview = result.ResultObject!;
        if (refundAuthorizationService != null && currentUserPermissionService?.GetCurrentUser() is { } currentUser)
        {
            var decision = await refundAuthorizationService.AuthorizeRefundAsync(
                new AuthorizeRefundParameters
                {
                    User = currentUser,
                    PaymentId = id,
                    RequestedAmount = preview.RequestedAmount
                },
                cancellationToken);

            preview.RequestedAmountInStoreCurrency = decision.RequestedAmountInStoreCurrency;
            preview.StoreCurrencyCode = decision.StoreCurrencyCode;
            preview.StoreCurrencySymbol = decision.StoreCurrencySymbol;
            preview.UserMaxRefundAmount = decision.EffectiveCap.IsUnlimited ? null : decision.EffectiveCap.MaxRefundAmount;
            preview.EnforceRefundCapPerInvoice = decision.EffectiveCap.EnforcePerInvoiceCumulative;
            preview.ExistingRefundedInStoreCurrency = decision.ExistingRefundedInStoreCurrency;
            preview.IsRefundLimitExceeded = !decision.IsAllowed;
            preview.RefundLimitExceededReason = decision.IsAllowed ? null : decision.DenialReason;
        }

        return Ok(preview);
    }

    /// <summary>
    /// Capture an authorized payment (full or partial) via its payment provider or locally as a manual capture.
    /// </summary>
    [HttpPost("payments/{id:guid}/capture")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<PaymentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CapturePayment(
        Guid id,
        [FromBody] CapturePaymentDto? request,
        CancellationToken cancellationToken = default)
    {
        if (request?.Amount is <= 0)
        {
            return BadRequest("Capture amount must be greater than zero.");
        }

        if (IsStoreScoped)
        {
            var (_, scopeError) = await EnsurePaymentInStoreScopeAsync(id, cancellationToken);
            if (scopeError != null)
            {
                return scopeError;
            }
        }

        var result = await paymentService.CapturePaymentAsync(new CapturePaymentParameters
        {
            PaymentId = id,
            Amount = request?.Amount,
            IsManualCapture = request?.IsManualCapture ?? false,
            IdempotencyKey = request?.IdempotencyKey
        }, cancellationToken);

        if (CrudError(result) is { } error) return error;

        return Ok(await MapToPaymentDtoAsync(result.ResultObject!, cancellationToken));
    }

    /// <summary>
    /// Void/release an authorized payment prior to capture.
    /// </summary>
    [HttpPost("payments/{id:guid}/void")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWrite)]
    [ProducesResponseType<PaymentDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> VoidPayment(
        Guid id,
        [FromBody] VoidPaymentDto? request,
        CancellationToken cancellationToken = default)
    {
        if (IsStoreScoped)
        {
            var (_, scopeError) = await EnsurePaymentInStoreScopeAsync(id, cancellationToken);
            if (scopeError != null)
            {
                return scopeError;
            }
        }

        var result = await paymentService.VoidAuthorizationAsync(new VoidPaymentParameters
        {
            PaymentId = id,
            Reason = request?.Reason,
            IsManualVoid = request?.IsManualVoid ?? false
        }, cancellationToken);

        if (CrudError(result) is { } error) return error;

        return Ok(await MapToPaymentDtoAsync(result.ResultObject!, cancellationToken));
    }

    // ============================================
    // Mapping Helpers
    // ============================================

    private async Task<PaymentDto> MapToPaymentDtoAsync(Payment payment, CancellationToken cancellationToken = default)
    {
        var refundableAmount = payment.GetRefundableAmount();
        var refundedAmount = _currencyService.Round(payment.GetRefundedAmount(), payment.CurrencyCode);
        var chargedBackAmount = _currencyService.Round(payment.GetChargedBackAmount(), payment.CurrencyCode);

        // Determine provider refund and capture capabilities
        var (canRefundViaProvider, reason, supportsPartialRefunds) =
            await GetProviderRefundCapabilityAsync(payment, cancellationToken);
        var (canCaptureViaProvider, cannotCaptureReason) =
            await GetProviderCaptureCapabilityAsync(payment, cancellationToken);

        // Map child refunds (recursively)
        List<PaymentDto>? refunds = null;
        if (payment.Refunds != null)
        {
            refunds = [];
            foreach (var refund in payment.Refunds.OrderBy(r => r.DateCreated))
            {
                refunds.Add(await MapToPaymentDtoAsync(refund, cancellationToken));
            }
        }

        var captureStatusLabel = payment.CaptureStatus switch
        {
            PaymentCaptureStatus.Authorized => "Authorized",
            PaymentCaptureStatus.Voided => "Voided",
            _ => "Captured"
        };

        return new PaymentDto
        {
            Id = payment.Id,
            InvoiceId = payment.InvoiceId,
            Amount = payment.Amount,
            CurrencyCode = payment.CurrencyCode,
            CurrencySymbol = _currencyService.GetCurrency(payment.CurrencyCode).Symbol,
            AmountInStoreCurrency = payment.AmountInStoreCurrency,
            SettlementCurrencyCode = payment.SettlementCurrencyCode,
            SettlementExchangeRate = payment.SettlementExchangeRate,
            SettlementAmount = payment.SettlementAmount,
            SettlementExchangeRateSource = payment.SettlementExchangeRateSource,
            PaymentMethod = payment.PaymentMethod,
            PaymentProviderAlias = payment.PaymentProviderAlias,
            PaymentType = payment.PaymentType,
            TransactionId = payment.TransactionId,
            Description = payment.Description,
            IsPaymentSuccessful = payment.PaymentSuccess,
            RefundReason = payment.RefundReason,
            ParentPaymentId = payment.ParentPaymentId,
            DateCreated = payment.DateCreated,
            RiskScore = payment.RiskScore,
            RiskScoreSource = payment.RiskScoreSource,
            RiskLevel = PaymentStatusDetails.GetRiskLevel(payment.RiskScore),
            RefundableAmount = Math.Max(0m, refundableAmount),
            RefundedAmount = refundedAmount,
            ChargedBackAmount = chargedBackAmount,
            CanRefundViaProvider = canRefundViaProvider,
            CannotRefundViaProviderReason = reason,
            SupportsPartialRefunds = supportsPartialRefunds,
            CaptureStatus = payment.CaptureStatus,
            CaptureStatusLabel = captureStatusLabel,
            AuthorizedAmount = payment.PaymentType == PaymentType.Payment ? payment.AuthorizedAmount : null,
            DateCapturedUtc = payment.DateCapturedUtc,
            CanCaptureViaProvider = canCaptureViaProvider,
            CannotCaptureViaProviderReason = cannotCaptureReason,
            CanVoidAuthorization = payment.PaymentType == PaymentType.Payment &&
                                   payment.PaymentSuccess &&
                                   payment.CaptureStatus == PaymentCaptureStatus.Authorized,
            IsDisputed = payment.IsDisputed,
            DisputeStatus = payment.DisputeStatus,
            DisputeReason = payment.DisputeReason,
            DateDisputedUtc = payment.DateDisputedUtc,
            Refunds = refunds
        };
    }

    private async Task<(bool CanCapture, string? Reason)> GetProviderCaptureCapabilityAsync(
        Payment payment,
        CancellationToken cancellationToken)
    {
        if (payment.PaymentType != PaymentType.Payment ||
            !payment.PaymentSuccess ||
            payment.CaptureStatus != PaymentCaptureStatus.Authorized)
        {
            return (false, null);
        }

        if (string.IsNullOrEmpty(payment.PaymentProviderAlias) ||
            string.Equals(payment.PaymentProviderAlias, "manual", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Use Mark Captured for this payment.");
        }

        var provider = await _paymentProviderManager.GetProviderAsync(
            payment.PaymentProviderAlias,
            requireEnabled: false,
            cancellationToken);

        if (provider == null)
        {
            return (false, $"The payment provider '{payment.PaymentProviderAlias}' is no longer installed. Use Mark Captured instead.");
        }

        if (!provider.Metadata.SupportsAuthAndCapture)
        {
            return (false, $"The '{provider.Metadata.DisplayName}' provider does not support auth-and-capture via API. Use Mark Captured instead.");
        }

        return (true, null);
    }

    /// <summary>
    /// Determines whether a payment can be refunded via its original provider.
    /// </summary>
    private async Task<(bool CanRefund, string? Reason, bool SupportsPartial)> GetProviderRefundCapabilityAsync(
        Payment payment,
        CancellationToken cancellationToken)
    {
        // Not a refundable payment type (refunds, uncaptured authorizations, voided or failed payments can't be refunded)
        if (payment.PaymentType != PaymentType.Payment ||
            !payment.PaymentSuccess ||
            payment.CaptureStatus != PaymentCaptureStatus.Captured)
        {
            return (false, null, false);
        }

        // No provider alias = manual payment (use manual refund, no reason needed)
        if (string.IsNullOrEmpty(payment.PaymentProviderAlias) ||
            string.Equals(payment.PaymentProviderAlias, "manual", StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, false);
        }

        // Check if provider exists (don't require enabled - allow refunds even if provider is disabled)
        var provider = await _paymentProviderManager.GetProviderAsync(
            payment.PaymentProviderAlias,
            requireEnabled: false,
            cancellationToken);

        if (provider == null)
        {
            return (false,
                $"The payment provider '{payment.PaymentProviderAlias}' is no longer installed. " +
                "Use manual refund to record a refund processed directly with the provider.",
                false);
        }

        if (!provider.Metadata.SupportsRefunds)
        {
            return (false,
                $"The '{provider.Metadata.DisplayName}' provider does not support refunds. " +
                "Use manual refund to record a refund processed directly with the provider.",
                false);
        }

        // Provider can refund
        return (true, null, provider.Metadata.SupportsPartialRefunds);
    }

    private ObjectResult RefundLimitExceeded(string? message) =>
        StatusCode(StatusCodes.Status403Forbidden, new ProblemDetails
        {
            Status = StatusCodes.Status403Forbidden,
            Title = "Refund limit exceeded",
            Detail = message ?? "You are not authorized to issue a refund of this amount."
        });

    private static bool IsRefundAuthorizationError(string? message) =>
        !string.IsNullOrWhiteSpace(message) &&
        (message.Contains("refund limit", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("permission to process refunds", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("not authorized to issue a refund", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("verify your refund limit", StringComparison.OrdinalIgnoreCase));

    private bool IsStoreScoped =>
        storeContext != null && !storeContext.GetScopeFilter().IsUnrestrictedAllStores;

    private async Task<IActionResult?> EnsureInvoiceInStoreScopeAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        if (!IsStoreScoped)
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

    private async Task<(Payment? Payment, IActionResult? Error)> EnsurePaymentInStoreScopeAsync(
        Guid paymentId,
        CancellationToken cancellationToken)
    {
        var payment = await paymentService.GetPaymentAsync(paymentId, cancellationToken);
        if (payment == null)
        {
            return (null, NotFound());
        }

        if (IsStoreScoped)
        {
            var invoice = await invoiceService.GetInvoiceAsync(payment.InvoiceId, cancellationToken);
            if (invoice == null || !invoice.StoreId.MatchesStoreScope(storeContext))
            {
                return (null, NotFound());
            }
        }

        return (payment, null);
    }
}
