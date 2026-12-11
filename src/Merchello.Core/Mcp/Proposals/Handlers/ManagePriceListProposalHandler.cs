using System.Text.Json;
using System.Text.Json.Serialization;
using Merchello.Core.Authorization;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ManagePriceListProposalHandler(IPriceListService priceListService) : IMcpProposalHandler
{
    private const int MaxEntriesPerProposal = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public McpActionKind ActionKind => McpActionKind.ManagePriceList;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool RequiresTypedConfirm => false;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpStagedProposalData>();
        PriceListPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<PriceListPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid price list arguments: {ex.Message}");
            return result;
        }

        if (payload == null)
        {
            result.AddErrorMessage("Price list arguments are required.");
            return result;
        }

        var rawEntries = payload.Entries ?? [];
        if (rawEntries.Count > MaxEntriesPerProposal)
        {
            result.AddErrorMessage($"At most {MaxEntriesPerProposal} price list entries may be staged per proposal.");
            return result;
        }

        if (payload.Id.HasValue && payload.Id.Value == Guid.Empty)
        {
            result.AddErrorMessage("id must be a valid non-empty price list UUID.");
            return result;
        }

        var targetIds = new List<string>();
        var changes = new List<McpProposalChangeItem>();
        PriceList? existing = null;

        string resolvedName;
        string resolvedCurrencyCode;
        int resolvedPriority;
        bool resolvedIsActive;
        bool? resolvedPricesIncludeTax;
        DateTime? resolvedStartsAtUtc;
        DateTime? resolvedEndsAtUtc;
        List<PriceListAssignmentInputDto> resolvedAssignments;

        var hasCurrencyProp = HasJsonProperty(arguments, "currencyCode", out var currencyEl);
        var hasPricesIncludeTaxProp = HasJsonProperty(arguments, "pricesIncludeTax", out _);
        var hasStartsAtProp = HasJsonProperty(arguments, "startsAtUtc", out _);
        var hasEndsAtProp = HasJsonProperty(arguments, "endsAtUtc", out _);
        var hasAssignmentsProp = HasJsonProperty(arguments, "assignments", out var assignmentsEl);

        if (payload.Id.HasValue)
        {
            existing = await priceListService.GetPriceListByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                result.AddErrorMessage($"Price list '{payload.Id}' was not found.");
                return result;
            }

            resolvedName = string.IsNullOrWhiteSpace(payload.Name)
                ? existing.Name
                : payload.Name.Trim();

            if (hasCurrencyProp && currencyEl.ValueKind != JsonValueKind.Null)
            {
                if (!TryNormalizeIsoCurrencyCode(payload.CurrencyCode, out var normalizedCurrency))
                {
                    result.AddErrorMessage("A valid 3-letter ISO currencyCode is required (e.g. USD, EUR, GBP).");
                    return result;
                }
                resolvedCurrencyCode = normalizedCurrency;
            }
            else
            {
                resolvedCurrencyCode = existing.CurrencyCode;
            }

            resolvedPriority = payload.Priority ?? existing.Priority;
            resolvedIsActive = payload.IsActive ?? existing.IsActive;
            resolvedPricesIncludeTax = hasPricesIncludeTaxProp ? payload.PricesIncludeTax : existing.PricesIncludeTax;
            resolvedStartsAtUtc = hasStartsAtProp ? payload.StartsAtUtc : existing.StartsAtUtc;
            resolvedEndsAtUtc = hasEndsAtProp ? payload.EndsAtUtc : existing.EndsAtUtc;
            resolvedAssignments = hasAssignmentsProp && assignmentsEl.ValueKind != JsonValueKind.Null
                ? (payload.Assignments ?? []).Where(a => a != null).ToList()
                : (existing.Assignments ?? []).Select(a => new PriceListAssignmentInputDto
                {
                    AssignmentType = a.AssignmentType,
                    MarketId = a.MarketId,
                    CustomerSegmentId = a.CustomerSegmentId,
                    MemberGroupKey = a.MemberGroupKey,
                    MemberGroupName = a.MemberGroupName
                }).ToList();
        }
        else
        {
            if (string.IsNullOrWhiteSpace(payload.Name))
            {
                result.AddErrorMessage("name is required when creating a price list.");
                return result;
            }

            if (!TryNormalizeIsoCurrencyCode(payload.CurrencyCode, out var normalizedCurrency))
            {
                result.AddErrorMessage("A valid 3-letter ISO currencyCode is required (e.g. USD, EUR, GBP).");
                return result;
            }

            resolvedName = payload.Name.Trim();
            resolvedCurrencyCode = normalizedCurrency;
            resolvedPriority = payload.Priority ?? 1000;
            resolvedIsActive = payload.IsActive ?? true;
            resolvedPricesIncludeTax = payload.PricesIncludeTax;
            resolvedStartsAtUtc = payload.StartsAtUtc;
            resolvedEndsAtUtc = payload.EndsAtUtc;
            resolvedAssignments = (payload.Assignments ?? []).Where(a => a != null).ToList();
        }

        if (resolvedStartsAtUtc.HasValue && resolvedEndsAtUtc.HasValue && resolvedEndsAtUtc.Value <= resolvedStartsAtUtc.Value)
        {
            result.AddErrorMessage("endsAtUtc must be later than startsAtUtc.");
            return result;
        }

        var normalizedEntries = new List<PriceListEntryPayload>(rawEntries.Count);
        foreach (var entry in rawEntries)
        {
            if (entry == null || entry.ProductId == Guid.Empty)
            {
                result.AddErrorMessage("Every price list entry requires a valid productId UUID.");
                return result;
            }

            if (entry.Price < 0m)
            {
                result.AddErrorMessage("Price list entry price cannot be negative.");
                return result;
            }

            if (entry.CompareAtPrice.HasValue && entry.CompareAtPrice.Value < 0m)
            {
                result.AddErrorMessage("Price list entry compareAtPrice cannot be negative.");
                return result;
            }

            string entryCurrency;
            if (string.IsNullOrWhiteSpace(entry.CurrencyCode))
            {
                entryCurrency = resolvedCurrencyCode;
            }
            else if (!TryNormalizeIsoCurrencyCode(entry.CurrencyCode, out entryCurrency))
            {
                result.AddErrorMessage($"Invalid entry currencyCode '{entry.CurrencyCode}'. Must be a 3-letter ISO code.");
                return result;
            }

            normalizedEntries.Add(new PriceListEntryPayload
            {
                ProductId = entry.ProductId,
                CurrencyCode = entryCurrency,
                Price = entry.Price,
                CompareAtPrice = entry.CompareAtPrice,
                MinQuantity = entry.MinQuantity is >= 1 ? entry.MinQuantity.Value : 1,
                PricesIncludeTax = entry.PricesIncludeTax
            });
        }

        if (existing != null)
        {
            targetIds.Add($"price-list:{existing.Id:D}");

            void AddUpdateDiff(string field, string? oldVal, string? newVal)
            {
                if (string.Equals(oldVal, newVal, StringComparison.Ordinal))
                {
                    return;
                }

                changes.Add(new McpProposalChangeItem
                {
                    Entity = "PriceList",
                    Field = field,
                    Operation = "update",
                    OldValue = oldVal,
                    NewValue = newVal
                });
            }

            AddUpdateDiff("Name", existing.Name, resolvedName);
            AddUpdateDiff("CurrencyCode", existing.CurrencyCode, resolvedCurrencyCode);
            AddUpdateDiff("Priority", existing.Priority.ToString(), resolvedPriority.ToString());
            AddUpdateDiff("IsActive", existing.IsActive.ToString(), resolvedIsActive.ToString());
            AddUpdateDiff("PricesIncludeTax", FormatNullableBool(existing.PricesIncludeTax), FormatNullableBool(resolvedPricesIncludeTax));
            AddUpdateDiff("StartsAtUtc", existing.StartsAtUtc?.ToString("O") ?? "(none)", resolvedStartsAtUtc?.ToString("O") ?? "(none)");
            AddUpdateDiff("EndsAtUtc", existing.EndsAtUtc?.ToString("O") ?? "(none)", resolvedEndsAtUtc?.ToString("O") ?? "(none)");

            var oldAssignmentsSummary = FormatAssignments(
                (existing.Assignments ?? []).Select(a => new PriceListAssignmentInputDto
                {
                    AssignmentType = a.AssignmentType,
                    MarketId = a.MarketId,
                    CustomerSegmentId = a.CustomerSegmentId,
                    MemberGroupKey = a.MemberGroupKey,
                    MemberGroupName = a.MemberGroupName
                }));
            var newAssignmentsSummary = FormatAssignments(resolvedAssignments);
            AddUpdateDiff("Assignments", oldAssignmentsSummary, newAssignmentsSummary);

            if (changes.Count == 0 && normalizedEntries.Count == 0)
            {
                result.AddErrorMessage("No price list changes or entries were provided compared to the current saved values.");
                return result;
            }
        }
        else
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "PriceList",
                Field = resolvedName,
                Operation = "create",
                NewValue = $"{resolvedName} ({resolvedCurrencyCode}, Priority={resolvedPriority}, IsActive={resolvedIsActive}, PricesIncludeTax={FormatNullableBool(resolvedPricesIncludeTax)}, Assignments={resolvedAssignments.Count}, Entries={normalizedEntries.Count})"
            });

            if (resolvedStartsAtUtc.HasValue || resolvedEndsAtUtc.HasValue)
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "PriceList",
                    Field = "Schedule",
                    Operation = "create",
                    NewValue = $"Starts={resolvedStartsAtUtc?.ToString("O") ?? "(immediate)"}, Ends={resolvedEndsAtUtc?.ToString("O") ?? "(none)"}"
                });
            }

            if (resolvedAssignments.Count > 0)
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "PriceList",
                    Field = "Assignments",
                    Operation = "create",
                    NewValue = FormatAssignments(resolvedAssignments)
                });
            }
        }

        foreach (var entry in normalizedEntries.Take(20))
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "PriceListEntry",
                Field = $"{entry.ProductId:D} (minQty={entry.MinQuantity ?? 1})",
                Operation = "upsert",
                NewValue = $"{entry.CurrencyCode} {entry.Price:0.00}"
            });
        }

        var mergedPayload = new PriceListPayload
        {
            Id = payload.Id,
            Name = resolvedName,
            Alias = payload.Alias?.Trim(),
            CurrencyCode = resolvedCurrencyCode,
            PricesIncludeTax = resolvedPricesIncludeTax,
            Priority = resolvedPriority,
            IsActive = resolvedIsActive,
            StartsAtUtc = resolvedStartsAtUtc,
            EndsAtUtc = resolvedEndsAtUtc,
            Assignments = resolvedAssignments,
            Entries = normalizedEntries
        };

        var affectedCount = Math.Max(1, normalizedEntries.Count);
        var payloadJson = JsonSerializer.Serialize(mergedPayload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = existing != null ? $"Update Price List: {resolvedName}" : $"Create Price List: {resolvedName}",
            Summary = $"{(existing != null ? "Update" : "Create")} price list '{resolvedName}' ({resolvedCurrencyCode}) with {normalizedEntries.Count} entry upsert(s).",
            PayloadJson = payloadJson,
            Preview = new McpProposalPreview { Changes = changes, AffectedCount = affectedCount },
            TargetIds = targetIds,
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = false,
            RequiredPermissions = RequiredPermissions
        };

        return result;
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        if (payload.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && Guid.TryParse(idEl.GetString(), out var id))
        {
            var existing = await priceListService.GetPriceListByIdAsync(id, ct);
            object snap = existing == null
                ? new { missing = true, id }
                : new
                {
                    missing = false,
                    existing.Id,
                    existing.Name,
                    existing.CurrencyCode,
                    existing.Priority,
                    existing.IsActive,
                    existing.PricesIncludeTax,
                    existing.StartsAtUtc,
                    existing.EndsAtUtc,
                    existing.DateUpdatedUtc,
                    assignmentCount = existing.Assignments?.Count ?? 0,
                    entryCount = existing.Entries?.Count ?? 0
                };
            return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snap, JsonOptions));
        }

        var all = await priceListService.GetPriceListsAsync(includeInactive: true, ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(
            all.OrderBy(pl => pl.Id).Select(pl => new { pl.Id, pl.Alias, pl.Name }).ToList(),
            JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<PriceListPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid price list payload.");
            return result;
        }

        var assignments = (payload.Assignments ?? []).Where(a => a != null).ToList();
        var entries = (payload.Entries ?? []).Where(e => e != null).ToList();

        PriceList savedList;
        if (payload.Id.HasValue)
        {
            var upd = await priceListService.UpdatePriceListAsync(payload.Id.Value, new UpdatePriceListDto
            {
                Name = payload.Name ?? string.Empty,
                CurrencyCode = payload.CurrencyCode ?? string.Empty,
                PricesIncludeTax = payload.PricesIncludeTax,
                Priority = payload.Priority ?? 1000,
                IsActive = payload.IsActive ?? true,
                StartsAtUtc = payload.StartsAtUtc,
                EndsAtUtc = payload.EndsAtUtc,
                Assignments = assignments
            }, ct);

            if (!upd.Success || upd.ResultObject == null)
            {
                foreach (var msg in upd.Messages) result.Messages.Add(msg);
                if (result.Success) result.AddErrorMessage("Failed to update price list.");
                return result;
            }
            savedList = upd.ResultObject;
        }
        else
        {
            var create = await priceListService.CreatePriceListAsync(new CreatePriceListDto
            {
                Name = payload.Name ?? string.Empty,
                Alias = payload.Alias,
                CurrencyCode = payload.CurrencyCode ?? string.Empty,
                PricesIncludeTax = payload.PricesIncludeTax,
                Priority = payload.Priority ?? 1000,
                IsActive = payload.IsActive ?? true,
                StartsAtUtc = payload.StartsAtUtc,
                EndsAtUtc = payload.EndsAtUtc,
                Assignments = assignments
            }, ct);

            if (!create.Success || create.ResultObject == null)
            {
                foreach (var msg in create.Messages) result.Messages.Add(msg);
                if (result.Success) result.AddErrorMessage("Failed to create price list.");
                return result;
            }
            savedList = create.ResultObject;
        }

        var upsertedCount = 0;
        if (entries.Count > 0)
        {
            var entryDtos = entries.Select(e => new UpsertPriceListEntryDto
            {
                ProductId = e.ProductId,
                CurrencyCode = string.IsNullOrWhiteSpace(e.CurrencyCode) ? savedList.CurrencyCode : e.CurrencyCode.Trim().ToUpperInvariant(),
                Price = e.Price,
                CompareAtPrice = e.CompareAtPrice,
                MinQuantity = e.MinQuantity is >= 1 ? e.MinQuantity.Value : 1,
                PricesIncludeTax = e.PricesIncludeTax
            }).ToList();

            var entryResult = await priceListService.UpsertEntriesAsync(savedList.Id, entryDtos, ct);
            if (!entryResult.Success)
            {
                foreach (var msg in entryResult.Messages) result.Messages.Add(msg);
                if (result.Success) result.AddErrorMessage("Failed to upsert price list entries.");
                return result;
            }
            upsertedCount = entryResult.ResultObject?.Count ?? entryDtos.Count;
        }

        result.ResultObject = new
        {
            id = savedList.Id,
            name = savedList.Name,
            alias = savedList.Alias,
            currencyCode = savedList.CurrencyCode,
            upsertedEntries = upsertedCount
        };
        return result;
    }

    private static bool HasJsonProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool TryNormalizeIsoCurrencyCode(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length != 3 || !trimmed.All(char.IsAsciiLetter))
        {
            return false;
        }

        normalized = trimmed.ToUpperInvariant();
        return true;
    }

    private static string FormatNullableBool(bool? value) =>
        value.HasValue ? value.Value.ToString() : "(inherit)";

    private static string FormatAssignments(IEnumerable<PriceListAssignmentInputDto> assignments)
    {
        var tokens = assignments
            .Select(a => a.AssignmentType switch
            {
                PriceListAssignmentType.Market => $"Market:{a.MarketId:D}",
                PriceListAssignmentType.CustomerSegment => $"Segment:{a.CustomerSegmentId:D}",
                PriceListAssignmentType.MemberGroup => $"MemberGroup:{a.MemberGroupKey?.ToString("D") ?? a.MemberGroupName ?? "(unspecified)"}",
                _ => a.AssignmentType.ToString()
            })
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();

        return tokens.Count == 0 ? "(none)" : string.Join(", ", tokens);
    }

    private sealed class PriceListPayload
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Alias { get; set; }
        public string? CurrencyCode { get; set; }
        public bool? PricesIncludeTax { get; set; }
        public int? Priority { get; set; }
        public bool? IsActive { get; set; }
        public DateTime? StartsAtUtc { get; set; }
        public DateTime? EndsAtUtc { get; set; }
        public List<PriceListAssignmentInputDto>? Assignments { get; set; }
        public List<PriceListEntryPayload>? Entries { get; set; }
    }

    private sealed class PriceListEntryPayload
    {
        public Guid ProductId { get; set; }
        public string? CurrencyCode { get; set; }
        public decimal Price { get; set; }
        public decimal? CompareAtPrice { get; set; }
        public int? MinQuantity { get; set; }
        public bool? PricesIncludeTax { get; set; }
    }
}
