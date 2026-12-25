using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Locality.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Parameters;
using Merchello.Core.Warehouses.Dtos;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class WarehouseAndShippingSetupProposalHandler(
    IMerchelloStoreSettingsService storeSettingsService,
    ISupplierService supplierService,
    IWarehouseService warehouseService,
    IShippingOptionService shippingOptionService) : IMcpProposalHandler
{
    private const string SaveFailed = "Warehouse/shipping setup operation failed.";

    public McpActionKind ActionKind => McpActionKind.WarehouseAndShippingSetup;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool RequiresTypedConfirm => true;

    public bool RequiresGlobalResourceAuthorization(JsonElement payload, IStoreContext? storeContext)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        // Suppliers are global cross-store entities (matching WarehousesApiController.CanMutateGlobalSuppliersAsync).
        foreach (var prop in payload.EnumerateObject())
        {
            if (prop.Name.Equals("supplier", StringComparison.OrdinalIgnoreCase))
            {
                return prop.Value.ValueKind == JsonValueKind.Object;
            }
        }

        return false;
    }

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "APPLY SHIPPING";

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<WarehouseShippingPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        var regions = payload.ServiceRegions ?? [];
        var options = payload.ShippingOptions ?? [];
        if (payload.Supplier == null && payload.Warehouse == null && regions.Count == 0 && options.Count == 0)
        {
            return McpProposalResult.Rejected("Provide at least one supplier, warehouse, serviceRegions, or shippingOptions configuration.");
        }

        var warehouses = await warehouseService.GetWarehouses(ct);
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var change = args.ToChangePayload("shippingOptions");
        args.CompleteNewRecords(change, "shippingOptions");
        var targetIds = new List<string>();

        if (payload.Supplier != null)
        {
            var supplierError = await PrepareSupplierAsync(payload.Supplier, change["supplier"]!.AsObject(), ct);
            if (supplierError != null)
            {
                return McpProposalResult.Rejected(supplierError);
            }
        }

        if (payload.Warehouse != null)
        {
            var warehouseError = PrepareWarehouse(payload, change["warehouse"]!.AsObject(), warehouses, runtime);
            if (warehouseError != null)
            {
                return McpProposalResult.Rejected(warehouseError);
            }

            if (payload.Warehouse.Id.HasValue)
            {
                targetIds.Add($"warehouse:{payload.Warehouse.Id:D}");
            }
        }

        // Decide now which warehouse gets the regions and options, so the reviewer sees it. No id means the new one.
        change.Remove("warehouseId");
        var targetId = payload.WarehouseId ?? payload.Warehouse?.Id ?? (payload.Warehouse == null ? warehouses.FirstOrDefault()?.Id : null);
        if (targetId.HasValue)
        {
            if (warehouses.All(w => w.Id != targetId.Value))
            {
                return McpProposalResult.Rejected($"Warehouse '{targetId}' was not found.");
            }

            change["warehouseId"] = targetId.Value.ToString("D");
        }
        else if (payload.Warehouse == null && (regions.Count > 0 || options.Any(o => !o.Id.HasValue && !o.WarehouseId.HasValue)))
        {
            return McpProposalResult.Rejected("A warehouse must exist or be created in this proposal to attach serviceRegions or shippingOptions.");
        }

        var regionError = await PrepareRegionsAsync(regions, change, targetId, args.Ignored, ct);
        if (regionError != null)
        {
            return McpProposalResult.Rejected(regionError);
        }

        for (var i = 0; i < options.Count; i++)
        {
            var optionError = await PrepareOptionAsync(options[i], change["shippingOptions"]![i]!.AsObject(), targetId, warehouses, ct);
            if (optionError != null)
            {
                return McpProposalResult.Rejected(optionError);
            }

            if (options[i].Id.HasValue)
            {
                targetIds.Add($"shippingOption:{options[i].Id:D}");
            }
        }

        var payloadJson = McpProposalJson.Serialize(change);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var count = (payload.Supplier != null ? 1 : 0) + (payload.Warehouse != null ? 1 : 0) + regions.Count +
            options.Sum(o => 1 + (o.Costs?.Count ?? 0) + (o.WeightTiers?.Count ?? 0) + (o.PostcodeRules?.Count ?? 0));
        var preview = new McpProposalPreview { Skipped = args.Ignored, AffectedCount = Math.Max(1, count) };

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Apply Warehouse & Shipping Setup ({count} record{(count == 1 ? "" : "s")})",
                Summary = $"Configure warehouse/shipping structure ({regions.Count} region(s), {options.Count} shipping option(s)).",
                PayloadJson = payloadJson,
                Preview = preview,
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = RequiresTypedConfirm,
                ConfirmationPhrase = BuildConfirmationPhrase(preview),
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<WarehouseShippingPayload>(McpProposalJson.Options)!;
        var warehouses = await warehouseService.GetWarehouses(ct);
        var labels = new Dictionary<string, string> { [string.Empty] = "WarehouseSetup" };
        var effects = new List<McpProposalChangeItem>();
        var current = new JsonObject { ["warehouseId"] = change.WarehouseId?.ToString("D") };

        if (change.Supplier != null)
        {
            var supplier = change.Supplier.Id.HasValue ? await supplierService.GetSupplierByIdAsync(change.Supplier.Id.Value, ct) : null;
            if (change.Supplier.Id.HasValue && supplier == null)
            {
                return null;
            }

            labels["supplier"] = $"Supplier: {supplier?.Name ?? change.Supplier.Name}";
            current["supplier"] = supplier == null ? null : McpProposalJson.ToObject(ToItem(supplier));
        }

        if (change.Warehouse != null)
        {
            var warehouse = warehouses.FirstOrDefault(w => w.Id == change.Warehouse.Id);
            if (change.Warehouse.Id.HasValue && warehouse == null)
            {
                return null;
            }

            var label = $"Warehouse: {warehouse?.Name ?? change.Warehouse.Name}";
            labels["warehouse"] = label;
            current["warehouse"] = warehouse == null ? null : McpProposalJson.ToObject(ToItem(warehouse));
            if (change.Supplier is { Id: null })
            {
                var oldSupplier = warehouse?.SupplierId is { } oldId ? await supplierService.GetSupplierByIdAsync(oldId, ct) : null;
                effects.Add(new McpProposalChangeItem
                {
                    Entity = label,
                    Field = "Supplier",
                    OldValue = oldSupplier?.Name ?? warehouse?.SupplierId?.ToString("D"),
                    NewValue = change.Supplier.Name,
                    Note = "The new supplier is linked to this warehouse."
                });
            }
        }

        var target = warehouses.FirstOrDefault(w => w.Id == change.WarehouseId);
        if (change.WarehouseId.HasValue && target == null)
        {
            return null;
        }

        var targetName = target?.Name ?? change.Warehouse?.Name;
        var regions = change.ServiceRegions ?? [];
        var detail = regions.Count > 0 && target != null ? await warehouseService.GetWarehouseDetailAsync(target.Id, ct) : null;
        var currentRegions = new JsonArray();
        for (var i = 0; i < regions.Count; i++)
        {
            labels[$"serviceRegions[{i}]"] = $"WarehouseServiceRegion: {targetName} [{McpProposalText.Destination(regions[i].CountryCode, regions[i].RegionCode)}]";
            var region = FindRegion(detail?.ServiceRegions, regions[i]);
            currentRegions.Add(region == null
                ? null
                : McpProposalJson.ToObject(new ServiceRegionItem
                {
                    CountryCode = region.CountryCode.ToUpperInvariant(),
                    RegionCode = region.RegionCode?.ToUpperInvariant(),
                    IsExcluded = region.IsExcluded
                }));
        }

        current["serviceRegions"] = currentRegions;

        var currentOptions = new JsonArray();
        var options = change.ShippingOptions ?? [];
        for (var i = 0; i < options.Count; i++)
        {
            var option = options[i].Id.HasValue ? await shippingOptionService.GetByIdAsync(options[i].Id!.Value, ct) : null;
            if (options[i].Id.HasValue && option == null)
            {
                return null;
            }

            var path = $"shippingOptions[{i}]";
            var name = option?.Name ?? options[i].Name;
            labels[path] = $"ShippingOption: {name}" + (option == null && !options[i].WarehouseId.HasValue ? $" ({targetName})" : string.Empty);
            for (var j = 0; j < (options[i].Costs?.Count ?? 0); j++)
            {
                var cost = options[i].Costs![j];
                labels[$"{path}.costs[{j}]"] = $"ShippingCost: {name} [{McpProposalText.Destination(cost.CountryCode, cost.RegionCode)}]";
            }

            for (var j = 0; j < (options[i].WeightTiers?.Count ?? 0); j++)
            {
                var tier = options[i].WeightTiers![j];
                labels[$"{path}.weightTiers[{j}]"] = $"ShippingWeightTier: {name} [{McpProposalText.Destination(tier.CountryCode, tier.RegionCode)}]";
            }

            for (var j = 0; j < (options[i].PostcodeRules?.Count ?? 0); j++)
            {
                labels[$"{path}.postcodeRules[{j}]"] = $"ShippingPostcodeRule: {name} [{options[i].PostcodeRules![j].CountryCode}]";
            }

            currentOptions.Add(option == null
                ? null
                : new JsonObject
                {
                    ["id"] = option.Id.ToString("D"),
                    ["warehouseId"] = option.WarehouseId.ToString("D"),
                    ["name"] = option.Name,
                    ["fixedCost"] = option.FixedCost,
                    ["daysFrom"] = option.DaysFrom,
                    ["daysTo"] = option.DaysTo,
                    ["isNextDay"] = option.IsNextDay,
                    ["isEnabled"] = option.IsEnabled
                });
        }

        current["shippingOptions"] = currentOptions;
        return new McpProposalState { Current = current, EntityLabels = labels, Effects = effects };
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var warehouses = await warehouseService.GetWarehouseListAsync(ct);
        var options = await shippingOptionService.GetAllAsync(ct);

        var canonical = JsonSerializer.Serialize(new
        {
            runtime.IsSimpleMode,
            Warehouses = warehouses.OrderBy(w => w.Id).Select(w => new { w.Id, w.Name, w.Code, w.ServiceRegionCount, w.ShippingOptionCount }).ToList(),
            Options = options.OrderBy(o => o.Id).Select(o => new { o.Id, o.Name, o.WarehouseId, o.FixedCost, o.IsEnabled }).ToList()
        });

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var payload = McpProposalJson.Read<WarehouseShippingPayload>(change);

        var progress = context.Progress;
        Guid? newSupplierId = null;
        if (payload.Supplier != null)
        {
            progress.AddStep(
                $"supplier {McpProposalText.Quote(payload.Supplier.Name ?? payload.Supplier.Id?.ToString("D"))}",
                SaveFailed,
                () => SaveSupplierAsync(payload.Supplier, change["supplier"]!.AsObject(), ct),
                saved => newSupplierId = payload.Supplier.Id.HasValue ? null : saved.Id);
        }

        var targetId = payload.WarehouseId;
        if (payload.Warehouse != null)
        {
            progress.AddStep(
                $"warehouse {McpProposalText.Quote(payload.Warehouse.Name ?? payload.Warehouse.Id?.ToString("D"))}",
                SaveFailed,
                () => SaveWarehouseAsync(payload.Warehouse, change["warehouse"]!.AsObject(), newSupplierId, ct),
                saved => targetId ??= saved.Id);
        }

        var regions = payload.ServiceRegions ?? [];
        var options = payload.ShippingOptions ?? [];
        if (!targetId.HasValue && payload.Warehouse == null &&
            (regions.Count > 0 || options.Any(o => !o.Id.HasValue && !o.WarehouseId.HasValue)))
        {
            return McpProposalResult.NotApplied("There is no warehouse for the service regions and shipping options of this proposal.");
        }

        var existingRegions = regions.Count > 0 && targetId.HasValue
            ? (await warehouseService.GetWarehouseDetailAsync(targetId.Value, ct))?.ServiceRegions
            : null;
        foreach (var region in regions)
        {
            var dto = new CreateServiceRegionDto
            {
                CountryCode = region.CountryCode,
                RegionCode = region.RegionCode,
                IsExcluded = region.IsExcluded
            };
            var existing = FindRegion(existingRegions, region);
            progress.AddStep(
                $"service region {McpProposalText.Destination(region.CountryCode, region.RegionCode)}",
                SaveFailed,
                () => existing == null
                    ? warehouseService.AddServiceRegionAsync(targetId!.Value, dto, ct)
                    : warehouseService.UpdateServiceRegionAsync(targetId!.Value, existing.Id, dto, ct));
        }

        var createdOptionIds = new List<Guid>();
        for (var i = 0; i < options.Count; i++)
        {
            var option = options[i];
            var optionChange = change["shippingOptions"]![i]!.AsObject();
            var optionId = option.Id ?? Guid.Empty;
            var name = $"shipping option {McpProposalText.Quote(option.Name ?? option.Id?.ToString("D"))}";
            progress.AddStep(
                name,
                SaveFailed,
                () => SaveOptionAsync(option, optionChange, targetId, ct),
                saved =>
                {
                    optionId = saved.Id;
                    if (!option.Id.HasValue)
                    {
                        createdOptionIds.Add(saved.Id);
                    }
                });
            AddRateSteps(progress, name, () => optionId, option, ct);
        }

        return await progress.RunStepsAsync() ?? McpProposalResult.Applied(new
        {
            applied = true,
            supplierId = newSupplierId ?? payload.Supplier?.Id,
            warehouseId = targetId,
            regionsSaved = regions.Count,
            shippingOptionIds = createdOptionIds
        });
    }

    private async Task<string?> PrepareSupplierAsync(SupplierItem supplier, JsonObject change, CancellationToken ct)
    {
        if (McpProposalJson.IsCleared(change, "name") || (!supplier.Id.HasValue && supplier.Name == null))
        {
            return "supplier.name is required.";
        }

        if (!supplier.Id.HasValue)
        {
            return null;
        }

        return await supplierService.GetSupplierByIdAsync(supplier.Id.Value, ct) == null
            ? $"Supplier '{supplier.Id}' was not found."
            : null;
    }

    private static string? PrepareWarehouse(
        WarehouseShippingPayload payload,
        JsonObject change,
        IReadOnlyList<Warehouse> warehouses,
        MerchelloStoreRuntimeSettings runtime)
    {
        var warehouse = payload.Warehouse!;
        var existing = warehouses.FirstOrDefault(w => w.Id == warehouse.Id);
        if (warehouse.Id.HasValue && existing == null)
        {
            return $"Warehouse '{warehouse.Id}' was not found.";
        }

        // Enforce Simple Mode single-warehouse invariant!
        if (existing == null && runtime.IsSimpleMode && warehouses.Count >= 1)
        {
            return "Store is in Simple Mode and already has a primary shipping location. Provide the existing warehouse.id to update it, or switch to Enterprise mode for multiple warehouses.";
        }

        if (McpProposalJson.IsCleared(change, "name") || (existing == null && warehouse.Name == null))
        {
            return existing == null ? "warehouse.name is required when creating a warehouse." : "warehouse.name cannot be cleared.";
        }

        if (payload.Supplier != null)
        {
            if (change.ContainsKey("supplierId") && (!payload.Supplier.Id.HasValue || warehouse.SupplierId != payload.Supplier.Id))
            {
                return "warehouse.supplierId and supplier name two different suppliers. Send only one of them.";
            }

            if (payload.Supplier.Id.HasValue)
            {
                change["supplierId"] = payload.Supplier.Id.Value.ToString("D");
            }
        }

        if (McpProposalJson.IsCleared(change, "address"))
        {
            return "warehouse.address cannot be cleared. Clear its fields instead.";
        }

        if (warehouse.Address == null)
        {
            if (existing == null)
            {
                change["address"] = new JsonObject { ["countryCode"] = runtime.Merchello.DefaultShippingCountry ?? "US" };
            }

            return null;
        }

        var address = change["address"]!.AsObject();
        foreach (var code in (string[])["countryCode", "regionCode"])
        {
            if (address[code] is JsonValue value)
            {
                address[code] = value.GetValue<string>().ToUpperInvariant();
            }
        }

        // The name of the country or region would be wrong with another code
        var current = existing?.Address;
        if (address.ContainsKey("countryCode") && !address.ContainsKey("country") && !string.IsNullOrEmpty(current?.Country) &&
            !string.Equals(address["countryCode"]?.GetValue<string>(), current.CountryCode, StringComparison.OrdinalIgnoreCase))
        {
            return "Send warehouse.address.country together with a new countryCode.";
        }

        if (address.ContainsKey("regionCode") && !address.ContainsKey("countyStateName") && !string.IsNullOrEmpty(current?.CountyState?.Name) &&
            !string.Equals(address["regionCode"]?.GetValue<string>(), current.CountyState.RegionCode, StringComparison.OrdinalIgnoreCase))
        {
            return "Send warehouse.address.countyStateName together with a new regionCode.";
        }

        return null;
    }

    private async Task<string?> PrepareRegionsAsync(
        List<ServiceRegionItem> regions,
        JsonObject change,
        Guid? warehouseId,
        List<string> skipped,
        CancellationToken ct)
    {
        if (regions.Count == 0)
        {
            return null;
        }

        var existing = warehouseId.HasValue ? (await warehouseService.GetWarehouseDetailAsync(warehouseId.Value, ct))?.ServiceRegions : null;
        var kept = new JsonArray();
        foreach (var region in regions)
        {
            region.CountryCode = region.CountryCode?.ToUpperInvariant() ?? string.Empty;
            region.RegionCode = region.CountryCode == "*" ? null : region.RegionCode?.ToUpperInvariant();
            if (region.CountryCode != "*" && (region.CountryCode.Length != 2 || !region.CountryCode.All(char.IsAsciiLetter)))
            {
                return $"Invalid serviceRegion countryCode {McpProposalText.Quote(region.CountryCode)}. Use a 2-letter ISO code or '*'.";
            }

            if (FindRegion(existing, region)?.IsExcluded == region.IsExcluded)
            {
                skipped.Add($"Service region {McpProposalText.Destination(region.CountryCode, region.RegionCode)} already exists.");
                continue;
            }

            kept.Add(McpProposalJson.ToObject(region));
        }

        change["serviceRegions"] = kept;
        return regions.GroupBy(r => (r.CountryCode, r.RegionCode)).Any(g => g.Count() > 1)
            ? "serviceRegions lists a destination more than once."
            : null;
    }

    private async Task<string?> PrepareOptionAsync(
        ShippingOptionItem option,
        JsonObject change,
        Guid? targetWarehouseId,
        IReadOnlyList<Warehouse> warehouses,
        CancellationToken ct)
    {
        var existing = option.Id.HasValue ? await shippingOptionService.GetByIdAsync(option.Id.Value, ct) : null;
        if (option.Id.HasValue && existing == null)
        {
            return $"Shipping option '{option.Id}' was not found.";
        }

        var cleared = new[] { "name", "warehouseId", "daysFrom", "daysTo", "isNextDay", "isEnabled" }
            .FirstOrDefault(name => McpProposalJson.IsCleared(change, name));
        if (existing == null)
        {
            if (option.Name == null)
            {
                return "Each shipping option must have a non-empty name.";
            }

            option.DaysFrom ??= 3;
            option.DaysTo ??= Math.Max(5, option.DaysFrom.Value);
            change["daysFrom"] = option.DaysFrom;
            change["daysTo"] = option.DaysTo;
            change["isNextDay"] = option.IsNextDay ?? false;
            change["isEnabled"] = option.IsEnabled ?? true;
            if (!option.WarehouseId.HasValue && targetWarehouseId.HasValue)
            {
                change["warehouseId"] = targetWarehouseId.Value.ToString("D");
            }
        }
        else if (cleared != null)
        {
            return $"shippingOptions.{cleared} cannot be cleared. Leave it out to keep its value.";
        }

        var name = option.Name ?? existing!.Name;
        if (option.WarehouseId.HasValue && warehouses.All(w => w.Id != option.WarehouseId.Value))
        {
            return $"Warehouse '{option.WarehouseId}' was not found.";
        }

        if (option.FixedCost < 0m)
        {
            return $"Shipping option {McpProposalText.Quote(name)} fixedCost cannot be negative.";
        }

        var daysFrom = option.DaysFrom ?? existing!.DaysFrom;
        var isFlatRate = string.IsNullOrWhiteSpace(existing?.ProviderKey) ||
            string.Equals(existing.ProviderKey, Constants.ShippingProviders.Aliases.FlatRate, StringComparison.OrdinalIgnoreCase);
        var firstDay = isFlatRate && !(option.IsNextDay ?? existing?.IsNextDay ?? false) ? 1 : 0;
        if (daysFrom < firstDay || (option.DaysTo ?? existing!.DaysTo) < daysFrom)
        {
            return $"Shipping option {McpProposalText.Quote(name)} needs daysFrom of {firstDay} or more and daysTo not before daysFrom.";
        }

        foreach (var cost in option.Costs ?? [])
        {
            cost.CountryCode = cost.CountryCode?.ToUpperInvariant() ?? string.Empty;
            cost.RegionCode = cost.RegionCode?.ToUpperInvariant();
            if (cost.Cost is null or < 0m)
            {
                return $"Shipping cost for {McpProposalText.Quote(name)} ({McpProposalText.Destination(cost.CountryCode, cost.RegionCode)}) must be 0 or more.";
            }

            if (existing?.Costs.Any(c =>
                    string.Equals(c.CountryCode, cost.CountryCode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(c.RegionCode ?? string.Empty, cost.RegionCode ?? string.Empty, StringComparison.OrdinalIgnoreCase)) == true)
            {
                return $"Shipping option {McpProposalText.Quote(name)} already has a cost for {McpProposalText.Destination(cost.CountryCode, cost.RegionCode)}. Existing costs are changed in the Backoffice.";
            }
        }

        foreach (var tier in option.WeightTiers ?? [])
        {
            tier.CountryCode = tier.CountryCode?.ToUpperInvariant() ?? string.Empty;
            tier.RegionCode = tier.RegionCode?.ToUpperInvariant();
            if (tier.MinWeightKg < 0m || tier.Surcharge < 0m)
            {
                return $"Weight tier for {McpProposalText.Quote(name)} cannot have negative weight or surcharge.";
            }

            if (tier.MaxWeightKg <= tier.MinWeightKg)
            {
                return $"Weight tier for {McpProposalText.Quote(name)} needs a maxWeightKg above its minWeightKg.";
            }
        }

        foreach (var rule in option.PostcodeRules ?? [])
        {
            rule.CountryCode = rule.CountryCode?.ToUpperInvariant() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rule.Pattern) || string.IsNullOrWhiteSpace(rule.MatchType) || string.IsNullOrWhiteSpace(rule.Action))
            {
                return $"Postcode rule for {McpProposalText.Quote(name)} requires countryCode, pattern, matchType, and action.";
            }

            if (FindRuleProblem(rule) is { } problem)
            {
                return $"Postcode rule {McpProposalText.Quote(rule.Pattern)} for {McpProposalText.Quote(name)}: {problem}";
            }
        }

        if (FindClash(option, existing) is { } clash)
        {
            return $"Shipping option {McpProposalText.Quote(name)} {clash}";
        }

        // These lists are added to the option, so every item is a complete new record
        var complete = McpProposalJson.ToObject(option);
        foreach (var list in (string[])["costs", "weightTiers", "postcodeRules"])
        {
            change.Remove(list);
            if (complete[list] is JsonArray { Count: > 0 } items)
            {
                change[list] = items.DeepClone();
            }
        }

        return null;
    }

    private static string? FindRuleProblem(PostcodeRuleItem rule)
    {
        if (!Enum.TryParse<PostcodeMatchType>(rule.MatchType, ignoreCase: true, out var matchType) || !Enum.IsDefined(matchType))
        {
            return $"matchType must be one of: {string.Join(", ", Enum.GetNames<PostcodeMatchType>())}.";
        }

        if (!Enum.TryParse<PostcodeRuleAction>(rule.Action, ignoreCase: true, out var action) || !Enum.IsDefined(action))
        {
            return $"action must be one of: {string.Join(", ", Enum.GetNames<PostcodeRuleAction>())}.";
        }

        rule.MatchType = matchType.ToString();
        rule.Action = action.ToString();
        if (!PostcodeMatcher.TryValidatePattern(matchType, rule.Pattern, out var patternError))
        {
            return patternError ?? "pattern is not valid.";
        }

        if (rule.Surcharge < 0m)
        {
            return "surcharge cannot be negative.";
        }

        return action == PostcodeRuleAction.Block && rule.Surcharge != 0m
            ? "a rule that blocks delivery has no surcharge. Leave the surcharge out."
            : null;
    }

    /// <summary>
    /// The service refuses an item that clashes with one the option has already, or with an earlier one of the same list.
    /// </summary>
    private static string? FindClash(ShippingOptionItem option, ShippingOptionDetailDto? existing)
    {
        if ((option.Costs ?? []).GroupBy(c => (c.CountryCode, c.RegionCode ?? string.Empty)).Any(g => g.Count() > 1))
        {
            return "has more than one cost for the same destination.";
        }

        var tiers = (existing?.WeightTiers ?? [])
            .Select(t => (Place: GetPlace(t.CountryCode, t.RegionCode), t.MinWeightKg, t.MaxWeightKg))
            .ToList();
        foreach (var tier in option.WeightTiers ?? [])
        {
            var place = GetPlace(tier.CountryCode, tier.RegionCode);
            if (tiers.Any(t => t.Place == place &&
                               tier.MinWeightKg < (t.MaxWeightKg ?? decimal.MaxValue) &&
                               t.MinWeightKg < (tier.MaxWeightKg ?? decimal.MaxValue)))
            {
                return $"has weight tiers that overlap for {McpProposalText.Destination(tier.CountryCode, tier.RegionCode)}.";
            }

            tiers.Add((place, tier.MinWeightKg, tier.MaxWeightKg));
        }

        var rules = (existing?.PostcodeRules ?? [])
            .Select(r => GetRuleKey(r.CountryCode, r.MatchType, r.Pattern))
            .ToHashSet();
        var repeated = (option.PostcodeRules ?? []).FirstOrDefault(r => !rules.Add(GetRuleKey(r.CountryCode, r.MatchType, r.Pattern)));
        return repeated != null
            ? $"has the postcode rule {McpProposalText.Quote(repeated.Pattern)} more than once."
            : null;
    }

    private static string GetPlace(string? countryCode, string? regionCode) =>
        $"{countryCode?.Trim()}|{regionCode?.Trim()}".ToUpperInvariant();

    private static string GetRuleKey(string? countryCode, string matchType, string pattern) =>
        Enum.TryParse<PostcodeMatchType>(matchType, ignoreCase: true, out var type)
            ? $"{GetPlace(countryCode, null)}|{type}|{PostcodeMatcher.NormalizePatternForComparison(type, pattern).ToUpperInvariant()}"
            : $"{GetPlace(countryCode, null)}|{matchType}|{pattern}";

    private async Task<CrudResult<Supplier>> SaveSupplierAsync(SupplierItem supplier, JsonObject change, CancellationToken ct)
    {
        if (!supplier.Id.HasValue)
        {
            return await supplierService.CreateSupplierAsync(new CreateSupplierParameters
            {
                Name = supplier.Name!,
                Code = supplier.Code,
                ContactName = supplier.ContactName,
                ContactEmail = supplier.ContactEmail,
                ContactPhone = supplier.ContactPhone
            }, ct);
        }

        return await supplierService.UpdateSupplierAsync(new UpdateSupplierParameters
        {
            SupplierId = supplier.Id.Value,
            Name = supplier.Name,
            Code = EmptyWhenCleared(change, "code", supplier.Code),
            ContactName = EmptyWhenCleared(change, "contactName", supplier.ContactName),
            ContactEmail = EmptyWhenCleared(change, "contactEmail", supplier.ContactEmail),
            ContactPhone = EmptyWhenCleared(change, "contactPhone", supplier.ContactPhone)
        }, ct);
    }

    private async Task<CrudResult<Warehouse>> SaveWarehouseAsync(
        WarehouseItem warehouse,
        JsonObject change,
        Guid? newSupplierId,
        CancellationToken ct)
    {
        var warehouses = await warehouseService.GetWarehouses(ct);
        if (!warehouse.Id.HasValue)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (runtime.IsSimpleMode && warehouses.Count >= 1)
            {
                var refused = new CrudResult<Warehouse>();
                refused.AddErrorMessage("Cannot create a second warehouse while store is in Simple Mode.");
                return refused;
            }

            return await warehouseService.CreateWarehouse(new CreateWarehouseParameters
            {
                Name = warehouse.Name!,
                Code = warehouse.Code,
                SupplierId = newSupplierId ?? warehouse.SupplierId,
                Address = ToAddress(new Address(), warehouse.Address ?? new AddressItem())
            }, ct);
        }

        // The address is saved as a whole, so everything the payload does not name goes back unchanged
        var current = warehouses.FirstOrDefault(w => w.Id == warehouse.Id.Value)?.Address ?? new Address();
        return await warehouseService.UpdateWarehouse(new UpdateWarehouseParameters
        {
            WarehouseId = warehouse.Id.Value,
            Name = warehouse.Name,
            Code = EmptyWhenCleared(change, "code", warehouse.Code),
            SupplierId = newSupplierId ?? warehouse.SupplierId,
            ShouldClearSupplierId = newSupplierId == null && McpProposalJson.IsCleared(change, "supplierId"),
            Address = change["address"] is JsonObject address
                ? ToAddress(current, McpProposalJson.Overlay(ToItem(current), address))
                : null
        }, ct);
    }

    private async Task<CrudResult<ShippingOption>> SaveOptionAsync(
        ShippingOptionItem option,
        JsonObject change,
        Guid? targetWarehouseId,
        CancellationToken ct)
    {
        if (!option.Id.HasValue)
        {
            return await shippingOptionService.CreateAsync(new CreateShippingOptionDto
            {
                Name = option.Name!,
                WarehouseId = option.WarehouseId ?? targetWarehouseId!.Value,
                ProviderKey = "flat-rate",
                IsEnabled = option.IsEnabled ?? true,
                FixedCost = option.FixedCost,
                DaysFrom = option.DaysFrom ?? 3,
                DaysTo = option.DaysTo ?? 5,
                IsNextDay = option.IsNextDay ?? false
            }, ct);
        }

        var existing = await shippingOptionService.GetByIdAsync(option.Id.Value, ct);
        if (existing == null)
        {
            var missing = new CrudResult<ShippingOption>();
            missing.AddErrorMessage($"Shipping option '{option.Id}' was not found.");
            return missing;
        }

        // The service replaces the whole option, so everything the payload does not name goes back unchanged.
        // Excluded regions stay as they are when they are left out.
        return await shippingOptionService.UpdateAsync(existing.Id, new CreateShippingOptionDto
        {
            Name = option.Name ?? existing.Name ?? string.Empty,
            WarehouseId = option.WarehouseId ?? existing.WarehouseId,
            ProviderKey = existing.ProviderKey,
            ServiceType = existing.ServiceType,
            ProviderSettings = existing.ProviderSettings,
            IsEnabled = option.IsEnabled ?? existing.IsEnabled,
            FixedCost = change.ContainsKey("fixedCost") ? option.FixedCost : existing.FixedCost,
            DaysFrom = option.DaysFrom ?? existing.DaysFrom,
            DaysTo = option.DaysTo ?? existing.DaysTo,
            IsNextDay = option.IsNextDay ?? existing.IsNextDay,
            NextDayCutOffTime = existing.NextDayCutOffTime,
            AllowsDeliveryDateSelection = existing.AllowsDeliveryDateSelection,
            MinDeliveryDays = existing.MinDeliveryDays,
            MaxDeliveryDays = existing.MaxDeliveryDays,
            AllowedDaysOfWeek = existing.AllowedDaysOfWeek,
            IsDeliveryDateGuaranteed = existing.IsDeliveryDateGuaranteed
        }, ct);
    }

    /// <summary>
    /// Adds the costs, weight tiers and postcode rules. Returns the first failure.
    /// </summary>
    private void AddRateSteps(
        McpProposalProgress progress,
        string optionName,
        Func<Guid> optionId,
        ShippingOptionItem option,
        CancellationToken ct)
    {
        foreach (var cost in option.Costs ?? [])
        {
            progress.AddStep(
                $"{McpProposalText.Destination(cost.CountryCode, cost.RegionCode)} cost of {optionName}",
                "Failed to add shipping cost.",
                () => shippingOptionService.AddCostAsync(optionId(), new CreateShippingCostDto
                {
                    CountryCode = cost.CountryCode,
                    RegionCode = cost.RegionCode,
                    Cost = cost.Cost ?? 0m
                }, ct));
        }

        foreach (var tier in option.WeightTiers ?? [])
        {
            progress.AddStep(
                $"{McpProposalText.Destination(tier.CountryCode, tier.RegionCode)} weight tier of {optionName}",
                "Failed to add weight tier.",
                () => shippingOptionService.AddWeightTierAsync(optionId(), new CreateShippingWeightTierDto
                {
                    CountryCode = tier.CountryCode,
                    RegionCode = tier.RegionCode,
                    MinWeightKg = tier.MinWeightKg,
                    MaxWeightKg = tier.MaxWeightKg,
                    Surcharge = tier.Surcharge
                }, ct));
        }

        foreach (var rule in option.PostcodeRules ?? [])
        {
            progress.AddStep(
                $"postcode rule {McpProposalText.Destination(rule.CountryCode, null)} {McpProposalText.Quote(rule.Pattern, 20)} of {optionName}",
                "Failed to add postcode rule.",
                () => shippingOptionService.AddPostcodeRuleAsync(optionId(), new CreateShippingPostcodeRuleDto
                {
                    CountryCode = rule.CountryCode,
                    Pattern = rule.Pattern,
                    MatchType = rule.MatchType,
                    Action = rule.Action,
                    Surcharge = rule.Surcharge,
                    Description = rule.Description
                }, ct));
        }
    }

    // The services keep the current text for null, and store empty text as given
    private static string? EmptyWhenCleared(JsonObject change, string name, string? value) =>
        McpProposalJson.IsCleared(change, name) ? string.Empty : value;

    private static ServiceRegionDto? FindRegion(IEnumerable<ServiceRegionDto>? regions, ServiceRegionItem item) =>
        regions?.FirstOrDefault(r =>
            string.Equals(r.CountryCode, item.CountryCode, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.RegionCode ?? string.Empty, item.RegionCode ?? string.Empty, StringComparison.OrdinalIgnoreCase));

    private static SupplierItem ToItem(Supplier supplier) => new()
    {
        Id = supplier.Id,
        Name = supplier.Name,
        Code = supplier.Code,
        ContactName = supplier.ContactName,
        ContactEmail = supplier.ContactEmail,
        ContactPhone = supplier.ContactPhone
    };

    private static WarehouseItem ToItem(Warehouse warehouse) => new()
    {
        Id = warehouse.Id,
        Name = warehouse.Name,
        Code = warehouse.Code,
        SupplierId = warehouse.SupplierId,
        Address = ToItem(warehouse.Address)
    };

    private static AddressItem ToItem(Address address) => new()
    {
        Company = address.Company,
        AddressOne = address.AddressOne,
        AddressTwo = address.AddressTwo,
        TownCity = address.TownCity,
        RegionCode = address.CountyState?.RegionCode,
        CountyStateName = address.CountyState?.Name,
        PostalCode = address.PostalCode,
        Country = address.Country,
        CountryCode = address.CountryCode,
        Email = address.Email,
        Phone = address.Phone
    };

    private static Address ToAddress(Address current, AddressItem item) => new()
    {
        Name = current.Name,
        Company = item.Company,
        AddressOne = item.AddressOne,
        AddressTwo = item.AddressTwo,
        TownCity = item.TownCity,
        CountyState = new CountyState { RegionCode = item.RegionCode, Name = item.CountyStateName },
        PostalCode = item.PostalCode,
        Country = item.Country,
        CountryCode = item.CountryCode,
        Email = item.Email,
        Phone = item.Phone
    };

    private sealed class WarehouseShippingPayload
    {
        public Guid? WarehouseId { get; set; }
        public SupplierItem? Supplier { get; set; }
        public WarehouseItem? Warehouse { get; set; }
        public List<ServiceRegionItem>? ServiceRegions { get; set; }
        public List<ShippingOptionItem>? ShippingOptions { get; set; }
    }

    private sealed class SupplierItem
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Code { get; set; }
        public string? ContactName { get; set; }
        public string? ContactEmail { get; set; }
        public string? ContactPhone { get; set; }
    }

    private sealed class WarehouseItem
    {
        public Guid? Id { get; set; }
        public string? Name { get; set; }
        public string? Code { get; set; }
        public Guid? SupplierId { get; set; }
        public AddressItem? Address { get; set; }
    }

    private sealed class AddressItem
    {
        public string? Company { get; set; }
        public string? AddressOne { get; set; }
        public string? AddressTwo { get; set; }
        public string? TownCity { get; set; }
        public string? RegionCode { get; set; }
        public string? CountyStateName { get; set; }
        public string? PostalCode { get; set; }
        public string? Country { get; set; }
        public string? CountryCode { get; set; }
        public string? Email { get; set; }
        public string? Phone { get; set; }
    }

    private sealed class ServiceRegionItem
    {
        public string CountryCode { get; set; } = string.Empty;
        public string? RegionCode { get; set; }
        public bool IsExcluded { get; set; }
    }

    private sealed class ShippingOptionItem
    {
        public Guid? Id { get; set; }
        public Guid? WarehouseId { get; set; }
        public string? Name { get; set; }
        public decimal? FixedCost { get; set; }
        public int? DaysFrom { get; set; }
        public int? DaysTo { get; set; }
        public bool? IsNextDay { get; set; }
        public bool? IsEnabled { get; set; }
        public List<ShippingCostItem>? Costs { get; set; }
        public List<WeightTierItem>? WeightTiers { get; set; }
        public List<PostcodeRuleItem>? PostcodeRules { get; set; }
    }

    private sealed class ShippingCostItem
    {
        public string CountryCode { get; set; } = string.Empty;
        public string? RegionCode { get; set; }
        public decimal? Cost { get; set; }
    }

    private sealed class WeightTierItem
    {
        public string CountryCode { get; set; } = string.Empty;
        public string? RegionCode { get; set; }
        public decimal MinWeightKg { get; set; }
        public decimal? MaxWeightKg { get; set; }
        public decimal Surcharge { get; set; }
    }

    private sealed class PostcodeRuleItem
    {
        public string CountryCode { get; set; } = string.Empty;
        public string Pattern { get; set; } = string.Empty;
        public string MatchType { get; set; } = "Prefix";
        public string Action { get; set; } = "Surcharge";
        public decimal Surcharge { get; set; }
        public string? Description { get; set; }
    }
}
