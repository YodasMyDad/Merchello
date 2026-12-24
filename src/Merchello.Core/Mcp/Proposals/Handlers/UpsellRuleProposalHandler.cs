using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class UpsellRuleProposalHandler(IUpsellService upsellService) : IMcpProposalHandler
{
    public McpActionKind ActionKind => McpActionKind.UpsellRule;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Discounts.Write];

    public bool RequiresTypedConfirm => false;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<UpsellPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        payload.MaxProducts = Math.Clamp(payload.MaxProducts, 1, 20);

        UpsellRule? existing = null;
        if (payload.Id.HasValue)
        {
            existing = await upsellService.GetByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.Rejected($"Upsell rule '{payload.Id}' was not found.");
            }

            if (args.FirstNull("name", "heading", "startsAt", "triggerRules", "recommendationRules") is { } field)
            {
                return McpProposalResult.Rejected($"{field} cannot be cleared. Leave it out to keep its value.");
            }
        }
        else if (string.IsNullOrWhiteSpace(payload.Name) || string.IsNullOrWhiteSpace(payload.Heading))
        {
            return McpProposalResult.Rejected("name and heading are required.");
        }

        var startsAt = args.Has("startsAt") ? payload.StartsAt : existing?.StartsAt;
        var endsAt = args.Has("endsAt") ? payload.EndsAt : existing?.EndsAt;
        if ((args.Has("startsAt") || args.Has("endsAt")) && startsAt.HasValue && endsAt.HasValue && endsAt.Value <= startsAt.Value)
        {
            return McpProposalResult.Rejected("endsAt must be after startsAt.");
        }

        var name = existing?.Name ?? payload.Name;
        var heading = existing?.Heading ?? payload.Heading;
        IReadOnlyList<string> targetIds = existing != null ? [$"upsell:{existing.Id:D}"] : [];
        var payloadJson = McpProposalJson.Serialize(existing != null ? args.ToChangePayload() : args.ToCreatePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = existing != null ? $"Update Upsell Rule: {McpProposalText.Quote(name)}" : $"Create Upsell Rule: {McpProposalText.Quote(name)}",
                Summary = $"{(existing != null ? "Update" : "Create")} upsell rule {McpProposalText.Quote(name)} ({McpProposalText.Quote(heading)}).",
                PayloadJson = payloadJson,
                Preview = new McpProposalPreview { AffectedCount = 1, Skipped = args.Ignored },
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = false,
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        if (!McpProposalArguments<UpsellPayload>.TryRead(payload, out var args, out _))
        {
            return null;
        }

        if (!args.Value.Id.HasValue)
        {
            return McpProposalState.ForNew(
                $"UpsellRule: {args.Value.Name}",
                [
                    new McpProposalChangeItem
                    {
                        Entity = $"UpsellRule: {args.Value.Name}",
                        Field = "Status",
                        NewValue = (args.Value.StartsAt > DateTime.UtcNow ? UpsellStatus.Scheduled : UpsellStatus.Draft).ToString(),
                        Operation = "create"
                    }
                ]);
        }

        var existing = await upsellService.GetByIdAsync(args.Value.Id.Value, ct);
        if (existing == null)
        {
            return null;
        }

        var status = existing.Status;
        if ((args.Has("startsAt") || args.Has("endsAt")) &&
            existing.Status is UpsellStatus.Active or UpsellStatus.Scheduled or UpsellStatus.Expired)
        {
            var now = DateTime.UtcNow;
            var endsAt = args.Has("endsAt") ? args.Value.EndsAt : existing.EndsAt;
            status = endsAt <= now ? UpsellStatus.Expired
                : (args.Value.StartsAt ?? existing.StartsAt) > now ? UpsellStatus.Scheduled
                : UpsellStatus.Active;
        }

        var label = $"UpsellRule: {existing.Name}";
        return McpProposalState.ForExisting(
            label,
            McpProposalJson.ToObject(ToPayload(existing)),
            status == existing.Status
                ? null
                :
                [
                    new McpProposalChangeItem
                    {
                        Entity = label,
                        Field = "Status",
                        OldValue = existing.Status.ToString(),
                        NewValue = status.ToString(),
                        Note = "The status follows the start and end date."
                    }
                ]);
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        if (payload.TryGetProperty("id", out var idEl) &&
            idEl.ValueKind == JsonValueKind.String &&
            Guid.TryParse(idEl.GetString(), out var id))
        {
            var existing = await upsellService.GetByIdAsync(id, ct);
            object snapshotObj = existing == null
                ? new { missing = true, id }
                : new { missing = false, existing.Id, existing.Name, existing.Heading, existing.Status, existing.DateUpdated };
            return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snapshotObj));
        }

        var name = payload.TryGetProperty("name", out var nEl) ? nEl.GetString() : string.Empty;
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new { mode = "create", name }));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        using var payloadDoc = JsonDocument.Parse(proposal.PayloadJson ?? "{}");
        if (!McpProposalArguments<UpsellPayload>.TryRead(payloadDoc.RootElement, out var args, out var error))
        {
            return McpProposalResult.NotApplied(error);
        }

        var payload = args.Value;
        if (payload.Id.HasValue)
        {
            // A property that is not in the payload is null here, which the service leaves alone.
            var changes = payloadDoc.RootElement.Deserialize<UpdateUpsellParameters>(McpProposalJson.Options)!;
            changes.Description = args.IsNull("description") ? string.Empty : changes.Description;
            changes.Message = args.IsNull("message") ? string.Empty : changes.Message;
            changes.ClearEndsAt = args.IsNull("endsAt");

            var upd = await upsellService.UpdateAsync(payload.Id.Value, changes, ct);
            return upd.Success && upd.ResultObject != null
                ? McpProposalResult.Applied(ToOutput(upd.ResultObject))
                : McpProposalResult.NotApplied(upd, "Failed to update upsell rule.");
        }

        var create = await upsellService.CreateAsync(new CreateUpsellParameters
        {
            Name = payload.Name,
            Description = payload.Description,
            Heading = payload.Heading,
            Message = payload.Message,
            Priority = payload.Priority,
            MaxProducts = payload.MaxProducts,
            SortBy = payload.SortBy,
            SuppressIfInCart = payload.SuppressIfInCart,
            DisplayLocation = payload.DisplayLocation,
            CheckoutMode = payload.CheckoutMode,
            DefaultChecked = payload.DefaultChecked,
            AutoAddToBasket = payload.AutoAddToBasket,
            StartsAt = payload.StartsAt,
            EndsAt = payload.EndsAt,
            CreatedBy = context.UserKey,
            TriggerRules = payload.TriggerRules,
            RecommendationRules = payload.RecommendationRules
        }, ct);

        return create.Success && create.ResultObject != null
            ? McpProposalResult.Applied(ToOutput(create.ResultObject))
            : McpProposalResult.NotApplied(create, "Failed to create upsell rule.");
    }

    private static object ToOutput(UpsellRule rule) => new
    {
        id = rule.Id,
        name = rule.Name,
        heading = rule.Heading,
        status = rule.Status.ToString()
    };

    private static UpsellPayload ToPayload(UpsellRule rule) => new()
    {
        Id = rule.Id,
        Name = rule.Name,
        Description = rule.Description,
        Heading = rule.Heading,
        Message = rule.Message,
        Priority = rule.Priority,
        MaxProducts = rule.MaxProducts,
        SortBy = rule.SortBy,
        SuppressIfInCart = rule.SuppressIfInCart,
        DisplayLocation = rule.DisplayLocation,
        CheckoutMode = rule.CheckoutMode,
        DefaultChecked = rule.DefaultChecked,
        AutoAddToBasket = rule.AutoAddToBasket,
        StartsAt = rule.StartsAt,
        EndsAt = rule.EndsAt,
        TriggerRules = rule.TriggerRules.Select(ToTriggerRule).ToList(),
        RecommendationRules = rule.RecommendationRules.Select(r => new CreateUpsellRecommendationRuleParameters
        {
            RecommendationType = r.RecommendationType,
            RecommendationIds = r.GetRecommendationIdsList(),
            MatchTriggerFilters = r.MatchTriggerFilters,
            MatchFilterIds = r.GetMatchFilterIdsList()
        }).ToList()
    };

    /// <summary>
    /// Basket value triggers keep their amounts, not IDs, in <see cref="UpsellTriggerRule.TriggerIds"/>.
    /// </summary>
    private static CreateUpsellTriggerRuleParameters ToTriggerRule(UpsellTriggerRule rule)
    {
        var amounts = rule.TriggerIds?.TrimStart().StartsWith('{') == true
            ? JsonSerializer.Deserialize<CreateUpsellTriggerRuleParameters>(rule.TriggerIds, McpProposalJson.Options)
            : null;

        return new CreateUpsellTriggerRuleParameters
        {
            TriggerType = rule.TriggerType,
            TriggerIds = amounts == null ? rule.GetTriggerIdsList() : null,
            Value = amounts?.Value,
            Min = amounts?.Min,
            Max = amounts?.Max,
            ExtractFilterIds = rule.GetExtractFilterIdsList()
        };
    }

    private sealed class UpsellPayload
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string Heading { get; set; } = string.Empty;
        public string? Message { get; set; }
        public int Priority { get; set; } = 1000;
        public int MaxProducts { get; set; } = 4;
        public UpsellSortBy SortBy { get; set; } = UpsellSortBy.BestSeller;
        public bool SuppressIfInCart { get; set; } = true;
        public UpsellDisplayLocation DisplayLocation { get; set; } = UpsellDisplayLocation.All;
        public CheckoutUpsellMode CheckoutMode { get; set; } = CheckoutUpsellMode.Inline;
        public bool DefaultChecked { get; set; }
        public bool AutoAddToBasket { get; set; }
        public DateTime? StartsAt { get; set; }
        public DateTime? EndsAt { get; set; }
        public List<CreateUpsellTriggerRuleParameters>? TriggerRules { get; set; }
        public List<CreateUpsellRecommendationRuleParameters>? RecommendationRules { get; set; }
    }
}
