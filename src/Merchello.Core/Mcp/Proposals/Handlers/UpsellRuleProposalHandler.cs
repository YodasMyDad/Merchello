using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class UpsellRuleProposalHandler(IUpsellService upsellService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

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
        var result = new CrudResult<McpStagedProposalData>();
        UpsellPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<UpsellPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid upsell rule arguments: {ex.Message}");
            return result;
        }

        if (payload == null)
        {
            result.AddErrorMessage("Upsell rule arguments are required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(payload.Name) || string.IsNullOrWhiteSpace(payload.Heading))
        {
            result.AddErrorMessage("name and heading are required.");
            return result;
        }

        payload.Name = payload.Name.Trim();
        payload.Heading = payload.Heading.Trim();
        payload.MaxProducts = Math.Clamp(payload.MaxProducts, 1, 20);

        if (payload.StartsAt.HasValue && payload.EndsAt.HasValue && payload.EndsAt.Value <= payload.StartsAt.Value)
        {
            result.AddErrorMessage("endsAt must be after startsAt.");
            return result;
        }

        var targetIds = new List<string>();
        var changes = new List<McpProposalChangeItem>();

        if (payload.Id.HasValue)
        {
            var existing = await upsellService.GetByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                result.AddErrorMessage($"Upsell rule '{payload.Id}' was not found.");
                return result;
            }

            targetIds.Add($"upsell:{existing.Id:D}");
            changes.Add(new McpProposalChangeItem
            {
                Entity = "UpsellRule",
                Field = payload.Name,
                Operation = "update",
                OldValue = $"{existing.Name} (Heading='{existing.Heading}', MaxProducts={existing.MaxProducts})",
                NewValue = $"{payload.Name} (Heading='{payload.Heading}', MaxProducts={payload.MaxProducts}, Location={payload.DisplayLocation})"
            });
        }
        else
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "UpsellRule",
                Field = payload.Name,
                Operation = "create",
                NewValue = $"{payload.Name} (Heading='{payload.Heading}', MaxProducts={payload.MaxProducts}, Location={payload.DisplayLocation})"
            });
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            AffectedCount = 1
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = payload.Id.HasValue ? $"Update Upsell Rule: {payload.Name}" : $"Create Upsell Rule: {payload.Name}",
            Summary = $"{(payload.Id.HasValue ? "Update" : "Create")} upsell rule '{payload.Name}' ('{payload.Heading}').",
            PayloadJson = payloadJson,
            Preview = preview,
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
        if (payload.TryGetProperty("id", out var idEl) &&
            idEl.ValueKind == JsonValueKind.String &&
            Guid.TryParse(idEl.GetString(), out var id))
        {
            var existing = await upsellService.GetByIdAsync(id, ct);
            object snapshotObj = existing == null
                ? new { missing = true, id }
                : new { missing = false, existing.Id, existing.Name, existing.Heading, existing.Status, existing.DateUpdated };
            return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snapshotObj, JsonOptions));
        }

        var name = payload.TryGetProperty("name", out var nEl) ? nEl.GetString() : string.Empty;
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new { mode = "create", name }, JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<UpsellPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid upsell rule payload.");
            return result;
        }

        if (payload.Id.HasValue)
        {
            var upd = await upsellService.UpdateAsync(payload.Id.Value, new UpdateUpsellParameters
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
                TriggerRules = payload.TriggerRules,
                RecommendationRules = payload.RecommendationRules
            }, ct);

            if (!upd.Success || upd.ResultObject == null)
            {
                foreach (var msg in upd.Messages)
                {
                    result.Messages.Add(msg);
                }

                if (result.Success)
                {
                    result.AddErrorMessage("Failed to update upsell rule.");
                }

                return result;
            }

            result.ResultObject = new
            {
                id = upd.ResultObject.Id,
                name = upd.ResultObject.Name,
                heading = upd.ResultObject.Heading,
                status = upd.ResultObject.Status.ToString()
            };
            return result;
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

        if (!create.Success || create.ResultObject == null)
        {
            foreach (var msg in create.Messages)
            {
                result.Messages.Add(msg);
            }

            if (result.Success)
            {
                result.AddErrorMessage("Failed to create upsell rule.");
            }

            return result;
        }

        result.ResultObject = new
        {
            id = create.ResultObject.Id,
            name = create.ResultObject.Name,
            heading = create.ResultObject.Heading,
            status = create.ResultObject.Status.ToString()
        };
        return result;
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
