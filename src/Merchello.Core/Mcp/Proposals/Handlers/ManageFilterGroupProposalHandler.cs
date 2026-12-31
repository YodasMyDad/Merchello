using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ManageFilterGroupProposalHandler(IProductFilterService filterService) : IMcpProposalHandler
{
    public McpActionKind ActionKind => McpActionKind.ManageFilterGroup;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Catalog.Write];

    public bool RequiresTypedConfirm => false;

    public bool RequiresGlobalResourceAuthorization(JsonElement payload, IStoreContext? storeContext) => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<FilterGroupPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        ProductFilterGroup? existing = null;
        if (payload.Id.HasValue)
        {
            existing = await filterService.GetFilterGroup(payload.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.Rejected($"FilterGroup '{payload.Id}' was not found.");
            }

            if (args.FirstNull("name", "sortOrder", "filters") is { } field)
            {
                return McpProposalResult.Rejected($"{field} cannot be cleared. Leave it out to keep its value.");
            }
        }
        else if (string.IsNullOrWhiteSpace(payload.Name))
        {
            return McpProposalResult.Rejected("name is required when creating a filter group.");
        }

        var filters = payload.Filters ?? [];
        var change = args.ToChangePayload("filters");
        for (var i = 0; i < filters.Count; i++)
        {
            var filter = filters[i];
            var filterChange = change["filters"]![i]!.AsObject();
            if (filter.Id.HasValue && (existing == null || existing.Filters.All(f => f.Id != filter.Id.Value)))
            {
                return McpProposalResult.Rejected($"Filter '{filter.Id}' does not belong to this filter group.");
            }

            if (McpProposalJson.IsCleared(filterChange, "name") || (!filter.Id.HasValue && filter.Name == null))
            {
                return McpProposalResult.Rejected("Every filter entry must have a non-empty name.");
            }

            if (filter.Id.HasValue && McpProposalJson.IsCleared(filterChange, "sortOrder"))
            {
                return McpProposalResult.Rejected("sortOrder cannot be cleared. Leave it out to keep its value.");
            }

            if (!ProductInputValidation.TryNormalizeCssHexColor(filter.HexColour, out _))
            {
                return McpProposalResult.Rejected($"Hex colour {McpProposalText.Quote(filter.HexColour)} must be a valid CSS hex colour (e.g. #fff or #ff0000).");
            }
        }

        if (filters.Where(f => f.Id.HasValue).GroupBy(f => f.Id).Any(g => g.Count() > 1))
        {
            return McpProposalResult.Rejected("filters lists a filter more than once.");
        }

        var name = existing?.Name ?? payload.Name;
        IReadOnlyList<string> targetIds = existing != null ? [$"filterGroup:{existing.Id:D}"] : [];
        var payloadJson = McpProposalJson.Serialize(change);
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = existing != null ? $"Update Filter Group: {McpProposalText.Quote(name)}" : $"Create Filter Group: {McpProposalText.Quote(name)}",
                Summary = $"{(existing != null ? "Update" : "Create")} filter group {McpProposalText.Quote(name)} with {filters.Count} filter(s).",
                PayloadJson = payloadJson,
                Preview = new McpProposalPreview { Skipped = args.Ignored, AffectedCount = Math.Max(1, filters.Count) },
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = false,
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<FilterGroupPayload>(McpProposalJson.Options)!;
        var filters = change.Filters ?? [];
        ProductFilterGroup? existing = null;
        if (change.Id.HasValue)
        {
            existing = await filterService.GetFilterGroup(change.Id.Value, ct);
            if (existing == null)
            {
                return null;
            }
        }

        var labels = new Dictionary<string, string> { [string.Empty] = $"ProductFilterGroup: {existing?.Name ?? change.Name}" };
        var currentFilters = new JsonArray();
        for (var i = 0; i < filters.Count; i++)
        {
            var filter = filters[i].Id is { } filterId ? existing?.Filters.FirstOrDefault(f => f.Id == filterId) : null;
            if (filters[i].Id.HasValue && filter == null)
            {
                return null;
            }

            labels[$"filters[{i}]"] = $"ProductFilter: {filter?.Name ?? filters[i].Name}";
            currentFilters.Add(filter == null
                ? null
                : McpProposalJson.ToObject(new FilterItem
                {
                    Id = filter.Id,
                    Name = filter.Name,
                    HexColour = filter.HexColour,
                    SortOrder = filter.SortOrder
                }));
        }

        return new McpProposalState
        {
            Current = existing == null
                ? null
                : new JsonObject
                {
                    ["id"] = existing.Id.ToString("D"),
                    ["name"] = existing.Name,
                    ["sortOrder"] = existing.SortOrder,
                    ["filters"] = currentFilters
                },
            EntityLabels = labels
        };
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var all = await filterService.GetFilterGroups(ct);
        var canonical = JsonSerializer.Serialize(
            all.OrderBy(g => g.Id).Select(g => new
            {
                g.Id,
                g.Name,
                g.SortOrder,
                Filters = g.Filters.OrderBy(f => f.Id).Select(f => new { f.Id, f.Name, f.HexColour }).ToList()
            }).ToList());

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var payload = McpProposalJson.Read<FilterGroupPayload>(change);

        var progress = context.Progress;
        var groupId = payload.Id ?? Guid.Empty;
        var groupName = payload.Name ?? (await filterService.GetFilterGroup(groupId, ct))?.Name;
        if (!payload.Id.HasValue)
        {
            progress.AddStep(
                $"filter group {McpProposalText.Quote(groupName)}",
                "Failed to create filter group.",
                () => filterService.CreateFilterGroup(payload.Name!, ct),
                created => groupId = created.Id);
        }

        if (payload.SortOrder.HasValue || (payload.Id.HasValue && payload.Name != null))
        {
            progress.AddStep(
                payload.Id.HasValue ? $"filter group {McpProposalText.Quote(groupName)}" : $"position of filter group {McpProposalText.Quote(groupName)}",
                "Failed to update filter group.",
                () => filterService.UpdateFilterGroup(groupId, payload.Name, payload.SortOrder, ct));
        }

        var filters = payload.Filters ?? [];
        var filterIds = filters.Select(f => f.Id ?? Guid.Empty).ToArray();
        for (var i = 0; i < filters.Count; i++)
        {
            var index = i;
            var filter = filters[i];
            var name = $"filter {McpProposalText.Quote(filter.Name ?? filter.Id?.ToString("D"))}";
            if (!filter.Id.HasValue)
            {
                progress.AddStep(
                    name,
                    "Failed to create filter.",
                    () => filterService.CreateFilter(new CreateFilterParameters
                    {
                        FilterGroupId = groupId,
                        Name = filter.Name!,
                        HexColour = filter.HexColour
                    }, ct),
                    created => filterIds[index] = created.Id);
            }

            if (filter.Id.HasValue || filter.SortOrder.HasValue)
            {
                var clearsColour = McpProposalJson.IsCleared(change["filters"]![i]!.AsObject(), "hexColour");
                progress.AddStep(
                    filter.Id.HasValue ? name : $"position of {name}",
                    "Failed to update filter.",
                    () => filterService.UpdateFilter(new UpdateFilterParameters
                    {
                        FilterId = filterIds[index],
                        Name = filter.Name,
                        HexColour = clearsColour ? string.Empty : filter.HexColour,
                        SortOrder = filter.SortOrder
                    }, ct));
            }
        }

        return await progress.RunStepsAsync() ?? McpProposalResult.Applied(new { filterGroupId = groupId, filterIds });
    }

    private sealed class FilterGroupPayload
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public int? SortOrder { get; set; }
        public List<FilterItem>? Filters { get; set; }
    }

    private sealed class FilterItem
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? HexColour { get; set; }
        public int? SortOrder { get; set; }
    }
}
