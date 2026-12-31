using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Security.Authorization;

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
    IBackOfficeSecurityAccessor? backOfficeSecurityAccessor = null,
    ICustomerProfileService? customerProfileService = null,
    IInvoiceService? invoiceService = null,
    IOrdersDtoMapper? ordersDtoMapper = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ICustomerAccountActivationService? customerAccountActivationService = null,
    IMerchelloPermissionEvaluator? permissionEvaluator = null,
    IAuthorizationHelper? authorizationHelper = null) : MerchelloApiControllerBase
{
    private const string StatementOmittedInvoicesHeader = "X-Merchello-Statement-Omitted-Invoices";

    private static readonly JsonSerializerOptions DsarJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private Task<bool> CanAccessGlobalCustomerGovernanceAsync(CancellationToken ct) =>
        GlobalResourceAuthorizationHelper.CanMutateGlobalResourceAsync(
            permissionEvaluator,
            backOfficeSecurityAccessor,
            multiStoreService,
            authorizationHelper,
            User,
            ct);

    /// <summary>
    /// Get paginated list of customers with optional search, filters, and sorting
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
        [FromQuery] string? tag = null,
        [FromQuery] bool? isFlagged = null,
        [FromQuery] bool? taxExempt = null,
        [FromQuery] bool? hasAccountTerms = null,
        [FromQuery] bool? hasMemberAccount = null,
        [FromQuery] string? countryCode = null,
        [FromQuery] Guid? segmentId = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        CancellationToken ct = default)
    {
        return await customerService.GetPagedAsync(new CustomerQueryParameters
        {
            Search = search,
            Page = page,
            PageSize = pageSize,
            IncludeAnonymized = includeAnonymized,
            MarketingStatus = marketingStatus,
            Tag = tag,
            IsFlagged = isFlagged,
            TaxExempt = taxExempt,
            HasAccountTerms = hasAccountTerms,
            HasMemberAccount = hasMemberAccount,
            CountryCode = countryCode,
            SegmentId = segmentId,
            SortBy = sortBy,
            SortDir = sortDir
        }, ct);
    }

    /// <summary>
    /// Get dynamic filter dropdown options for the Customers list (tags, countries, active segments).
    /// </summary>
    [HttpGet("customers/filter-options")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersRead)]
    [ProducesResponseType<CustomerFilterOptionsDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetCustomerFilterOptions(CancellationToken ct = default)
    {
        if (customerProfileService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer profile service is unavailable.");
        }

        var options = await customerProfileService.GetCustomerFilterOptionsAsync(ct);
        return Ok(options);
    }

    /// <summary>
    /// Get the unified Customer Detail profile for the Backoffice Customer Detail workspace.
    /// </summary>
    [HttpGet("customers/{id:guid}/detail")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersRead)]
    [ProducesResponseType<CustomerDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCustomerDetail(Guid id, CancellationToken ct = default)
    {
        if (customerProfileService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer profile service is unavailable.");
        }

        var detail = await customerProfileService.GetCustomerDetailAsync(id, ct);
        if (detail == null)
        {
            return NotFound("Customer not found");
        }

        return Ok(detail);
    }

    /// <summary>
    /// Get paginated orders/invoices for a customer by customer ID (store-scoped).
    /// </summary>
    [HttpGet("customers/{id:guid}/orders")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.OrdersReadOrCustomersRead)]
    [ProducesResponseType<OrderPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCustomerOrdersById(
        Guid id,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        var customer = await customerService.GetByIdAsync(id, ct);
        if (customer == null)
        {
            return NotFound("Customer not found");
        }

        if (invoiceService == null || ordersDtoMapper == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Order query service is unavailable.");
        }

        var clampedPage = Math.Max(1, page);
        var clampedPageSize = Math.Clamp(pageSize, 1, 100);
        var invoices = await invoiceService.QueryInvoices(new InvoiceQueryParameters
        {
            CustomerId = id,
            CurrentPage = clampedPage,
            AmountPerPage = clampedPageSize,
            OrderBy = InvoiceOrderBy.DateDesc,
            ArchiveStatusFilter = InvoiceArchiveStatusFilter.All,
            CancellationStatusFilter = InvoiceCancellationStatusFilter.All
        }, ct);

        var items = invoices.Items.Select(ordersDtoMapper.MapToListItem).ToList();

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

        return Ok(new OrderPageDto
        {
            Items = items,
            Page = clampedPage,
            PageSize = clampedPageSize,
            TotalItems = invoices.TotalItems,
            TotalPages = invoices.TotalPages
        });
    }

    /// <summary>
    /// Revoke and delete a vaulted saved payment method belonging to a customer.
    /// </summary>
    [HttpDelete("customers/{id:guid}/payment-methods/{paymentMethodId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersErase)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RevokeCustomerPaymentMethod(
        Guid id,
        Guid paymentMethodId,
        CancellationToken ct = default)
    {
        if (customerProfileService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer profile service is unavailable.");
        }

        var result = await customerProfileService.RevokeSavedPaymentMethodAsync(id, paymentMethodId, ct);
        if (!result.Success)
        {
            var msg = result.Messages.FirstOrDefault()?.Message ?? "Failed to revoke payment method.";
            return msg.Contains("not found", StringComparison.OrdinalIgnoreCase) ? NotFound(msg) : BadRequest(msg);
        }

        return NoContent();
    }

    /// <summary>
    /// Bulk add and/or remove tags across up to 200 customers.
    /// </summary>
    [HttpPost("customers/bulk-tags")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<BulkCustomerActionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BulkUpdateCustomerTags(
        [FromBody] BulkCustomerTagsDto dto,
        CancellationToken ct = default)
    {
        if (customerProfileService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer profile service is unavailable.");
        }

        var result = await customerProfileService.BulkUpdateTagsAsync(new BulkUpdateCustomerTagsParameters
        {
            CustomerIds = dto.CustomerIds,
            AddTags = dto.AddTags,
            RemoveTags = dto.RemoveTags
        }, ct);

        if (CrudError(result) is { } err) return err;
        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Bulk add or remove up to 200 customers from a manual customer segment.
    /// </summary>
    [HttpPost("customers/bulk-segments")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<BulkCustomerActionResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> BulkUpdateCustomerSegments(
        [FromBody] BulkCustomerSegmentDto dto,
        CancellationToken ct = default)
    {
        if (customerProfileService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer profile service is unavailable.");
        }

        var normalizedAction = dto.Action?.Trim();
        var isAdd = string.Equals(normalizedAction, "add", StringComparison.OrdinalIgnoreCase);
        var isRemove = string.Equals(normalizedAction, "remove", StringComparison.OrdinalIgnoreCase);
        if (!isAdd && !isRemove)
        {
            return BadRequest("Action must be 'add' or 'remove'.");
        }

        var currentUser = backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser;
        var result = await customerProfileService.BulkUpdateSegmentMembershipAsync(new BulkUpdateCustomerSegmentsParameters
        {
            CustomerIds = dto.CustomerIds,
            SegmentId = dto.SegmentId,
            Remove = isRemove,
            Notes = dto.Notes,
            ActorUserId = currentUser?.Key
        }, ct);

        if (CrudError(result) is { } err) return err;
        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Export selected or filtered customers to a formula-safe UTF-8 BOM CSV file.
    /// </summary>
    [HttpPost("customers/export")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersExport)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> ExportCustomersCsv(
        [FromBody] ExportCustomersRequestDto? request,
        CancellationToken ct = default)
    {
        if (customerProfileService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer profile service is unavailable.");
        }

        var req = request ?? new ExportCustomersRequestDto();
        var fileName = $"merchello-customers-{DateTime.UtcNow:yyyy-MM-dd}.csv";
        Response.ContentType = "text/csv; charset=utf-8";
        Response.Headers.ContentDisposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
        {
            FileName = fileName
        }.ToString();

        await customerProfileService.WriteCustomersCsvExportAsync(new CustomerExportParameters
        {
            CustomerIds = req.CustomerIds,
            Query = new CustomerQueryParameters
            {
                Search = req.Search,
                IncludeAnonymized = req.IncludeAnonymized,
                MarketingStatus = req.MarketingStatus,
                Tag = req.Tag,
                IsFlagged = req.IsFlagged,
                TaxExempt = req.TaxExempt,
                HasAccountTerms = req.HasAccountTerms,
                HasMemberAccount = req.HasMemberAccount,
                CountryCode = req.CountryCode,
                SegmentId = req.SegmentId,
                SortBy = req.SortBy,
                SortDir = req.SortDir
            }
        }, Response.Body, ct);

        return new EmptyResult();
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
    /// Get store-scoped migrated/unlinked customer account activation readiness counts and email template checks.
    /// </summary>
    [HttpGet("customers/account-activation/summary")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersRead)]
    [ProducesResponseType<AccountActivationSummaryDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAccountActivationSummary(CancellationToken ct = default)
    {
        if (customerAccountActivationService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer account activation service is unavailable.");
        }

        var summary = await customerAccountActivationService.GetSummaryAsync(ct);
        return Ok(summary);
    }

    /// <summary>
    /// Send signed single-use account activation invites to explicit customers, a segment, or a wave of eligible unlinked customers.
    /// </summary>
    [HttpPost("customers/account-activation/send")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<AccountActivationInviteResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SendAccountActivationInvites(
        [FromBody] SendAccountActivationInvitesDto? dto,
        CancellationToken ct = default)
    {
        if (customerAccountActivationService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer account activation service is unavailable.");
        }

        var request = dto ?? new SendAccountActivationInvitesDto();
        var currentUser = backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser;
        var result = await customerAccountActivationService.SendInvitesAsync(new SendAccountActivationInvitesParameters
        {
            CustomerIds = request.CustomerIds,
            SegmentId = request.SegmentId,
            OnlyUninvited = request.OnlyUninvited,
            ExpiryDays = request.ExpiryDays ?? 7,
            ActorUserId = currentUser?.Key,
            ActorUserName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (CrudError(result) is { } error) return error;
        return Ok(result.ResultObject);
    }

    /// <summary>
    /// Send or resend a signed single-use account activation invite for a single customer (supersedes any prior link).
    /// </summary>
    [HttpPost("customers/{id:guid}/send-account-activation")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<AccountActivationInviteResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SendCustomerAccountActivationInvite(
        Guid id,
        [FromQuery] int? expiryDays = null,
        CancellationToken ct = default)
    {
        if (customerAccountActivationService == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Customer account activation service is unavailable.");
        }

        var existing = await customerService.GetByIdAsync(id, ct);
        if (existing == null)
        {
            return NotFound("Customer not found");
        }

        var currentUser = backOfficeSecurityAccessor?.BackOfficeSecurity?.CurrentUser;
        var result = await customerAccountActivationService.SendInvitesAsync(new SendAccountActivationInvitesParameters
        {
            CustomerIds = [id],
            OnlyUninvited = false,
            ExpiryDays = expiryDays ?? 7,
            ActorUserId = currentUser?.Key,
            ActorUserName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name
        }, ct);

        if (CrudError(result) is { } error) return error;
        if (result.ResultObject is { SentCount: 0, SkippedOutOfScopeCount: > 0 })
        {
            return NotFound("Customer not found");
        }
        return Ok(result.ResultObject);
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
    /// Generate a PDF statement for a customer. The header X-Merchello-Statement-Omitted-Invoices says how many invoices
    /// are not on it because they were placed with an email address that is not the customer's.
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

        var statement = await statementService.GenerateStatementAsync(parameters, ct);
        if (statement.OmittedInvoiceCount > 0)
        {
            Response.Headers[StatementOmittedInvoicesHeader] = statement.OmittedInvoiceCount.ToString(CultureInfo.InvariantCulture);
        }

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

        return File(statement.Pdf, "application/pdf", fileName);
    }

    /// <summary>
    /// Permanently delete a customer with zero financial or legal history.
    /// Customers with invoices, subscriptions, returns, or active-balance gift cards return 409 Conflict
    /// and must use GDPR Erasure / Anonymization instead.
    /// Returns 204 when nothing is left to do, and 200 with warnings when staff still have to do something.
    /// </summary>
    [HttpDelete("customers/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersErase)]
    [ProducesResponseType<CustomerDeleteResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteCustomer(Guid id, CancellationToken ct)
    {
        if (!await CanAccessGlobalCustomerGovernanceAsync(ct))
        {
            return Forbid();
        }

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

        var warnings = result.Messages
            .Where(m => m.ResultMessageType == ResultMessageType.Warning)
            .Select(m => m.Message)
            .OfType<string>()
            .ToList();
        return warnings.Count > 0 ? Ok(new CustomerDeleteResultDto { Warnings = warnings }) : NoContent();
    }

    /// <summary>
    /// Preview merging a source customer into a surviving target customer.
    /// </summary>
    [HttpPost("customers/merge/preview")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.CustomersWrite)]
    [ProducesResponseType<CustomerMergePreviewDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PreviewMergeCustomers(
        [FromBody] MergeCustomersPreviewRequestDto request,
        CancellationToken ct)
    {
        if (!await CanAccessGlobalCustomerGovernanceAsync(ct))
        {
            return Forbid();
        }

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
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> MergeCustomers(
        [FromBody] MergeCustomersDto request,
        CancellationToken ct)
    {
        if (!await CanAccessGlobalCustomerGovernanceAsync(ct))
        {
            return Forbid();
        }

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
            ActorUserName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name,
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
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPrivacySummary(Guid id, CancellationToken ct)
    {
        if (!await CanAccessGlobalCustomerGovernanceAsync(ct))
        {
            return Forbid();
        }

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
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadDsarExport(
        Guid id,
        [FromQuery] bool includeOperationalLogs = true,
        [FromQuery] bool includeInternalNotes = false,
        CancellationToken ct = default)
    {
        if (!await CanAccessGlobalCustomerGovernanceAsync(ct))
        {
            return Forbid();
        }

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
            ActorUserName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name,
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
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> EraseCustomer(
        Guid id,
        [FromBody] EraseCustomerDto request,
        CancellationToken ct)
    {
        if (!await CanAccessGlobalCustomerGovernanceAsync(ct))
        {
            return Forbid();
        }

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
            ActorUserName = currentUser?.Name ?? currentUser?.Username ?? User?.Identity?.Name,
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
