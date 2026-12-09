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

        if (payload.Entries.Count > MaxEntriesPerProposal)
        {
            result.AddErrorMessage($"At most {MaxEntriesPerProposal} price list entries may be staged per proposal.");
            return result;
        }

        foreach (var entry in payload.Entries)
        {
            if (entry.ProductId == Guid.Empty)
            {
                result.AddErrorMessage("Every price list entry requires a valid productId UUID.");
                return result;
            }

            if (entry.Price < 0m)
            {
                result.AddErrorMessage("Price list entry price cannot be negative.");
                return result;
            }

            if (entry.MinQuantity < 1)
            {
                entry.MinQuantity = 1;
            }

            entry.CurrencyCode = string.IsNullOrWhiteSpace(entry.CurrencyCode)
                ? payload.CurrencyCode.Trim().ToUpperInvariant()
                : entry.CurrencyCode.Trim().ToUpperInvariant();
        }

        var targetIds = new List<string>();
        var changes = new List<McpProposalChangeItem>();
        PriceList? existing = null;

        if (payload.Id.HasValue)
        {
            existing = await priceListService.GetPriceListByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                result.AddErrorMessage($"Price list '{payload.Id}' was not found.");
                return result;
            }

            if (string.IsNullOrWhiteSpace(payload.Name))
            {
                payload.Name = existing.Name;
            }

            if (string.IsNullOrWhiteSpace(payload.CurrencyCode))
            {
                payload.CurrencyCode = existing.CurrencyCode;
            }

            targetIds.Add($"price-list:{existing.Id:D}");
            changes.Add(new McpProposalChangeItem
            {
                Entity = "PriceList",
                Field = payload.Name,
                Operation = "update",
                OldValue = $"{existing.Name} ({existing.CurrencyCode}, Priority={existing.Priority}, Entries={existing.Entries?.Count ?? 0})",
                NewValue = $"{payload.Name} ({payload.CurrencyCode.ToUpperInvariant()}, Priority={payload.Priority}, Upserting {payload.Entries.Count} entry/entries)"
            });
        }
        else
        {
            if (string.IsNullOrWhiteSpace(payload.Name))
            {
                result.AddErrorMessage("name is required when creating a price list.");
                return result;
            }

            if (string.IsNullOrWhiteSpace(payload.CurrencyCode) || payload.CurrencyCode.Trim().Length != 3)
            {
                result.AddErrorMessage("A valid 3-letter ISO currencyCode is required.");
                return result;
            }

            payload.Name = payload.Name.Trim();
            payload.CurrencyCode = payload.CurrencyCode.Trim().ToUpperInvariant();
            changes.Add(new McpProposalChangeItem
            {
                Entity = "PriceList",
                Field = payload.Name,
                Operation = "create",
                NewValue = $"{payload.Name} ({payload.CurrencyCode}, Priority={payload.Priority}, {payload.Entries.Count} entry/entries)"
            });
        }

        foreach (var entry in payload.Entries.Take(20))
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "PriceListEntry",
                Field = $"{entry.ProductId:D} (minQty={entry.MinQuantity})",
                Operation = "upsert",
                NewValue = $"{entry.CurrencyCode} {entry.Price:0.00}"
            });
        }

        var affectedCount = Math.Max(1, payload.Entries.Count);
        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = existing != null ? $"Update Price List: {payload.Name}" : $"Create Price List: {payload.Name}",
            Summary = $"{(existing != null ? "Update" : "Create")} price list '{payload.Name}' ({payload.CurrencyCode}) with {payload.Entries.Count} entry upsert(s).",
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
        if (payload.TryGetProperty("id", out var idEl) && Guid.TryParse(idEl.GetString(), out var id))
        {
            var existing = await priceListService.GetPriceListByIdAsync(id, ct);
            object snap = existing == null
                ? new { missing = true, id }
                : new { missing = false, existing.Id, existing.Name, existing.CurrencyCode, existing.DateUpdatedUtc, entryCount = existing.Entries?.Count ?? 0 };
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

        PriceList savedList;
        if (payload.Id.HasValue)
        {
            var upd = await priceListService.UpdatePriceListAsync(payload.Id.Value, new UpdatePriceListDto
            {
                Name = payload.Name,
                CurrencyCode = payload.CurrencyCode,
                PricesIncludeTax = payload.PricesIncludeTax,
                Priority = payload.Priority,
                IsActive = payload.IsActive,
                StartsAtUtc = payload.StartsAtUtc,
                EndsAtUtc = payload.EndsAtUtc,
                Assignments = payload.Assignments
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
                Name = payload.Name,
                Alias = payload.Alias,
                CurrencyCode = payload.CurrencyCode,
                PricesIncludeTax = payload.PricesIncludeTax,
                Priority = payload.Priority,
                IsActive = payload.IsActive,
                StartsAtUtc = payload.StartsAtUtc,
                EndsAtUtc = payload.EndsAtUtc,
                Assignments = payload.Assignments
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
        if (payload.Entries.Count > 0)
        {
            var entryResult = await priceListService.UpsertEntriesAsync(savedList.Id, payload.Entries, ct);
            if (!entryResult.Success)
            {
                foreach (var msg in entryResult.Messages) result.Messages.Add(msg);
                if (result.Success) result.AddErrorMessage("Failed to upsert price list entries.");
                return result;
            }
            upsertedCount = entryResult.ResultObject?.Count ?? payload.Entries.Count;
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

    private sealed class PriceListPayload
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Alias { get; set; }
        public string CurrencyCode { get; set; } = "USD";
        public bool? PricesIncludeTax { get; set; }
        public int Priority { get; set; } = 1000;
        public bool IsActive { get; set; } = true;
        public DateTime? StartsAtUtc { get; set; }
        public DateTime? EndsAtUtc { get; set; }
        public List<PriceListAssignmentInputDto> Assignments { get; set; } = [];
        public List<UpsertPriceListEntryDto> Entries { get; set; } = [];
    }
}
