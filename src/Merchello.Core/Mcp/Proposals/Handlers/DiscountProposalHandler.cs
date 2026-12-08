using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class DiscountProposalHandler(IDiscountService discountService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public McpActionKind ActionKind => McpActionKind.Discount;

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
        DiscountPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<DiscountPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid discount arguments: {ex.Message}");
            return result;
        }

        if (payload == null)
        {
            result.AddErrorMessage("Discount arguments are required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(payload.Name))
        {
            result.AddErrorMessage("name is required.");
            return result;
        }

        payload.Name = payload.Name.Trim();
        if (!string.IsNullOrWhiteSpace(payload.Code))
        {
            payload.Code = payload.Code.Trim().ToUpperInvariant();
        }

        if (payload.Method == DiscountMethod.Code && string.IsNullOrWhiteSpace(payload.Code) && !payload.Id.HasValue)
        {
            result.AddErrorMessage("code is required when method is 'Code'.");
            return result;
        }

        if (payload.Category != DiscountCategory.FreeShipping && payload.Category != DiscountCategory.BuyXGetY)
        {
            if (payload.ValueType == DiscountValueType.Percentage && (payload.Value <= 0m || payload.Value > 100m))
            {
                result.AddErrorMessage("Percentage discount value must be greater than 0 and at most 100.");
                return result;
            }

            if (payload.ValueType == DiscountValueType.FixedAmount && payload.Value <= 0m)
            {
                result.AddErrorMessage("FixedAmount discount value must be greater than 0.");
                return result;
            }
        }

        if (payload.StartsAt.HasValue && payload.EndsAt.HasValue && payload.EndsAt.Value <= payload.StartsAt.Value)
        {
            result.AddErrorMessage("endsAt must be after startsAt.");
            return result;
        }

        if (!string.IsNullOrWhiteSpace(payload.Code))
        {
            var available = await discountService.IsCodeAvailableAsync(payload.Code, payload.Id, ct);
            if (!available)
            {
                result.AddErrorMessage($"Discount code '{payload.Code}' is already in use.");
                return result;
            }
        }

        var targetIds = new List<string>();
        var changes = new List<McpProposalChangeItem>();
        var valueDesc = payload.Category == DiscountCategory.FreeShipping
            ? "Free Shipping"
            : payload.ValueType == DiscountValueType.Percentage
                ? $"{payload.Value}% off"
                : payload.ValueType == DiscountValueType.Free
                    ? "Free"
                    : $"{payload.Value:0.00} off";

        if (payload.Id.HasValue)
        {
            var existing = await discountService.GetByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                result.AddErrorMessage($"Discount '{payload.Id}' was not found.");
                return result;
            }

            targetIds.Add($"discount:{existing.Id:D}");
            changes.Add(new McpProposalChangeItem
            {
                Entity = "Discount",
                Field = payload.Name,
                Operation = "update",
                OldValue = $"{existing.Name} ({existing.Category}, {existing.ValueType}={existing.Value}, Code={existing.Code ?? "auto"})",
                NewValue = $"{payload.Name} ({payload.Category}, {valueDesc}, Code={payload.Code ?? "auto"})"
            });
        }
        else
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "Discount",
                Field = payload.Name,
                Operation = "create",
                NewValue = $"{payload.Name} ({payload.Category}, {payload.Method}, {valueDesc}" +
                        (string.IsNullOrWhiteSpace(payload.Code) ? ")" : $", Code={payload.Code})")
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
            Title = payload.Id.HasValue ? $"Update Discount: {payload.Name}" : $"Create Discount: {payload.Name}",
            Summary = $"{(payload.Id.HasValue ? "Update" : "Create")} {payload.Method} discount '{payload.Name}' ({valueDesc}).",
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
            var existing = await discountService.GetByIdAsync(id, ct);
            object snapshotObj = existing == null
                ? new { missing = true, id }
                : new { missing = false, existing.Id, existing.Name, existing.Code, existing.Value, existing.Status, existing.DateUpdated };
            return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snapshotObj, JsonOptions));
        }

        var code = payload.TryGetProperty("code", out var cEl) ? cEl.GetString() : null;
        var codeAvailable = string.IsNullOrWhiteSpace(code) || await discountService.IsCodeAvailableAsync(code, null, ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new { code, codeAvailable }, JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<DiscountPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid discount payload.");
            return result;
        }

        if (payload.Id.HasValue)
        {
            var upd = await discountService.UpdateAsync(payload.Id.Value, new UpdateDiscountParameters
            {
                Name = payload.Name,
                Description = payload.Description,
                Code = payload.Code,
                ValueType = payload.ValueType,
                Value = payload.Value,
                StartsAt = payload.StartsAt,
                EndsAt = payload.EndsAt,
                TotalUsageLimit = payload.TotalUsageLimit,
                PerCustomerUsageLimit = payload.PerCustomerUsageLimit,
                PerOrderUsageLimit = payload.PerOrderUsageLimit,
                RequirementType = payload.RequirementType,
                RequirementValue = payload.RequirementValue,
                CanCombineWithProductDiscounts = payload.CanCombineWithProductDiscounts,
                CanCombineWithOrderDiscounts = payload.CanCombineWithOrderDiscounts,
                CanCombineWithShippingDiscounts = payload.CanCombineWithShippingDiscounts,
                ApplyAfterTax = payload.ApplyAfterTax,
                Priority = payload.Priority,
                TargetRules = payload.TargetRules,
                BuyXGetYConfig = payload.BuyXGetYConfig,
                FreeShippingConfig = payload.FreeShippingConfig
            }, ct);

            if (!upd.Success || upd.ResultObject == null)
            {
                foreach (var msg in upd.Messages)
                {
                    result.Messages.Add(msg);
                }

                if (result.Success)
                {
                    result.AddErrorMessage("Failed to update discount.");
                }

                return result;
            }

            result.ResultObject = new
            {
                id = upd.ResultObject.Id,
                name = upd.ResultObject.Name,
                code = upd.ResultObject.Code,
                status = upd.ResultObject.Status.ToString()
            };
            return result;
        }

        var create = await discountService.CreateAsync(new CreateDiscountParameters
        {
            Name = payload.Name,
            Description = payload.Description,
            Category = payload.Category,
            Method = payload.Method,
            Code = payload.Code,
            ValueType = payload.ValueType,
            Value = payload.Value,
            StartsAt = payload.StartsAt,
            EndsAt = payload.EndsAt,
            TotalUsageLimit = payload.TotalUsageLimit,
            PerCustomerUsageLimit = payload.PerCustomerUsageLimit,
            PerOrderUsageLimit = payload.PerOrderUsageLimit,
            RequirementType = payload.RequirementType,
            RequirementValue = payload.RequirementValue,
            CanCombineWithProductDiscounts = payload.CanCombineWithProductDiscounts,
            CanCombineWithOrderDiscounts = payload.CanCombineWithOrderDiscounts,
            CanCombineWithShippingDiscounts = payload.CanCombineWithShippingDiscounts,
            ApplyAfterTax = payload.ApplyAfterTax,
            Priority = payload.Priority,
            CreatedBy = context.UserKey,
            TargetRules = payload.TargetRules,
            BuyXGetYConfig = payload.BuyXGetYConfig,
            FreeShippingConfig = payload.FreeShippingConfig
        }, ct);

        if (!create.Success || create.ResultObject == null)
        {
            foreach (var msg in create.Messages)
            {
                result.Messages.Add(msg);
            }

            if (result.Success)
            {
                result.AddErrorMessage("Failed to create discount.");
            }

            return result;
        }

        result.ResultObject = new
        {
            id = create.ResultObject.Id,
            name = create.ResultObject.Name,
            code = create.ResultObject.Code,
            status = create.ResultObject.Status.ToString()
        };
        return result;
    }

    private sealed class DiscountPayload
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public DiscountCategory Category { get; set; } = DiscountCategory.AmountOffOrder;
        public DiscountMethod Method { get; set; } = DiscountMethod.Code;
        public string? Code { get; set; }
        public DiscountValueType ValueType { get; set; } = DiscountValueType.Percentage;
        public decimal Value { get; set; }
        public DateTime? StartsAt { get; set; }
        public DateTime? EndsAt { get; set; }
        public int? TotalUsageLimit { get; set; }
        public int? PerCustomerUsageLimit { get; set; }
        public int? PerOrderUsageLimit { get; set; }
        public DiscountRequirementType RequirementType { get; set; } = DiscountRequirementType.None;
        public decimal? RequirementValue { get; set; }
        public bool CanCombineWithProductDiscounts { get; set; }
        public bool CanCombineWithOrderDiscounts { get; set; }
        public bool CanCombineWithShippingDiscounts { get; set; }
        public bool ApplyAfterTax { get; set; }
        public int Priority { get; set; } = 1000;
        public List<CreateDiscountTargetRuleParameters>? TargetRules { get; set; }
        public CreateBuyXGetYParameters? BuyXGetYConfig { get; set; }
        public CreateFreeShippingParameters? FreeShippingConfig { get; set; }
    }
}
