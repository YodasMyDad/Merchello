using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Locality.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Parameters;
using Merchello.Core.Warehouses.Dtos;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class WarehouseAndShippingSetupProposalHandler(
    IMerchelloStoreSettingsService storeSettingsService,
    ISupplierService supplierService,
    IWarehouseService warehouseService,
    IShippingOptionService shippingOptionService) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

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
        var result = new CrudResult<McpStagedProposalData>();
        WarehouseShippingPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<WarehouseShippingPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid warehouse/shipping setup arguments: {ex.Message}");
            return result;
        }

        if (payload == null)
        {
            result.AddErrorMessage("Warehouse and shipping setup arguments are required.");
            return result;
        }

        if (payload.Supplier == null &&
            payload.Warehouse == null &&
            payload.ServiceRegions.Count == 0 &&
            payload.ShippingOptions.Count == 0)
        {
            result.AddErrorMessage("Provide at least one supplier, warehouse, serviceRegions, or shippingOptions configuration.");
            return result;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var existingWarehouses = await warehouseService.GetWarehouses(ct);
        var changes = new List<McpProposalChangeItem>();
        var targetIds = new List<string>();

        if (payload.Supplier != null)
        {
            if (string.IsNullOrWhiteSpace(payload.Supplier.Name))
            {
                result.AddErrorMessage("supplier.name is required.");
                return result;
            }

            payload.Supplier.Name = payload.Supplier.Name.Trim();
            changes.Add(new McpProposalChangeItem
            {
                Entity = "Supplier",
                Field = payload.Supplier.Name,
                Operation = payload.Supplier.Id.HasValue ? "update" : "create",
                NewValue = payload.Supplier.Code != null ? $"{payload.Supplier.Name} ({payload.Supplier.Code})" : payload.Supplier.Name
            });
        }

        if (payload.Warehouse != null)
        {
            if (!payload.Warehouse.Id.HasValue)
            {
                // Enforce Simple Mode single-warehouse invariant!
                if (runtime.IsSimpleMode && existingWarehouses.Count >= 1)
                {
                    result.AddErrorMessage(
                        "Store is in Simple Mode and already has a primary shipping location. Provide the existing warehouse.id to update it, or switch to Enterprise mode for multiple warehouses.");
                    return result;
                }

                if (string.IsNullOrWhiteSpace(payload.Warehouse.Name))
                {
                    result.AddErrorMessage("warehouse.name is required when creating a warehouse.");
                    return result;
                }
            }
            else
            {
                var existing = existingWarehouses.FirstOrDefault(w => w.Id == payload.Warehouse.Id.Value);
                if (existing == null)
                {
                    result.AddErrorMessage($"Warehouse '{payload.Warehouse.Id}' was not found.");
                    return result;
                }

                targetIds.Add($"warehouse:{existing.Id:D}");
            }

            changes.Add(new McpProposalChangeItem
            {
                Entity = "Warehouse",
                Field = payload.Warehouse.Name ?? payload.Warehouse.Id?.ToString("D") ?? "Warehouse",
                Operation = payload.Warehouse.Id.HasValue ? "update" : "create",
                NewValue = $"{payload.Warehouse.Name ?? "(unchanged)"} [{payload.Warehouse.Code ?? "auto"}]"
            });
        }

        // Validate target warehouse for service regions / shipping options
        var fallbackWarehouseId = payload.WarehouseId ?? payload.Warehouse?.Id ?? existingWarehouses.FirstOrDefault()?.Id;
        if ((payload.ServiceRegions.Count > 0 || payload.ShippingOptions.Any(o => !o.WarehouseId.HasValue)) &&
            payload.Warehouse == null &&
            !fallbackWarehouseId.HasValue)
        {
            result.AddErrorMessage("A warehouse must exist or be created in this proposal to attach serviceRegions or shippingOptions.");
            return result;
        }

        foreach (var sr in payload.ServiceRegions)
        {
            sr.CountryCode = (sr.CountryCode ?? string.Empty).Trim().ToUpperInvariant();
            sr.RegionCode = string.IsNullOrWhiteSpace(sr.RegionCode) ? null : sr.RegionCode.Trim().ToUpperInvariant();
            if (sr.CountryCode != "*" && (sr.CountryCode.Length != 2 || !sr.CountryCode.All(char.IsAsciiLetter)))
            {
                result.AddErrorMessage($"Invalid serviceRegion countryCode '{sr.CountryCode}'. Use a 2-letter ISO code or '*'.");
                return result;
            }

            var label = string.IsNullOrWhiteSpace(sr.RegionCode) ? sr.CountryCode : $"{sr.CountryCode}-{sr.RegionCode}";
            changes.Add(new McpProposalChangeItem
            {
                Entity = "WarehouseServiceRegion",
                Field = label,
                Operation = "add",
                NewValue = sr.IsExcluded ? "Excluded" : "Included"
            });
        }

        foreach (var opt in payload.ShippingOptions)
        {
            if (string.IsNullOrWhiteSpace(opt.Name))
            {
                result.AddErrorMessage("Each shipping option must have a non-empty name.");
                return result;
            }

            opt.Name = opt.Name.Trim();
            if (opt.FixedCost.HasValue && opt.FixedCost.Value < 0m)
            {
                result.AddErrorMessage($"Shipping option '{opt.Name}' fixedCost cannot be negative.");
                return result;
            }

            foreach (var cost in opt.Costs)
            {
                cost.CountryCode = (cost.CountryCode ?? string.Empty).Trim().ToUpperInvariant();
                cost.RegionCode = string.IsNullOrWhiteSpace(cost.RegionCode) ? null : cost.RegionCode.Trim().ToUpperInvariant();
                if (cost.Cost < 0m)
                {
                    result.AddErrorMessage($"Shipping cost for '{opt.Name}' ({cost.CountryCode}) cannot be negative.");
                    return result;
                }
            }

            foreach (var tier in opt.WeightTiers)
            {
                tier.CountryCode = (tier.CountryCode ?? string.Empty).Trim().ToUpperInvariant();
                tier.RegionCode = string.IsNullOrWhiteSpace(tier.RegionCode) ? null : tier.RegionCode.Trim().ToUpperInvariant();
                if (tier.MinWeightKg < 0m || tier.Surcharge < 0m)
                {
                    result.AddErrorMessage($"Weight tier for '{opt.Name}' cannot have negative weight or surcharge.");
                    return result;
                }
            }

            foreach (var rule in opt.PostcodeRules)
            {
                rule.CountryCode = (rule.CountryCode ?? string.Empty).Trim().ToUpperInvariant();
                if (string.IsNullOrWhiteSpace(rule.Pattern) || string.IsNullOrWhiteSpace(rule.MatchType) || string.IsNullOrWhiteSpace(rule.Action))
                {
                    result.AddErrorMessage($"Postcode rule for '{opt.Name}' requires countryCode, pattern, matchType, and action.");
                    return result;
                }
            }

            if (opt.Id.HasValue)
            {
                targetIds.Add($"shippingOption:{opt.Id.Value:D}");
            }

            changes.Add(new McpProposalChangeItem
            {
                Entity = "ShippingOption",
                Field = opt.Name,
                Operation = opt.Id.HasValue ? "update" : "create",
                NewValue = $"Cost: {opt.FixedCost?.ToString("0.00") ?? "regional"}, {opt.DaysFrom}-{opt.DaysTo}d, {opt.Costs.Count} regional cost(s), {opt.WeightTiers.Count} weight tier(s), {opt.PostcodeRules.Count} postcode rule(s)"
            });
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            AffectedCount = Math.Max(1, changes.Count)
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Apply Warehouse & Shipping Setup ({changes.Count} change{(changes.Count == 1 ? "" : "s")})",
            Summary = $"Configure warehouse/shipping structure ({payload.ServiceRegions.Count} region(s), {payload.ShippingOptions.Count} shipping option(s)).",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = targetIds,
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = RequiresTypedConfirm,
            ConfirmationPhrase = BuildConfirmationPhrase(preview),
            RequiredPermissions = RequiredPermissions
        };

        return result;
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
        }, JsonOptions);

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<WarehouseShippingPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid warehouse/shipping setup payload.");
            return result;
        }

        Guid? supplierId = payload.Warehouse?.SupplierId;
        if (payload.Supplier != null)
        {
            if (payload.Supplier.Id.HasValue)
            {
                var uSup = await supplierService.UpdateSupplierAsync(new UpdateSupplierParameters
                {
                    SupplierId = payload.Supplier.Id.Value,
                    Name = payload.Supplier.Name,
                    Code = payload.Supplier.Code,
                    ContactName = payload.Supplier.ContactName,
                    ContactEmail = payload.Supplier.ContactEmail,
                    ContactPhone = payload.Supplier.ContactPhone
                }, ct);
                if (!uSup.Success || uSup.ResultObject == null)
                {
                    CopyErrors(uSup, result);
                    return result;
                }

                supplierId = uSup.ResultObject.Id;
            }
            else
            {
                var cSup = await supplierService.CreateSupplierAsync(new CreateSupplierParameters
                {
                    Name = payload.Supplier.Name,
                    Code = payload.Supplier.Code,
                    ContactName = payload.Supplier.ContactName,
                    ContactEmail = payload.Supplier.ContactEmail,
                    ContactPhone = payload.Supplier.ContactPhone
                }, ct);
                if (!cSup.Success || cSup.ResultObject == null)
                {
                    CopyErrors(cSup, result);
                    return result;
                }

                supplierId = cSup.ResultObject.Id;
            }
        }

        Guid? targetWarehouseId = payload.WarehouseId ?? payload.Warehouse?.Id;
        if (payload.Warehouse != null)
        {
            var address = BuildAddress(payload.Warehouse.Address);
            if (payload.Warehouse.Id.HasValue)
            {
                var uWh = await warehouseService.UpdateWarehouse(new UpdateWarehouseParameters
                {
                    WarehouseId = payload.Warehouse.Id.Value,
                    Name = payload.Warehouse.Name,
                    Code = payload.Warehouse.Code,
                    SupplierId = supplierId,
                    Address = address
                }, ct);
                if (!uWh.Success || uWh.ResultObject == null)
                {
                    CopyErrors(uWh, result);
                    return result;
                }

                targetWarehouseId = uWh.ResultObject.Id;
            }
            else
            {
                var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
                var existingWarehouses = await warehouseService.GetWarehouses(ct);
                if (runtime.IsSimpleMode && existingWarehouses.Count >= 1)
                {
                    result.AddErrorMessage("Cannot create a second warehouse while store is in Simple Mode.");
                    return result;
                }

                var cWh = await warehouseService.CreateWarehouse(new CreateWarehouseParameters
                {
                    Name = payload.Warehouse.Name!,
                    Code = payload.Warehouse.Code,
                    SupplierId = supplierId,
                    Address = address ?? new Address { CountryCode = runtime.Merchello.DefaultShippingCountry ?? "US" }
                }, ct);
                if (!cWh.Success || cWh.ResultObject == null)
                {
                    CopyErrors(cWh, result);
                    return result;
                }

                targetWarehouseId = cWh.ResultObject.Id;
            }
        }

        if (!targetWarehouseId.HasValue)
        {
            var allWh = await warehouseService.GetWarehouses(ct);
            targetWarehouseId = allWh.FirstOrDefault()?.Id;
        }

        var regionsAdded = 0;
        if (payload.ServiceRegions.Count > 0 && targetWarehouseId.HasValue)
        {
            var detail = await warehouseService.GetWarehouseDetailAsync(targetWarehouseId.Value, ct);
            var existingRegions = detail?.ServiceRegions ?? [];

            foreach (var sr in payload.ServiceRegions)
            {
                var alreadyExists = existingRegions.Any(r =>
                    r.CountryCode.Equals(sr.CountryCode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.RegionCode ?? string.Empty, sr.RegionCode ?? string.Empty, StringComparison.OrdinalIgnoreCase));
                if (alreadyExists)
                {
                    continue;
                }

                var srRes = await warehouseService.AddServiceRegionAsync(
                    targetWarehouseId.Value,
                    new CreateServiceRegionDto
                    {
                        CountryCode = sr.CountryCode,
                        RegionCode = sr.RegionCode,
                        IsExcluded = sr.IsExcluded
                    },
                    ct);
                if (!srRes.Success)
                {
                    CopyErrors(srRes, result);
                    return result;
                }

                regionsAdded++;
            }
        }

        var createdOptionIds = new List<Guid>();
        foreach (var opt in payload.ShippingOptions)
        {
            var optWarehouseId = opt.WarehouseId ?? targetWarehouseId;
            if (!optWarehouseId.HasValue)
            {
                result.AddErrorMessage($"No target warehouse available for shipping option '{opt.Name}'.");
                return result;
            }

            var dto = new CreateShippingOptionDto
            {
                Name = opt.Name,
                WarehouseId = optWarehouseId.Value,
                ProviderKey = "flat-rate",
                IsEnabled = opt.IsEnabled,
                FixedCost = opt.FixedCost,
                DaysFrom = Math.Max(0, opt.DaysFrom),
                DaysTo = Math.Max(Math.Max(0, opt.DaysFrom), opt.DaysTo),
                IsNextDay = opt.IsNextDay
            };

            Guid optionId;
            if (opt.Id.HasValue)
            {
                var uOpt = await shippingOptionService.UpdateAsync(opt.Id.Value, dto, ct);
                if (!uOpt.Success || uOpt.ResultObject == null)
                {
                    CopyErrors(uOpt, result);
                    return result;
                }

                optionId = uOpt.ResultObject.Id;
            }
            else
            {
                var cOpt = await shippingOptionService.CreateAsync(dto, ct);
                if (!cOpt.Success || cOpt.ResultObject == null)
                {
                    CopyErrors(cOpt, result);
                    return result;
                }

                optionId = cOpt.ResultObject.Id;
                createdOptionIds.Add(optionId);
            }

            foreach (var cost in opt.Costs)
            {
                var cRes = await shippingOptionService.AddCostAsync(optionId, new CreateShippingCostDto
                {
                    CountryCode = cost.CountryCode,
                    RegionCode = cost.RegionCode,
                    Cost = cost.Cost
                }, ct);
                if (!cRes.Success)
                {
                    CopyErrors(cRes, result);
                    return result;
                }
            }

            foreach (var tier in opt.WeightTiers)
            {
                var tRes = await shippingOptionService.AddWeightTierAsync(optionId, new CreateShippingWeightTierDto
                {
                    CountryCode = tier.CountryCode,
                    RegionCode = tier.RegionCode,
                    MinWeightKg = tier.MinWeightKg,
                    MaxWeightKg = tier.MaxWeightKg,
                    Surcharge = tier.Surcharge
                }, ct);
                if (!tRes.Success)
                {
                    CopyErrors(tRes, result);
                    return result;
                }
            }

            foreach (var rule in opt.PostcodeRules)
            {
                var pRes = await shippingOptionService.AddPostcodeRuleAsync(optionId, new CreateShippingPostcodeRuleDto
                {
                    CountryCode = rule.CountryCode,
                    Pattern = rule.Pattern,
                    MatchType = rule.MatchType,
                    Action = rule.Action,
                    Surcharge = rule.Surcharge,
                    Description = rule.Description
                }, ct);
                if (!pRes.Success)
                {
                    CopyErrors(pRes, result);
                    return result;
                }
            }
        }

        result.ResultObject = new
        {
            applied = true,
            supplierId,
            warehouseId = targetWarehouseId,
            regionsAdded,
            shippingOptionIds = createdOptionIds
        };
        return result;
    }

    private static Address? BuildAddress(AddressItem? item)
    {
        if (item == null)
        {
            return null;
        }

        return new Address
        {
            Company = item.Company,
            AddressOne = item.AddressOne,
            AddressTwo = item.AddressTwo,
            TownCity = item.TownCity,
            CountyState = string.IsNullOrWhiteSpace(item.RegionCode)
                ? new CountyState()
                : new CountyState { RegionCode = item.RegionCode.Trim().ToUpperInvariant(), Name = item.CountyStateName },
            PostalCode = item.PostalCode,
            Country = item.Country,
            CountryCode = item.CountryCode?.Trim().ToUpperInvariant(),
            Email = item.Email,
            Phone = item.Phone
        };
    }

    private static void CopyErrors<T>(CrudResult<T> source, CrudResult<object> target)
    {
        foreach (var msg in source.Messages)
        {
            target.Messages.Add(msg);
        }

        if (target.Success)
        {
            target.AddErrorMessage("Warehouse/shipping setup operation failed.");
        }
    }

    private sealed class WarehouseShippingPayload
    {
        public Guid? WarehouseId { get; set; }
        public SupplierItem? Supplier { get; set; }
        public WarehouseItem? Warehouse { get; set; }
        public List<ServiceRegionItem> ServiceRegions { get; set; } = [];
        public List<ShippingOptionItem> ShippingOptions { get; set; } = [];
    }

    private sealed class SupplierItem
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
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
        public string Name { get; set; } = string.Empty;
        public decimal? FixedCost { get; set; }
        public int DaysFrom { get; set; } = 3;
        public int DaysTo { get; set; } = 5;
        public bool IsNextDay { get; set; }
        public bool IsEnabled { get; set; } = true;
        public List<ShippingCostItem> Costs { get; set; } = [];
        public List<WeightTierItem> WeightTiers { get; set; } = [];
        public List<PostcodeRuleItem> PostcodeRules { get; set; } = [];
    }

    private sealed class ShippingCostItem
    {
        public string CountryCode { get; set; } = string.Empty;
        public string? RegionCode { get; set; }
        public decimal Cost { get; set; }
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
