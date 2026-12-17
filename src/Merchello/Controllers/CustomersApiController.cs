using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public class CustomersApiController(
    ICustomerService customerService,
    ICustomerSegmentService segmentService,
    IStatementService statementService,
    IOptions<MerchelloSettings> settings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICustomerAddressService? customerAddressService = null,
    ICustomerMergeService? customerMergeService = null,
    ICustomerPrivacyService? customerPrivacyService = null,
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null) : MerchelloApiControllerBase
{
    private static readonly JsonSerializerOptions DsarJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Get paginated list of customers with optional search
    /// </summary>
    [HttpGet("customers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersRead)]
    [ProducesResponseType<CustomerPageDto>(StatusCodes.Status200OK)]
    public async Task<CustomerPageDto> GetCustomers(
        [FromQuery] string? search,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] bool includeAnonymized = false,
        [FromQuery] string? marketingStatus = null,
        CancellationToken ct = default)
    {
        return await customerService.GetPagedAsync(new CustomerQueryParameters
        {
            Search = search,
            Page = page,
            PageSize = pageSize,
            IncludeAnonymized = includeAnonymized,
            MarketingStatus = marketingStatus
        }, ct);
    }

    /// <summary>
    /// Manually create a new customer
    /// </summary>
    [HttpPost("customers")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<CustomerListItemDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> CreateCustomer([FromBody] CreateCustomerDto dto, CancellationToken ct)
    {
        var result = await customerService.CreateAsync(new CreateCustomerParameters
        {
            Email = dto.Email,
            FirstName = dto.FirstName,
            LastName = dto.LastName,
            Phone = dto.Phone,
            Notes = dto.Notes,
            TaxExempt = dto.TaxExempt,
            TaxExemptionNumber = dto.TaxExemptionNumber,
            PreferredCulture = dto.PreferredCulture,
            MemberKey = dto.MemberKey,
            Tags = dto.Tags,
            IsFlagged = dto.IsFlagged,
            AcceptsMarketing = dto.AcceptsMarketing,
            MarketingConsentSource = dto.AcceptsMarketing ? Constants.MarketingConsentSources.Backoffice : null,
            HasAccountTerms = dto.HasAccountTerms,
            PaymentTermsDays = dto.PaymentTermsDays,
            CreditLimit = dto.CreditLimit
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            var errorMessage = result.Messages.FirstOrDefault()?.Message ?? "Failed to create customer.";
            if (errorMessage.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(errorMessage);
            }

            return BadRequest(errorMessage);
        }

        var createdDto = await customerService.GetDtoByIdAsync(result.ResultObject.Id, ct);
        return CreatedAtAction(nameof(GetCustomer), new { id = result.ResultObject.Id }, createdDto);
    }

    /// <summary>
    /// Get a single customer by ID
    /// </summary>
    [HttpGet("customers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersRead)]
    [ProducesResponseType<CustomerListItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCustomer(Guid id, CancellationToken ct)
    {
        var customer = await customerService.GetDtoByIdAsync(id, ct);
        if (customer == null)
        {
            return NotFound();
        }

        return Ok(customer);
    }

    /// <summary>
    /// Update a customer
    /// </summary>
    [HttpPut("customers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<CustomerListItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateCustomer(Guid id, [FromBody] UpdateCustomerDto dto, CancellationToken ct)
    {
        var parameters = new UpdateCustomerParameters
        {
            Id = id,
            Email = dto.Email,
            FirstName = dto.FirstName,
            LastName = dto.LastName,
            Phone = dto.Phone,
            Notes = dto.Notes,
            TaxExempt = dto.TaxExempt,
            TaxExemptionNumber = dto.TaxExemptionNumber,
            ClearTaxExemptionNumber = dto.ClearTaxExemptionNumber,
            PreferredCulture = dto.PreferredCulture,
            ClearPreferredCulture = dto.ClearPreferredCulture,
            MemberKey = dto.MemberKey,
            ClearMemberKey = dto.ClearMemberKey,
            Tags = dto.Tags,
            IsFlagged = dto.IsFlagged,
            AcceptsMarketing = dto.AcceptsMarketing,
            CancelPendingMarketingConfirmation = dto.CancelPendingMarketingConfirmation ?? false,
            MarketingConsentSource = (dto.AcceptsMarketing.HasValue || dto.CancelPendingMarketingConfirmation == true)
                ? Constants.MarketingConsentSources.Backoffice
                : null,
            HasAccountTerms = dto.HasAccountTerms,
            PaymentTermsDays = dto.PaymentTermsDays,
            ClearPaymentTermsDays = dto.ClearPaymentTermsDays,
            CreditLimit = dto.CreditLimit,
            ClearCreditLimit = dto.ClearCreditLimit
        };

        var result = await customerService.UpdateAsync(parameters, ct);
        if (CrudError(result) is { } error) return error;

        // Fetch the DTO to get the correct order count
        var customer = await customerService.GetDtoByIdAsync(id, ct);
        return Ok(customer);
    }

    /// <summary>
    /// Re-send a marketing double-opt-in confirmation email for a customer currently awaiting confirmation.
    /// Supersedes previously issued confirmation links.
    /// </summary>
    [HttpPost("customers/{id:guid}/resend-marketing-confirmation")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<CustomerListItemDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ResendMarketingConfirmation(Guid id, CancellationToken ct)
    {
        var result = await customerService.ResendMarketingConfirmationAsync(id, ct);
        if (!result.Success || result.ResultObject == null)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to resend marketing confirmation.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        var customer = await customerService.GetDtoByIdAsync(id, ct);
        return Ok(customer);
    }

    /// <summary>
    /// Get saved addresses for a customer
    /// </summary>
    [HttpGet("customers/{id:guid}/addresses")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWriteOrCustomersRead)]
    [ProducesResponseType<List<CustomerAddressDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCustomerAddresses(Guid id, CancellationToken ct)
    {
        var customer = await customerService.GetByIdAsync(id, ct);
        if (customer == null)
        {
            return NotFound("Customer not found");
        }

        var addresses = customerAddressService != null
            ? await customerAddressService.GetByCustomerIdAsync(id, ct)
            : [];
        return Ok(addresses);
    }

    /// <summary>
    /// Search customers for segment member and draft order pickers (supports excluding IDs)
    /// </summary>
    [HttpGet("customers/search")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersWriteOrCustomersRead)]
    [ProducesResponseType<CustomerPageDto>(StatusCodes.Status200OK)]
    public async Task<CustomerPageDto> SearchCustomers(
        [FromQuery] string? search = null,
        [FromQuery] string? excludeIds = null,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        HashSet<Guid>? excludeIdSet = null;
        if (!string.IsNullOrWhiteSpace(excludeIds))
        {
            excludeIdSet = excludeIds.Split(',')
                .Select(id => Guid.TryParse(id.Trim(), out var guid) ? guid : (Guid?)null)
                .Where(g => g.HasValue)
                .Select(g => g!.Value)
                .ToHashSet();
        }

        return await customerService.GetPagedAsync(new CustomerQueryParameters
        {
            Search = search,
            Page = 1,
            PageSize = pageSize,
            ExcludeIds = excludeIdSet
        }, ct);
    }

    /// <summary>
    /// Get all unique tags across all customers (for autocomplete)
    /// </summary>
    [HttpGet("customers/tags")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersRead)]
    [ProducesResponseType<List<string>>(StatusCodes.Status200OK)]
    public async Task<List<string>> GetAllTags([FromQuery] int maxResults = 1000, CancellationToken ct = default)
    {
        var tags = await customerService.GetAllUniqueTagsAsync(ct);
        return tags.Take(maxResults).ToList();
    }

    /// <summary>
    /// Get segments that a customer belongs to (by email)
    /// </summary>
    [HttpGet("customers/segments")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersReadOrCustomersRead)]
    [ProducesResponseType<List<CustomerSegmentBadgeDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCustomerSegments([FromQuery] string email, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return BadRequest("Email is required");
        }

        var customer = await customerService.GetByEmailAsync(email, ct);
        if (customer == null)
        {
            return NotFound("Customer not found");
        }

        var segmentIds = await segmentService.GetCustomerSegmentIdsAsync(customer.Id, ct);
        var segments = await segmentService.GetByIdsAsync(segmentIds, ct);

        var badges = segments
            .Where(s => s.IsActive)
            .Select(s => new CustomerSegmentBadgeDto
            {
                Id = s.Id,
                Name = s.Name,
                SegmentType = s.SegmentType
            })
            .ToList();

        return Ok(badges);
    }

    /// <summary>
    /// Get outstanding balance summary for a customer
    /// </summary>
    [HttpGet("customers/{id:guid}/outstanding")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersReadOrCustomersRead)]
    [ProducesResponseType<OutstandingBalanceDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOutstandingBalance(Guid id, CancellationToken ct)
    {
        var customer = await customerService.GetByIdAsync(id, ct);
        if (customer == null)
        {
            return NotFound("Customer not found");
        }

        var balance = await statementService.GetOutstandingBalanceAsync(id, ct);
        return Ok(balance);
    }

    /// <summary>
    /// Get outstanding (unpaid) invoices for a customer
    /// </summary>
    [HttpGet("customers/{id:guid}/outstanding/invoices")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersReadOrCustomersRead)]
    [ProducesResponseType<List<OrderListItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetOutstandingInvoices(Guid id, CancellationToken ct)
    {
        var customer = await customerService.GetByIdAsync(id, ct);
        if (customer == null)
        {
            return NotFound("Customer not found");
        }

        var invoices = await statementService.GetOutstandingInvoicesForCustomerAsync(id, ct);
        return Ok(invoices);
    }

    /// <summary>
    /// Generate a PDF statement for a customer
    /// </summary>
    [HttpGet("customers/{id:guid}/statement")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersExport)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GenerateStatement(
        Guid id,
        [FromQuery] DateTime? periodStart,
        [FromQuery] DateTime? periodEnd,
        CancellationToken ct)
    {
        if (periodStart.HasValue && periodEnd.HasValue && periodStart.Value.Date > periodEnd.Value.Date)
        {
            return BadRequest("Period start date must be on or before end date.");
        }

        var customer = await customerService.GetByIdAsync(id, ct);
        if (customer == null)
        {
            return NotFound("Customer not found");
        }

        var runtimeSettings = storeSettingsService != null
            ? await storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var effectiveStore = runtimeSettings?.Merchello.Store ?? settings.Value.Store;
        var parameters = new GenerateStatementParameters
        {
            CustomerId = id,
            PeriodStart = periodStart,
            PeriodEnd = periodEnd,
            CompanyName = effectiveStore.Name,
            CompanyAddress = effectiveStore.Address
        };

        var pdf = await statementService.GenerateStatementPdfAsync(parameters, ct);

        var nameParts = new[] { customer.FirstName?.Trim(), customer.LastName?.Trim() }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToArray();
        var rawCustomerName = nameParts.Length > 0
            ? string.Join("-", nameParts)
            : customer.Email;
        var safeCustomerName = Regex.Replace(rawCustomerName ?? "customer", @"[^A-Za-z0-9._-]+", "-")
            .Trim('-');
        if (string.IsNullOrWhiteSpace(safeCustomerName))
        {
            safeCustomerName = "customer";
        }
        var fileName = $"Statement-{safeCustomerName}-{DateTime.UtcNow:yyyy-MM-dd}.pdf";

        return File(pdf, "application/pdf", fileName);
    }

    /// <summary>
    /// Permanently delete a customer with zero financial or legal history.
    /// Customers with invoices, subscriptions, returns, or active-balance gift cards return 409 Conflict
    /// and must use GDPR Erasure / Anonymization instead.
    /// </summary>
    [HttpDelete("customers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersErase)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteCustomer(Guid id, CancellationToken ct)
    {
        var result = await customerService.DeleteAsync(id, ct);
        if (!result.Success)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to delete customer.";
            if (message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(message);
            }

            if (message.Contains("existing", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("GDPR", StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(message);
            }

            return BadRequest(message);
        }

        return NoContent();
    }

    /// <summary>
    /// Preview merging a source customer into a surviving target customer.
    /// </summary>
    [HttpPost("customers/merge/preview")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<CustomerMergePreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PreviewMergeCustomers(
        [FromBody] MergeCustomersPreviewRequestDto request,
        CancellationToken ct)
    {
        if (customerMergeService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer merge service is unavailable.");
        }

        var result = await customerMergeService.PreviewMergeAsync(
            request.SourceCustomerId,
            request.TargetCustomerId,
            ct);

        if (!result.Success || result.ResultObject == null)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to preview customer merge.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Execute an atomic merge of a source customer into a surviving target customer.
    /// </summary>
    [HttpPost("customers/merge")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<CustomerMergeResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> MergeCustomers(
        [FromBody] MergeCustomersDto request,
        CancellationToken ct)
    {
        if (customerMergeService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer merge service is unavailable.");
        }

        var currentUser = backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser;
        var parameters = new MergeCustomersParameters
        {
            SourceCustomerId = request.SourceCustomerId,
            TargetCustomerId = request.TargetCustomerId,
            MemberKeyStrategy = request.Resolution?.MemberKeyStrategy,
            MarketingStrategy = request.Resolution?.MarketingStrategy ?? Core.Customers.Models.MergeMarketingStrategy.OptInIfEither,
            AccountTermsStrategy = request.Resolution?.AccountTermsStrategy ?? Core.Customers.Models.MergeAccountTermsStrategy.KeepTarget,
            NotesStrategy = request.Resolution?.NotesStrategy ?? Core.Customers.Models.MergeNotesStrategy.AppendSource,
            ReSignDownloadLinks = request.Resolution?.ReSignDownloadLinks ?? true,
            ActorUserId = currentUser?.Key,
            ActorUserName = currentUser?.Name ?? currentUser?.Username,
            ActorUserEmail = currentUser?.Email
        };

        var result = await customerMergeService.MergeAsync(parameters, ct);
        if (!result.Success || result.ResultObject == null)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to merge customers.";
            if (message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(message);
            }

            if (message.Contains("Conflict:", StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(message);
            }

            return BadRequest(message);
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Get GDPR privacy footprint summary, active blockers, and delete vs anonymization eligibility.
    /// </summary>
    [HttpGet("customers/{id:guid}/privacy-summary")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersRead)]
    [ProducesResponseType<CustomerPrivacySummaryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPrivacySummary(Guid id, CancellationToken ct)
    {
        if (customerPrivacyService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer privacy service is unavailable.");
        }

        var result = await customerPrivacyService.GetPrivacySummaryAsync(id, ct);
        if (!result.Success || result.ResultObject == null)
        {
            return NotFound(result.Messages.FirstOrDefault()?.Message ?? "Customer not found.");
        }

        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Download a portable GDPR Art. 15 / Art. 20 Data Subject Access Request (DSAR) JSON package.
    /// </summary>
    [HttpGet("customers/{id:guid}/dsar-export")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersExport)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadDsarExport(
        Guid id,
        [FromQuery] bool includeOperationalLogs = true,
        [FromQuery] bool includeInternalNotes = false,
        CancellationToken ct = default)
    {
        if (customerPrivacyService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer privacy service is unavailable.");
        }

        var currentUser = backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser;
        var result = await customerPrivacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters
        {
            CustomerId = id,
            IncludeOperationalLogs = includeOperationalLogs,
            IncludeInternalNotes = includeInternalNotes,
            ActorUserId = currentUser?.Key,
            ActorUserName = currentUser?.Name ?? currentUser?.Username,
            ActorUserEmail = currentUser?.Email
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to generate DSAR export.";
            return message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? NotFound(message)
                : BadRequest(message);
        }

        var json = JsonSerializer.Serialize(result.ResultObject, DsarJsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);
        var fileName = $"dsar-customer-{id:N}-{DateTime.UtcNow:yyyy-MM-dd}.json";

        return File(bytes, "application/json; charset=utf-8", fileName);
    }

    /// <summary>
    /// Execute GDPR Right-to-Erasure / PII anonymization for a customer while preserving financial & tax ledger totals.
    /// </summary>
    [HttpPost("customers/{id:guid}/erase")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersErase)]
    [ProducesResponseType<CustomerErasureResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> EraseCustomer(
        Guid id,
        [FromBody] EraseCustomerDto request,
        CancellationToken ct)
    {
        if (customerPrivacyService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer privacy service is unavailable.");
        }

        var currentUser = backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser;
        var result = await customerPrivacyService.EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = id,
            Reason = request.Reason,
            ConfirmationEmail = request.ConfirmationEmail,
            DeleteLinkedMember = request.DeleteLinkedMember,
            AllowEraseWithOpenOrders = request.AllowEraseWithOpenOrders,
            ScrubInvoiceStaffNotes = request.ScrubInvoiceStaffNotes,
            ActorUserId = currentUser?.Key,
            ActorUserName = currentUser?.Name ?? currentUser?.Username,
            ActorUserEmail = currentUser?.Email
        }, ct);

        if (!result.Success || result.ResultObject == null)
        {
            var message = result.Messages.FirstOrDefault()?.Message ?? "Failed to erase customer.";
            if (message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return NotFound(message);
            }

            if (message.Contains("Conflict:", StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(message);
            }

            return BadRequest(message);
        }

        return Ok(result.ResultObject);
    }

    [HttpPost("customers/{id:guid}/addresses")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<CustomerAddressDto>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CreateCustomerAddress(
        Guid id,
        [FromBody] CreateCustomerAddressDto dto,
        CancellationToken ct = default)
    {
        if (customerAddressService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer address service is unavailable.");
        }

        var result = await customerAddressService.CreateAsync(id, dto, ct);
        if (!result.Success || result.ResultObject == null)
        {
            var msg = result.Messages.FirstOrDefault()?.Message ?? "Unable to create address.";
            return msg.Contains("not found", StringComparison.OrdinalIgnoreCase) ? NotFound(msg) : BadRequest(msg);
        }

        return StatusCode(StatusCodes.Status201Created, result.ResultObject);
    }

    [HttpPut("customers/{id:guid}/addresses/{addressId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<CustomerAddressDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateCustomerAddress(
        Guid id,
        Guid addressId,
        [FromBody] UpdateCustomerAddressDto dto,
        CancellationToken ct = default)
    {
        if (customerAddressService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer address service is unavailable.");
        }

        var result = await customerAddressService.UpdateAsync(id, addressId, dto, ct);
        if (!result.Success || result.ResultObject == null)
        {
            var msg = result.Messages.FirstOrDefault()?.Message ?? "Unable to update address.";
            return msg.Contains("not found", StringComparison.OrdinalIgnoreCase) ? NotFound(msg) : BadRequest(msg);
        }

        return Ok(result.ResultObject);
    }

    [HttpDelete("customers/{id:guid}/addresses/{addressId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteCustomerAddress(
        Guid id,
        Guid addressId,
        CancellationToken ct = default)
    {
        if (customerAddressService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer address service is unavailable.");
        }

        var deleted = await customerAddressService.DeleteAsync(id, addressId, ct);
        return deleted ? NoContent() : NotFound();
    }
}
