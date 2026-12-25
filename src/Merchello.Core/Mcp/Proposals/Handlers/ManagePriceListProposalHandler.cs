using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ManagePriceListProposalHandler(IPriceListService priceListService) : IMcpProposalHandler
{
    private const int MaxEntriesPerProposal = 100;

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
        if (!McpProposalArguments<PriceListPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        var entries = payload.Entries ?? [];
        if (entries.Count > MaxEntriesPerProposal)
        {
            return McpProposalResult.Rejected($"At most {MaxEntriesPerProposal} price list entries may be staged per proposal.");
        }

        if (payload.Id == Guid.Empty)
        {
            return McpProposalResult.Rejected("id must be a valid non-empty price list UUID.");
        }

        PriceList? existing = null;
        if (payload.Id.HasValue)
        {
            existing = await priceListService.GetPriceListByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.Rejected($"Price list '{payload.Id}' was not found.");
            }

            if (args.FirstNull("name", "currencyCode", "priority", "isActive") is { } field)
            {
                return McpProposalResult.Rejected($"{field} cannot be cleared. Leave it out to keep its value.");
            }

            if (args.Has("alias") && payload.Alias != existing.Alias)
            {
                return McpProposalResult.Rejected("The alias of an existing price list cannot be changed.");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(payload.Name))
            {
                return McpProposalResult.Rejected("name is required when creating a price list.");
            }

            payload.Priority ??= 1000;
            payload.IsActive ??= true;
        }

        if (existing == null || args.Has("currencyCode"))
        {
            if (!TryNormalizeIsoCurrencyCode(payload.CurrencyCode, out var currencyCode))
            {
                return McpProposalResult.Rejected("A valid 3-letter ISO currencyCode is required (e.g. USD, EUR, GBP).");
            }

            payload.CurrencyCode = currencyCode;
        }

        var startsAt = args.Has("startsAtUtc") ? payload.StartsAtUtc : existing?.StartsAtUtc;
        var endsAt = args.Has("endsAtUtc") ? payload.EndsAtUtc : existing?.EndsAtUtc;
        if ((args.Has("startsAtUtc") || args.Has("endsAtUtc")) && startsAt.HasValue && endsAt.HasValue && endsAt.Value <= startsAt.Value)
        {
            return McpProposalResult.Rejected("endsAtUtc must be later than startsAtUtc.");
        }

        payload.Assignments = payload.Assignments == null ? null : SortAssignments(payload.Assignments);
        foreach (var entry in entries)
        {
            var entryError = NormalizeEntry(entry, payload.CurrencyCode ?? existing!.CurrencyCode);
            if (entryError != null)
            {
                return McpProposalResult.Rejected(entryError);
            }
        }

        if (entries.GroupBy(e => (e.ProductId, e.CurrencyCode, e.MinQuantity)).Any(g => g.Count() > 1))
        {
            return McpProposalResult.Rejected("entries lists the same product, currency and minimum quantity more than once.");
        }

        var change = existing != null ? args.ToChangePayload("entries") : args.ToCreatePayload();
        for (var i = 0; i < entries.Count; i++)
        {
            // These three identify the entry, so they are always part of it
            var entryChange = change["entries"]![i]!.AsObject();
            entryChange["currencyCode"] = entries[i].CurrencyCode;
            entryChange["minQuantity"] = entries[i].MinQuantity;
        }

        var name = existing?.Name ?? payload.Name;
        IReadOnlyList<string> targetIds = existing != null ? [$"price-list:{existing.Id:D}"] : [];
        var payloadJson = McpProposalJson.Serialize(change);
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = existing != null ? $"Update Price List: {McpProposalText.Quote(name)}" : $"Create Price List: {McpProposalText.Quote(name)}",
                Summary = $"{(existing != null ? "Update" : "Create")} price list {McpProposalText.Quote(name)} with {entries.Count} entry upsert(s).",
                PayloadJson = payloadJson,
                Preview = new McpProposalPreview { Skipped = args.Ignored, AffectedCount = Math.Max(1, entries.Count) },
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = false,
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<PriceListPayload>(McpProposalJson.Options)!;
        PriceList? existing = null;
        if (change.Id.HasValue)
        {
            existing = await priceListService.GetPriceListByIdAsync(change.Id.Value, ct);
            if (existing == null)
            {
                return null;
            }
        }

        var labels = new Dictionary<string, string> { [string.Empty] = $"PriceList: {existing?.Name ?? change.Name}" };
        var currentEntries = new JsonArray();
        var entries = change.Entries ?? [];
        for (var i = 0; i < entries.Count; i++)
        {
            labels[$"entries[{i}]"] = $"PriceListEntry: {entries[i].ProductId:D}, {entries[i].CurrencyCode}, from quantity {entries[i].MinQuantity}";
            var entry = FindEntry(existing, entries[i]);
            currentEntries.Add(entry == null ? null : McpProposalJson.ToObject(ToPayload(entry)));
        }

        JsonObject? current = null;
        if (existing != null)
        {
            current = McpProposalJson.ToObject(ToPayload(existing));
            current["entries"] = currentEntries;
        }

        return new McpProposalState { Current = current, EntityLabels = labels };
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
            return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snap));
        }

        var all = await priceListService.GetPriceListsAsync(includeInactive: true, ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(
            all.OrderBy(pl => pl.Id).Select(pl => new { pl.Id, pl.Alias, pl.Name }).ToList()));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var payload = McpProposalJson.Read<PriceListPayload>(change);

        var progress = context.Progress;
        PriceList? savedList = null;
        PriceList? existing = null;
        if (payload.Id.HasValue)
        {
            existing = await priceListService.GetPriceListByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.NotApplied($"Price list '{payload.Id}' was not found.");
            }

            savedList = existing;
            if (change.Any(p => p.Key is not ("id" or "alias" or "entries")))
            {
                // The service replaces the whole list, so everything the payload does not name goes back unchanged.
                var current = ToPayload(existing);
                var update = McpProposalJson.Overlay(
                    new UpdatePriceListDto
                    {
                        Name = existing.Name,
                        CurrencyCode = existing.CurrencyCode,
                        PricesIncludeTax = existing.PricesIncludeTax,
                        Priority = existing.Priority,
                        IsActive = existing.IsActive,
                        StartsAtUtc = existing.StartsAtUtc,
                        EndsAtUtc = existing.EndsAtUtc,
                        Assignments = current.Assignments!
                    },
                    change);
                update.Assignments ??= [];
                progress.AddStep(
                    $"price list {McpProposalText.Quote(update.Name)}",
                    "Failed to update price list.",
                    () => priceListService.UpdatePriceListAsync(existing.Id, update, ct),
                    saved => savedList = saved);
            }
        }
        else
        {
            var create = new CreatePriceListDto
            {
                Name = payload.Name ?? string.Empty,
                Alias = payload.Alias,
                CurrencyCode = payload.CurrencyCode ?? string.Empty,
                PricesIncludeTax = payload.PricesIncludeTax,
                Priority = payload.Priority ?? 1000,
                IsActive = payload.IsActive ?? true,
                StartsAtUtc = payload.StartsAtUtc,
                EndsAtUtc = payload.EndsAtUtc,
                Assignments = payload.Assignments ?? []
            };
            progress.AddStep(
                $"price list {McpProposalText.Quote(create.Name)}",
                "Failed to create price list.",
                () => priceListService.CreatePriceListAsync(create, ct),
                saved => savedList = saved);
        }

        var upsertedCount = 0;
        var entryChanges = (change["entries"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (entryChanges.Count > 0)
        {
            var upserts = entryChanges.Select((entryChange, i) =>
            {
                var entry = FindEntry(existing, payload.Entries![i]);
                return McpProposalJson.Overlay(
                    new UpsertPriceListEntryDto
                    {
                        CompareAtPrice = entry?.CompareAtPrice,
                        PricesIncludeTax = entry?.PricesIncludeTax
                    },
                    entryChange);
            }).ToList();

            progress.AddStep(
                $"{upserts.Count} price(s)",
                "Failed to upsert price list entries.",
                () => priceListService.UpsertEntriesAsync(savedList!.Id, upserts, ct),
                entries => upsertedCount = entries.Count);
        }

        return await progress.RunStepsAsync() ?? McpProposalResult.Applied(new
        {
            id = savedList!.Id,
            name = savedList.Name,
            alias = savedList.Alias,
            currencyCode = savedList.CurrencyCode,
            upsertedEntries = upsertedCount
        });
    }

    private static string? NormalizeEntry(PriceListEntryPayload entry, string listCurrencyCode)
    {
        if (entry.ProductId == Guid.Empty)
        {
            return "Every price list entry requires a valid productId UUID.";
        }

        if (entry.Price is null)
        {
            return "Every price list entry requires a price.";
        }

        if (entry.Price < 0m)
        {
            return "Price list entry price cannot be negative.";
        }

        if (entry.CompareAtPrice < 0m)
        {
            return "Price list entry compareAtPrice cannot be negative.";
        }

        var currencyCode = listCurrencyCode;
        if (entry.CurrencyCode != null && !TryNormalizeIsoCurrencyCode(entry.CurrencyCode, out currencyCode))
        {
            return $"Invalid entry currencyCode {McpProposalText.Quote(entry.CurrencyCode)}. Must be a 3-letter ISO code.";
        }

        entry.CurrencyCode = currencyCode;
        entry.MinQuantity = Math.Max(1, entry.MinQuantity ?? 1);
        return null;
    }

    private static PriceListEntry? FindEntry(PriceList? priceList, PriceListEntryPayload entry) =>
        priceList?.Entries?.FirstOrDefault(e =>
            e.ProductId == entry.ProductId &&
            string.Equals(e.CurrencyCode, entry.CurrencyCode, StringComparison.OrdinalIgnoreCase) &&
            e.MinQuantity == entry.MinQuantity);

    private static PriceListPayload ToPayload(PriceList priceList) => new()
    {
        Id = priceList.Id,
        Name = priceList.Name,
        Alias = priceList.Alias,
        CurrencyCode = priceList.CurrencyCode,
        PricesIncludeTax = priceList.PricesIncludeTax,
        Priority = priceList.Priority,
        IsActive = priceList.IsActive,
        StartsAtUtc = priceList.StartsAtUtc,
        EndsAtUtc = priceList.EndsAtUtc,
        Assignments = SortAssignments((priceList.Assignments ?? []).Select(a => new PriceListAssignmentInputDto
        {
            AssignmentType = a.AssignmentType,
            MarketId = a.MarketId,
            CustomerSegmentId = a.CustomerSegmentId,
            MemberGroupKey = a.MemberGroupKey,
            MemberGroupName = a.MemberGroupName
        }))
    };

    private static PriceListEntryPayload ToPayload(PriceListEntry entry) => new()
    {
        ProductId = entry.ProductId,
        CurrencyCode = entry.CurrencyCode.ToUpperInvariant(),
        Price = entry.Price,
        CompareAtPrice = entry.CompareAtPrice,
        MinQuantity = entry.MinQuantity,
        PricesIncludeTax = entry.PricesIncludeTax
    };

    private static List<PriceListAssignmentInputDto> SortAssignments(IEnumerable<PriceListAssignmentInputDto> assignments) =>
        assignments
            .OrderBy(a => a.AssignmentType)
            .ThenBy(a => a.MarketId)
            .ThenBy(a => a.CustomerSegmentId)
            .ThenBy(a => a.MemberGroupKey)
            .ThenBy(a => a.MemberGroupName, StringComparer.Ordinal)
            .ToList();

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
        public decimal? Price { get; set; }
        public decimal? CompareAtPrice { get; set; }
        public int? MinQuantity { get; set; }
        public bool? PricesIncludeTax { get; set; }
    }
}
