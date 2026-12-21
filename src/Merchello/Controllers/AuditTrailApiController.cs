using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Auditing.Dtos;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

/// <summary>
/// Read-only Backoffice API controller for querying and exporting the compliance audit trail.
/// </summary>
[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
public partial class AuditTrailApiController(
    IAuditTrailService auditTrailService,
    IMerchelloCurrentUserPermissionService? currentUserPermissionService = null) : MerchelloApiControllerBase
{
    /// <summary>
    /// Query paginated audit trail entries scoped to the active store.
    /// </summary>
    [HttpGet("audit")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<AuditTrailPageDto>(StatusCodes.Status200OK)]
    public async Task<AuditTrailPageDto> Query(
        [FromQuery] string? entityType = null,
        [FromQuery] Guid? entityId = null,
        [FromQuery] AuditAction? action = null,
        [FromQuery] Guid? userId = null,
        [FromQuery] string? source = null,
        [FromQuery] Guid? correlationId = null,
        [FromQuery] string? searchTerm = null,
        [FromQuery] DateTime? fromDate = null,
        [FromQuery] DateTime? toDate = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        var clampedPage = Math.Max(1, page);
        var clampedPageSize = Math.Clamp(pageSize, 1, 200);
        var canViewCustomerPii = CanViewCustomerPii();

        var result = await auditTrailService.QueryAsync(new AuditTrailQueryParameters
        {
            EntityType = entityType,
            EntityId = entityId,
            Action = action,
            UserId = userId,
            Source = source,
            CorrelationId = correlationId,
            SearchTerm = searchTerm,
            FromDate = fromDate,
            ToDate = toDate,
            Page = clampedPage,
            PageSize = clampedPageSize,
            CanSearchCustomerPii = canViewCustomerPii
        }, ct);

        return new AuditTrailPageDto(
            result.Items.Select(e => MapToListItemDto(e, canViewCustomerPii)),
            result.TotalItems,
            result.PageIndex,
            clampedPageSize);
    }

    /// <summary>
    /// Get full detail for a single audit trail entry (including field changes and extended metadata).
    /// </summary>
    [HttpGet("audit/{id:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<AuditTrailEntryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetEntry(Guid id, CancellationToken ct = default)
    {
        var entry = await auditTrailService.GetByIdAsync(id, ct);
        return entry == null ? NotFound() : Ok(MapToDetailDto(entry, CanViewCustomerPii()));
    }

    /// <summary>
    /// Get distinct entity types and sources available in the active store's audit log for filter dropdowns.
    /// </summary>
    [HttpGet("audit/filter-options")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<AuditTrailFilterOptionsDto>(StatusCodes.Status200OK)]
    public Task<AuditTrailFilterOptionsDto> GetFilterOptions(CancellationToken ct = default)
        => auditTrailService.GetFilterOptionsAsync(ct);

    /// <summary>
    /// Get complete audit history for a specific entity (and its child entries).
    /// </summary>
    [HttpGet("audit/entity/{entityType}/{entityId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<List<AuditTrailEntryDto>>(StatusCodes.Status200OK)]
    public async Task<List<AuditTrailEntryDto>> GetEntityHistory(
        string entityType,
        Guid entityId,
        CancellationToken ct = default)
    {
        var canViewCustomerPii = CanViewCustomerPii();
        var entries = await auditTrailService.GetEntityHistoryAsync(entityType, entityId, ct);
        return entries.Select(e => MapToDetailDto(e, canViewCustomerPii)).ToList();
    }

    /// <summary>
    /// Get audit activity for a specific user within an optional UTC date range.
    /// </summary>
    [HttpGet("audit/user/{userId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<List<AuditTrailEntryDto>>(StatusCodes.Status200OK)]
    public async Task<List<AuditTrailEntryDto>> GetUserActivity(
        Guid userId,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        CancellationToken ct = default)
    {
        var canViewCustomerPii = CanViewCustomerPii();
        var entries = await auditTrailService.GetUserActivityAsync(userId, from, to, ct);
        return entries.Select(e => MapToDetailDto(e, canViewCustomerPii)).ToList();
    }

    /// <summary>
    /// Get all audit trail entries sharing the same request correlation ID.
    /// </summary>
    [HttpGet("audit/correlation/{correlationId:guid}")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.SettingsRead)]
    [ProducesResponseType<List<AuditTrailEntryDto>>(StatusCodes.Status200OK)]
    public async Task<List<AuditTrailEntryDto>> GetByCorrelationId(
        Guid correlationId,
        CancellationToken ct = default)
    {
        var canViewCustomerPii = CanViewCustomerPii();
        var entries = await auditTrailService.GetByCorrelationIdAsync(correlationId, ct);
        return entries.Select(e => MapToDetailDto(e, canViewCustomerPii)).ToList();
    }

    /// <summary>
    /// Export filtered audit trail entries as CSV, JSON, or PDF.
    /// Read-only export endpoint (does not mutate persisted state).
    /// </summary>
    [HttpPost("audit/export")]
    [Authorize(Policy = MerchelloAuthorizationPolicies.AuditExport)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Export(
        [FromBody] AuditTrailExportRequestDto? request,
        CancellationToken ct = default)
    {
        var req = request ?? new AuditTrailExportRequestDto();
        var stream = await auditTrailService.ExportAsync(new AuditTrailExportParameters
        {
            Format = req.Format,
            EntityType = req.EntityType,
            EntityId = req.EntityId,
            Action = req.Action,
            UserId = req.UserId,
            Source = req.Source,
            CorrelationId = req.CorrelationId,
            SearchTerm = req.SearchTerm,
            FromDate = req.FromDate,
            ToDate = req.ToDate
        }, ct);

        var dateStamp = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var (contentType, extension) = req.Format switch
        {
            ExportFormat.Json => ("application/json; charset=utf-8", "json"),
            ExportFormat.Pdf => ("application/pdf", "pdf"),
            _ => ("text/csv; charset=utf-8", "csv")
        };

        return File(stream, contentType, $"audit-trail-{dateStamp}.{extension}");
    }

    private bool CanViewCustomerPii() =>
        currentUserPermissionService != null &&
        currentUserPermissionService.HasPermission(MerchelloPermissions.Customers.Read);

    private static string? RedactEmailsIfNeeded(string? text, bool canViewCustomerPii)
    {
        if (canViewCustomerPii || string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        return EmailPattern().Replace(text, "[redacted-email]");
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    private static AuditTrailEntryListItemDto MapToListItemDto(AuditTrailEntry entry, bool canViewCustomerPii)
    {
        var changes = AuditTrailService.ParseChanges(entry.ChangesJson);
        var changeCount = changes.Count > 0
            ? changes.Count
            : (!string.IsNullOrWhiteSpace(entry.FieldName) ? 1 : 0);

        return new AuditTrailEntryListItemDto
        {
            Id = entry.Id,
            StoreId = entry.StoreId,
            EntityType = entry.EntityType,
            EntityId = entry.EntityId,
            EntityReference = RedactEmailsIfNeeded(entry.EntityReference, canViewCustomerPii),
            Action = entry.Action,
            ActionLabel = GetActionLabel(entry.Action),
            ActionCssClass = GetActionCssClass(entry.Action),
            ActionDescription = RedactEmailsIfNeeded(entry.ActionDescription, canViewCustomerPii),
            FieldName = entry.FieldName,
            ChangeCount = changeCount,
            UserId = entry.UserId,
            UserName = RedactEmailsIfNeeded(entry.UserName, canViewCustomerPii),
            UserEmail = canViewCustomerPii ? entry.UserEmail : null,
            Source = entry.Source,
            CorrelationId = entry.CorrelationId,
            ParentEntityId = entry.ParentEntityId,
            ParentEntityType = entry.ParentEntityType,
            DateCreated = entry.DateCreated
        };
    }

    private static AuditTrailEntryDto MapToDetailDto(AuditTrailEntry entry, bool canViewCustomerPii)
    {
        var changes = AuditTrailService.ParseChanges(entry.ChangesJson);
        if (changes.Count == 0 && !string.IsNullOrWhiteSpace(entry.FieldName))
        {
            changes =
            [
                new FieldChangeDto
                {
                    FieldName = entry.FieldName,
                    OldValue = entry.OldValue,
                    NewValue = entry.NewValue
                }
            ];
        }

        if (!canViewCustomerPii)
        {
            changes = changes
                .Select(c => new FieldChangeDto
                {
                    FieldName = c.FieldName,
                    OldValue = RedactEmailsIfNeeded(c.OldValue, false),
                    NewValue = RedactEmailsIfNeeded(c.NewValue, false)
                })
                .ToList();
        }

        return new AuditTrailEntryDto
        {
            Id = entry.Id,
            StoreId = entry.StoreId,
            EntityType = entry.EntityType,
            EntityId = entry.EntityId,
            EntityReference = RedactEmailsIfNeeded(entry.EntityReference, canViewCustomerPii),
            Action = entry.Action,
            ActionLabel = GetActionLabel(entry.Action),
            ActionCssClass = GetActionCssClass(entry.Action),
            ActionDescription = RedactEmailsIfNeeded(entry.ActionDescription, canViewCustomerPii),
            FieldName = entry.FieldName,
            ChangeCount = changes.Count,
            OldValue = RedactEmailsIfNeeded(entry.OldValue, canViewCustomerPii),
            NewValue = RedactEmailsIfNeeded(entry.NewValue, canViewCustomerPii),
            Changes = changes,
            UserId = entry.UserId,
            UserName = RedactEmailsIfNeeded(entry.UserName, canViewCustomerPii),
            UserEmail = canViewCustomerPii ? entry.UserEmail : null,
            IpAddress = canViewCustomerPii ? entry.IpAddress : null,
            UserAgent = canViewCustomerPii ? entry.UserAgent : null,
            Source = entry.Source,
            CorrelationId = entry.CorrelationId,
            ParentEntityId = entry.ParentEntityId,
            ParentEntityType = entry.ParentEntityType,
            DateCreated = entry.DateCreated,
            ExtendedData = RedactExtendedDataIfNeeded(entry.ExtendedData, canViewCustomerPii)
        };
    }

    private static Dictionary<string, object> RedactExtendedDataIfNeeded(
        Dictionary<string, object>? extendedData,
        bool canViewCustomerPii)
    {
        if (extendedData == null || extendedData.Count == 0)
        {
            return [];
        }

        if (canViewCustomerPii)
        {
            return extendedData;
        }

        var redacted = new Dictionary<string, object>(extendedData.Count, StringComparer.Ordinal);
        foreach (var (key, value) in extendedData)
        {
            if (value != null)
            {
                redacted[key] = RedactExtendedValue(value, depth: 0);
            }
        }

        return redacted;
    }

    private static object RedactExtendedValue(object value, int depth)
    {
        if (depth >= 8)
        {
            return "[Truncated]";
        }

        if (value is string s)
        {
            return RedactEmailsIfNeeded(s, canViewCustomerPii: false) ?? string.Empty;
        }

        if (value is JsonElement element)
        {
            return RedactJsonElement(element, depth + 1) ?? string.Empty;
        }

        if (value is IDictionary<string, object> dict)
        {
            var copy = new Dictionary<string, object>(dict.Count, StringComparer.Ordinal);
            foreach (var (k, v) in dict)
            {
                if (v != null)
                {
                    copy[k] = RedactExtendedValue(v, depth + 1);
                }
            }

            return copy;
        }

        if (value is IDictionary rawDict)
        {
            var copy = new Dictionary<string, object>(rawDict.Count, StringComparer.Ordinal);
            foreach (DictionaryEntry entry in rawDict)
            {
                var k = entry.Key?.ToString();
                if (!string.IsNullOrEmpty(k) && entry.Value != null)
                {
                    copy[k] = RedactExtendedValue(entry.Value, depth + 1);
                }
            }

            return copy;
        }

        if (value is IEnumerable enumerable)
        {
            var list = new List<object>();
            foreach (var item in enumerable)
            {
                if (item != null)
                {
                    list.Add(RedactExtendedValue(item, depth + 1));
                }
            }

            return list;
        }

        return value;
    }

    private static object? RedactJsonElement(JsonElement element, int depth)
    {
        if (depth >= 8)
        {
            return "[Truncated]";
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return RedactEmailsIfNeeded(element.GetString(), canViewCustomerPii: false) ?? string.Empty;

            case JsonValueKind.Object:
                var obj = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        continue;
                    }

                    var redactedVal = RedactJsonElement(prop.Value, depth + 1);
                    if (redactedVal != null)
                    {
                        obj[prop.Name] = redactedVal;
                    }
                }

                return obj;

            case JsonValueKind.Array:
                var arr = new List<object>();
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        continue;
                    }

                    var redactedItem = RedactJsonElement(item, depth + 1);
                    if (redactedItem != null)
                    {
                        arr.Add(redactedItem);
                    }
                }

                return arr;

            case JsonValueKind.Number:
                return element.TryGetInt64(out var l) ? l : (element.TryGetDecimal(out var d) ? d : element.GetDouble());

            case JsonValueKind.True:
                return true;

            case JsonValueKind.False:
                return false;

            default:
                return null;
        }
    }

    private static string GetActionLabel(AuditAction action) => action switch
    {
        AuditAction.Created => "Created",
        AuditAction.Updated => "Updated",
        AuditAction.Deleted => "Deleted",
        AuditAction.StatusChanged => "Status Changed",
        AuditAction.Activated => "Activated",
        AuditAction.Deactivated => "Deactivated",
        AuditAction.Cancelled => "Cancelled",
        AuditAction.Completed => "Completed",
        AuditAction.PaymentReceived => "Payment Received",
        AuditAction.PaymentRefunded => "Payment Refunded",
        AuditAction.PriceChanged => "Price Changed",
        AuditAction.DiscountApplied => "Discount Applied",
        AuditAction.DiscountRemoved => "Discount Removed",
        AuditAction.StockReserved => "Stock Reserved",
        AuditAction.StockAllocated => "Stock Allocated",
        AuditAction.StockReleased => "Stock Released",
        AuditAction.StockAdjusted => "Stock Adjusted",
        AuditAction.ShipmentCreated => "Shipment Created",
        AuditAction.ShipmentUpdated => "Shipment Updated",
        AuditAction.Shipped => "Shipped",
        AuditAction.Delivered => "Delivered",
        AuditAction.Viewed => "Viewed",
        AuditAction.Exported => "Exported",
        AuditAction.AccessGranted => "Access Granted",
        AuditAction.AccessRevoked => "Access Revoked",
        _ => "Custom"
    };

    private static string GetActionCssClass(AuditAction action) => action switch
    {
        AuditAction.Created or AuditAction.Activated or AuditAction.Completed or AuditAction.PaymentReceived or AuditAction.Delivered or AuditAction.AccessGranted => "badge-positive",
        AuditAction.Deleted or AuditAction.Cancelled or AuditAction.Deactivated or AuditAction.AccessRevoked => "badge-danger",
        AuditAction.PaymentRefunded or AuditAction.StatusChanged or AuditAction.StockAdjusted or AuditAction.PriceChanged => "badge-warning",
        _ => "badge-default"
    };
}
