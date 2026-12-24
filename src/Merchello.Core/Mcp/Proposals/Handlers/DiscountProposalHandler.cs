using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class DiscountProposalHandler(IDiscountService discountService) : IMcpProposalHandler
{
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
        if (!McpProposalArguments<DiscountPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        payload.Code = payload.Code?.ToUpperInvariant();

        Discount? existing = null;
        if (payload.Id.HasValue)
        {
            existing = await discountService.GetByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.Rejected($"Discount '{payload.Id}' was not found.");
            }

            if (args.FirstNull(CannotBeCleared) is { } field)
            {
                return McpProposalResult.Rejected($"{field} cannot be cleared. Leave it out to keep its value.");
            }

            if ((args.Has("category") && payload.Category != existing.Category) ||
                (args.Has("method") && payload.Method != existing.Method))
            {
                return McpProposalResult.Rejected("category and method of an existing discount cannot be changed. Create a new discount instead.");
            }

            if (args.Has("code") && existing.Method != DiscountMethod.Code)
            {
                return McpProposalResult.Rejected("An automatic discount has no code.");
            }

            if ((args.Has("buyXGetYConfig") && existing.Category != DiscountCategory.BuyXGetY) ||
                (args.Has("freeShippingConfig") && existing.Category != DiscountCategory.FreeShipping))
            {
                return McpProposalResult.Rejected($"That configuration does not apply to a {existing.Category} discount.");
            }

            var requirementType = args.Has("requirementType") ? payload.RequirementType : existing.RequirementType;
            if (requirementType == DiscountRequirementType.None && args.Has("requirementValue") && !args.IsNull("requirementValue"))
            {
                return McpProposalResult.Rejected("requirementValue needs a requirementType other than None.");
            }

            if (requirementType != DiscountRequirementType.None && args.IsNull("requirementValue"))
            {
                return McpProposalResult.Rejected("requirementValue cannot be cleared. Send requirementType None to remove the requirement.");
            }
        }
        else if (string.IsNullOrWhiteSpace(payload.Name))
        {
            return McpProposalResult.Rejected("name is required.");
        }
        else if (CompleteNewDiscount(payload, args.Has("valueType")) is { } newError)
        {
            return McpProposalResult.Rejected(newError);
        }

        if (FindOutOfRange(payload) is { } rangeError)
        {
            return McpProposalResult.Rejected(rangeError);
        }

        var category = existing?.Category ?? payload.Category;
        var valueType = existing != null && !args.Has("valueType") ? existing.ValueType : payload.ValueType;
        var value = existing != null && !args.Has("value") ? existing.Value : payload.Value;
        if ((existing == null || args.Has("valueType") || args.Has("value")) &&
            category != DiscountCategory.FreeShipping && category != DiscountCategory.BuyXGetY)
        {
            if (valueType == DiscountValueType.Percentage && (value <= 0m || value > 100m))
            {
                return McpProposalResult.Rejected("Percentage discount value must be greater than 0 and at most 100.");
            }

            if (valueType == DiscountValueType.FixedAmount && value <= 0m)
            {
                return McpProposalResult.Rejected("FixedAmount discount value must be greater than 0.");
            }
        }

        var startsAt = args.Has("startsAt") ? payload.StartsAt : existing?.StartsAt;
        var endsAt = args.Has("endsAt") ? payload.EndsAt : existing?.EndsAt;
        if ((args.Has("startsAt") || args.Has("endsAt")) && startsAt.HasValue && endsAt.HasValue && endsAt.Value <= startsAt.Value)
        {
            return McpProposalResult.Rejected("endsAt must be after startsAt.");
        }

        if (payload.Code != null && !await discountService.IsCodeAvailableAsync(payload.Code, payload.Id, ct))
        {
            return McpProposalResult.Rejected($"Discount code {McpProposalText.Quote(payload.Code)} is already in use.");
        }

        var name = existing?.Name ?? payload.Name;
        var valueDesc = category == DiscountCategory.FreeShipping
            ? "Free Shipping"
            : valueType == DiscountValueType.Percentage
                ? $"{value:0.####}% off"
                : valueType == DiscountValueType.Free
                    ? "Free"
                    : $"{value:0.00} off";

        IReadOnlyList<string> targetIds = existing != null ? [$"discount:{existing.Id:D}"] : [];
        var payloadJson = McpProposalJson.Serialize(existing != null ? args.ToChangePayload() : args.ToCreatePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = existing != null ? $"Update Discount: {McpProposalText.Quote(name)}" : $"Create Discount: {McpProposalText.Quote(name)}",
                Summary = existing != null
                    ? $"Update {existing.Method} discount {McpProposalText.Quote(name)}."
                    : $"Create {payload.Method} discount {McpProposalText.Quote(name)} ({valueDesc}).",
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
        if (!McpProposalArguments<DiscountPayload>.TryRead(payload, out var args, out _))
        {
            return null;
        }

        if (!args.Value.Id.HasValue)
        {
            return McpProposalState.ForNew(
                $"Discount: {args.Value.Name}",
                [
                    new McpProposalChangeItem
                    {
                        Entity = $"Discount: {args.Value.Name}",
                        Field = "Status",
                        NewValue = ScheduledStatus(args.Value.StartsAt, args.Value.EndsAt).ToString(),
                        Operation = "create",
                        Note = args.Value.StartsAt == null ? "The discount starts as soon as the proposal is applied." : null
                    }
                ]);
        }

        var existing = await discountService.GetByIdAsync(args.Value.Id.Value, ct);
        if (existing == null)
        {
            return null;
        }

        var effects = new List<McpProposalChangeItem>();
        if (args.Has("requirementType") && args.Value.RequirementType == DiscountRequirementType.None &&
            existing.RequirementValue.HasValue && !args.Has("requirementValue"))
        {
            effects.Add(new McpProposalChangeItem
            {
                Entity = $"Discount: {existing.Name}",
                Field = "RequirementValue",
                OldValue = existing.RequirementValue.Value.ToString("0.####", CultureInfo.InvariantCulture),
                Operation = "clear"
            });
        }

        if ((args.Has("startsAt") || args.Has("endsAt")) &&
            existing.Status is not (DiscountStatus.Disabled or DiscountStatus.Draft))
        {
            var status = ScheduledStatus(
                args.Value.StartsAt ?? existing.StartsAt,
                args.Has("endsAt") ? args.Value.EndsAt : existing.EndsAt);
            if (status != existing.Status)
            {
                effects.Add(new McpProposalChangeItem
                {
                    Entity = $"Discount: {existing.Name}",
                    Field = "Status",
                    OldValue = existing.Status.ToString(),
                    NewValue = status.ToString(),
                    Note = "The status follows the start and end date."
                });
            }
        }

        return McpProposalState.ForExisting(
            $"Discount: {existing.Name}",
            McpProposalJson.ToObject(ToPayload(existing)),
            effects);
    }

    /// <summary>
    /// The service leaves out what does not fit the kind of discount, so the reviewer would see a value that is never
    /// saved. Such a proposal is refused.
    /// </summary>
    private static string? CompleteNewDiscount(DiscountPayload payload, bool hasValueType)
    {
        if (payload.Method == DiscountMethod.Code && payload.Code == null)
        {
            return "code is required when method is 'Code'.";
        }

        if (payload.Method != DiscountMethod.Code && payload.Code != null)
        {
            return "An automatic discount has no code. Leave out code, or use method 'Code'.";
        }

        if (payload.RequirementType == DiscountRequirementType.None && payload.RequirementValue.HasValue)
        {
            return "requirementValue needs a requirementType other than None.";
        }

        if (payload.RequirementType != DiscountRequirementType.None && !payload.RequirementValue.HasValue)
        {
            return $"requirementValue is required when requirementType is '{payload.RequirementType}'.";
        }

        if (payload.Category != DiscountCategory.BuyXGetY && payload.BuyXGetYConfig != null)
        {
            return $"buyXGetYConfig does not apply to a {payload.Category} discount.";
        }

        if (payload.Category != DiscountCategory.FreeShipping && payload.FreeShippingConfig != null)
        {
            return $"freeShippingConfig does not apply to a {payload.Category} discount.";
        }

        if (payload.Category == DiscountCategory.BuyXGetY && payload.BuyXGetYConfig == null)
        {
            return "buyXGetYConfig is required for a BuyXGetY discount.";
        }

        if (payload.Category == DiscountCategory.FreeShipping)
        {
            if (payload.FreeShippingConfig == null)
            {
                return "freeShippingConfig is required for a FreeShipping discount.";
            }

            // The service stores this combination as Free
            if (payload.Value == 0m && (!hasValueType || payload.ValueType == DiscountValueType.FixedAmount))
            {
                payload.ValueType = DiscountValueType.Free;
            }

            if (payload.ValueType != DiscountValueType.Free && payload.Value <= 0m)
            {
                return "value must be greater than 0, or use valueType 'Free'.";
            }

            if (payload.ValueType == DiscountValueType.Percentage && payload.Value > 100m)
            {
                return "Percentage discount value must be greater than 0 and at most 100.";
            }
        }

        return !payload.StartsAt.HasValue && payload.EndsAt < DateTime.UtcNow
            ? "endsAt must be in the future when startsAt is left out."
            : null;
    }

    private static string? FindOutOfRange(DiscountPayload payload)
    {
        foreach (var (name, limit) in new[]
                 {
                     ("totalUsageLimit", payload.TotalUsageLimit),
                     ("perCustomerUsageLimit", payload.PerCustomerUsageLimit),
                     ("perOrderUsageLimit", payload.PerOrderUsageLimit)
                 })
        {
            if (limit <= 0)
            {
                return $"{name} must be greater than 0. Leave it out for no limit.";
            }
        }

        return payload.Value < 0m ? "value cannot be negative."
            : payload.RequirementValue < 0m ? "requirementValue cannot be negative."
            : payload.FreeShippingConfig?.ExcludeRatesOverValue < 0m ? "freeShippingConfig.excludeRatesOverValue cannot be negative."
            : null;
    }

    private static DiscountStatus ScheduledStatus(DateTime? startsAt, DateTime? endsAt)
    {
        var now = DateTime.UtcNow;
        return startsAt > now ? DiscountStatus.Scheduled : endsAt < now ? DiscountStatus.Expired : DiscountStatus.Active;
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
            return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(snapshotObj));
        }

        var code = payload.TryGetProperty("code", out var cEl) ? cEl.GetString() : null;
        var codeAvailable = string.IsNullOrWhiteSpace(code) || await discountService.IsCodeAvailableAsync(code, null, ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new { code, codeAvailable }));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        using var payloadDoc = JsonDocument.Parse(proposal.PayloadJson ?? "{}");
        if (!McpProposalArguments<DiscountPayload>.TryRead(payloadDoc.RootElement, out var args, out var error))
        {
            return McpProposalResult.NotApplied(error);
        }

        var payload = args.Value;
        if (payload.Id.HasValue)
        {
            var existing = await discountService.GetByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.NotApplied($"Discount '{payload.Id}' was not found.");
            }

            // A property that is not in the payload is null here, which the service leaves alone.
            var changes = payloadDoc.RootElement.Deserialize<UpdateDiscountParameters>(McpProposalJson.Options)!;
            changes.Description = args.IsNull("description") ? string.Empty : changes.Description;
            changes.ClearEndsAt = args.IsNull("endsAt");
            changes.ClearTotalUsageLimit = args.IsNull("totalUsageLimit");
            changes.ClearPerCustomerUsageLimit = args.IsNull("perCustomerUsageLimit");
            changes.ClearPerOrderUsageLimit = args.IsNull("perOrderUsageLimit");
            changes.BuyXGetYConfig = args.Has("buyXGetYConfig")
                ? McpProposalJson.Overlay(ToPayload(existing).BuyXGetYConfig ?? new(), args.Sent("buyXGetYConfig"))
                : null;
            changes.FreeShippingConfig = args.Has("freeShippingConfig")
                ? McpProposalJson.Overlay(ToPayload(existing).FreeShippingConfig ?? new(), args.Sent("freeShippingConfig"))
                : null;

            // The whole discount: the settings that were not sent were read before this save, and are saved with it
            var checkedValues = context.CheckedState?.Current ?? McpProposalJson.ToObject(ToPayload(existing));
            changes.CheckBeforeSave = now => McpProposalSaveGuard.FindChange(checkedValues, McpProposalJson.ToObject(ToPayload(now)));

            var upd = await discountService.UpdateAsync(payload.Id.Value, changes, ct);
            return upd.Success && upd.ResultObject != null
                ? McpProposalResult.Applied(ToOutput(upd.ResultObject))
                : McpProposalResult.NotApplied(upd, "Failed to update discount.");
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

        return create.Success && create.ResultObject != null
            ? McpProposalResult.Applied(ToOutput(create.ResultObject))
            : McpProposalResult.NotApplied(create, "Failed to create discount.");
    }

    private static readonly string[] CannotBeCleared =
    [
        "name", "code", "startsAt", "targetRules", "buyXGetYConfig", "freeShippingConfig"
    ];

    private static object ToOutput(Discount discount) => new
    {
        id = discount.Id,
        name = discount.Name,
        code = discount.Code,
        status = discount.Status.ToString()
    };

    private static DiscountPayload ToPayload(Discount discount) => new()
    {
        Id = discount.Id,
        Name = discount.Name,
        Description = discount.Description,
        Category = discount.Category,
        Method = discount.Method,
        Code = discount.Code,
        ValueType = discount.ValueType,
        Value = discount.Value,
        StartsAt = discount.StartsAt,
        EndsAt = discount.EndsAt,
        TotalUsageLimit = discount.TotalUsageLimit,
        PerCustomerUsageLimit = discount.PerCustomerUsageLimit,
        PerOrderUsageLimit = discount.PerOrderUsageLimit,
        RequirementType = discount.RequirementType,
        RequirementValue = discount.RequirementValue,
        CanCombineWithProductDiscounts = discount.CanCombineWithProductDiscounts,
        CanCombineWithOrderDiscounts = discount.CanCombineWithOrderDiscounts,
        CanCombineWithShippingDiscounts = discount.CanCombineWithShippingDiscounts,
        ApplyAfterTax = discount.ApplyAfterTax,
        Priority = discount.Priority,
        TargetRules = discount.TargetRules.Select(r => new CreateDiscountTargetRuleParameters
        {
            TargetType = r.TargetType,
            TargetIds = r.GetTargetIdsList(),
            IsExclusion = r.IsExclusion
        }).ToList(),
        BuyXGetYConfig = discount.BuyXGetYConfig is not { } buyX ? null : new CreateBuyXGetYParameters
        {
            BuyTriggerType = buyX.BuyTriggerType,
            BuyTriggerValue = buyX.BuyTriggerValue,
            BuyTargetType = buyX.BuyTargetType,
            BuyTargetIds = buyX.GetBuyTargetIdsList(),
            GetQuantity = buyX.GetQuantity,
            GetTargetType = buyX.GetTargetType,
            GetTargetIds = buyX.GetGetTargetIdsList(),
            GetValueType = buyX.GetValueType,
            GetValue = buyX.GetValue,
            SelectionMethod = buyX.SelectionMethod
        },
        FreeShippingConfig = discount.FreeShippingConfig is not { } shipping ? null : new CreateFreeShippingParameters
        {
            CountryScope = shipping.CountryScope,
            CountryCodes = shipping.GetCountryCodesList(),
            ExcludeRatesOverAmount = shipping.ExcludeRatesOverAmount,
            ExcludeRatesOverValue = shipping.ExcludeRatesOverValue,
            AllowedShippingOptionIds = shipping.GetAllowedShippingOptionIdsList()
        }
    };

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
