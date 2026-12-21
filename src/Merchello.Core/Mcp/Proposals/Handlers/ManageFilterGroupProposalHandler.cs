using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ManageFilterGroupProposalHandler(IProductFilterService filterService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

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
        var result = new CrudResult<McpStagedProposalData>();
        FilterGroupPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<FilterGroupPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid filter group arguments: {ex.Message}");
            return result;
        }

        if (payload == null)
        {
            result.AddErrorMessage("Filter group arguments are required.");
            return result;
        }

        if (!payload.Id.HasValue && string.IsNullOrWhiteSpace(payload.Name))
        {
            result.AddErrorMessage("name is required when creating a filter group.");
            return result;
        }

        var targetIds = new List<string>();
        var changes = new List<McpProposalChangeItem>();

        if (payload.Id.HasValue)
        {
            var existing = await filterService.GetFilterGroup(payload.Id.Value, ct);
            if (existing == null)
            {
                result.AddErrorMessage($"FilterGroup '{payload.Id}' was not found.");
                return result;
            }

            targetIds.Add($"filterGroup:{existing.Id:D}");
            if (!string.IsNullOrWhiteSpace(payload.Name) && !string.Equals(existing.Name, payload.Name.Trim(), StringComparison.Ordinal))
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "ProductFilterGroup",
                    Field = "Name",
                    Operation = "update",
                    OldValue = existing.Name,
                    NewValue = payload.Name.Trim()
                });
            }
        }
        else
        {
            payload.Name = payload.Name!.Trim();
            changes.Add(new McpProposalChangeItem
            {
                Entity = "ProductFilterGroup",
                Field = "Name",
                Operation = "create",
                NewValue = payload.Name
            });
        }

        foreach (var filter in payload.Filters)
        {
            if (string.IsNullOrWhiteSpace(filter.Name))
            {
                result.AddErrorMessage("Every filter entry must have a non-empty name.");
                return result;
            }

            filter.Name = filter.Name.Trim();
            changes.Add(new McpProposalChangeItem
            {
                Entity = "ProductFilter",
                Field = filter.Name,
                Operation = filter.Id.HasValue ? "update" : "create",
                NewValue = string.IsNullOrWhiteSpace(filter.HexColour) ? filter.Name : $"{filter.Name} ({filter.HexColour})"
            });
        }

        if (changes.Count == 0)
        {
            result.AddErrorMessage("No filter group or filter changes were specified.");
            return result;
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = payload.Id.HasValue ? $"Update Filter Group ({changes.Count} change(s))" : $"Create Filter Group: {payload.Name}",
            Summary = $"{(payload.Id.HasValue ? "Update" : "Create")} filter group with {payload.Filters.Count} filter(s).",
            PayloadJson = payloadJson,
            Preview = new McpProposalPreview { Changes = changes, AffectedCount = Math.Max(1, changes.Count) },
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
        var all = await filterService.GetFilterGroups(ct);
        var canonical = JsonSerializer.Serialize(
            all.OrderBy(g => g.Id).Select(g => new
            {
                g.Id,
                g.Name,
                g.SortOrder,
                Filters = g.Filters.OrderBy(f => f.Id).Select(f => new { f.Id, f.Name, f.HexColour }).ToList()
            }).ToList(),
            JsonOptions);

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<FilterGroupPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid filter group payload.");
            return result;
        }

        Guid groupId;
        if (payload.Id.HasValue)
        {
            groupId = payload.Id.Value;
            if (!string.IsNullOrWhiteSpace(payload.Name) || payload.SortOrder.HasValue)
            {
                var upd = await filterService.UpdateFilterGroup(groupId, payload.Name?.Trim(), payload.SortOrder, ct);
                if (!upd.Success)
                {
                    foreach (var msg in upd.Messages) result.Messages.Add(msg);
                    return result;
                }
            }
        }
        else
        {
            var create = await filterService.CreateFilterGroup(payload.Name!, ct);
            if (!create.Success || create.ResultObject == null)
            {
                foreach (var msg in create.Messages) result.Messages.Add(msg);
                if (result.Success) result.AddErrorMessage("Failed to create filter group.");
                return result;
            }

            groupId = create.ResultObject.Id;
        }

        var filterIds = new List<Guid>();
        foreach (var f in payload.Filters)
        {
            if (f.Id.HasValue)
            {
                var uRes = await filterService.UpdateFilter(new UpdateFilterParameters
                {
                    FilterId = f.Id.Value,
                    Name = f.Name,
                    HexColour = f.HexColour,
                    SortOrder = f.SortOrder
                }, ct);
                if (!uRes.Success || uRes.ResultObject == null)
                {
                    foreach (var msg in uRes.Messages) result.Messages.Add(msg);
                    return result;
                }

                filterIds.Add(uRes.ResultObject.Id);
            }
            else
            {
                var cRes = await filterService.CreateFilter(new CreateFilterParameters
                {
                    FilterGroupId = groupId,
                    Name = f.Name,
                    HexColour = f.HexColour
                }, ct);
                if (!cRes.Success || cRes.ResultObject == null)
                {
                    foreach (var msg in cRes.Messages) result.Messages.Add(msg);
                    return result;
                }

                filterIds.Add(cRes.ResultObject.Id);
            }
        }

        result.ResultObject = new { filterGroupId = groupId, filterIds };
        return result;
    }

    private sealed class FilterGroupPayload
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public int? SortOrder { get; set; }
        public List<FilterItem> Filters { get; set; } = [];
    }

    private sealed class FilterItem
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? HexColour { get; set; }
        public int? SortOrder { get; set; }
    }
}
