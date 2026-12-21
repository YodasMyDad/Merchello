using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Services.Interfaces;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class StoreSetupProposalHandler(
    IStoreSetupService storeSetupService,
    IWarehouseService warehouseService,
    IStoreContext? storeContext = null) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public McpActionKind ActionKind => McpActionKind.StoreSetup;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool RequiresTypedConfirm => true;

    public bool RequiresAdministrator => true;

    public bool RequiresGlobalResourceAuthorization(JsonElement payload, IStoreContext? currentStoreContext) => true;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "APPLY SETUP";

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpStagedProposalData>();
        if (storeContext?.IsAllStoresScope == true)
        {
            result.AddErrorMessage("Select a specific store before staging store setup. 'All Stores' is read-only for store configuration.");
            return result;
        }
        CompleteStoreSetupDto? request;
        try
        {
            request = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<CompleteStoreSetupDto>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid store setup payload: {ex.Message}");
            return result;
        }

        if (request == null)
        {
            result.AddErrorMessage("Store setup arguments are required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(request.StoreName))
        {
            result.AddErrorMessage("storeName is required.");
        }

        var currencyCode = request.StoreCurrencyCode?.Trim().ToUpperInvariant() ?? string.Empty;
        if (currencyCode.Length != 3 || !currencyCode.All(char.IsAsciiLetter))
        {
            result.AddErrorMessage("storeCurrencyCode must be a valid 3-letter ISO currency code (e.g. USD, GBP, EUR).");
        }

        var countryCode = request.DefaultShippingCountry?.Trim().ToUpperInvariant() ?? string.Empty;
        if (countryCode.Length != 2 || !countryCode.All(char.IsAsciiLetter))
        {
            result.AddErrorMessage("defaultShippingCountry must be a valid 2-letter ISO country code (e.g. US, GB, DE).");
        }

        if (request.ConfigureTax && (request.TaxRate < 0m || request.TaxRate > 100m))
        {
            result.AddErrorMessage("taxRate must be between 0 and 100.");
        }

        var storeMode = string.Equals(request.StoreMode?.Trim(), "advanced", StringComparison.OrdinalIgnoreCase)
            ? "advanced"
            : "simple";

        if (request.ShippingOptions != null)
        {
            foreach (var opt in request.ShippingOptions)
            {
                if (string.IsNullOrWhiteSpace(opt.Name))
                {
                    result.AddErrorMessage("Each shipping option must include a non-empty name.");
                    break;
                }

                if (opt.Cost < 0m)
                {
                    result.AddErrorMessage($"Shipping cost for '{opt.Name}' cannot be negative.");
                    break;
                }
            }
        }

        if (!result.Success)
        {
            return result;
        }

        var status = await storeSetupService.GetSetupStatusAsync(ct);
        var warehouses = await warehouseService.GetWarehouses(ct);

        if (storeMode == "simple" && warehouses.Count > 1)
        {
            result.AddErrorMessage(
                $"Cannot select Simple Mode while {warehouses.Count} warehouses exist. Choose 'advanced' mode or consolidate warehouses first.");
            return result;
        }

        if (status.IsCurrencyLocked &&
            !string.Equals(status.StoreCurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase))
        {
            result.AddErrorMessage(
                $"Store currency is locked to '{status.StoreCurrencyCode}' because invoices already exist and cannot be changed to '{currencyCode}'.");
            return result;
        }

        request.StoreName = request.StoreName.Trim();
        request.StoreCurrencyCode = currencyCode;
        request.DefaultShippingCountry = countryCode;
        request.StoreMode = storeMode;

        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = "MerchelloStore",
                Field = "StoreName",
                Operation = "update",
                OldValue = status.StoreName,
                NewValue = request.StoreName
            },
            new()
            {
                Entity = "MerchelloStore",
                Field = "StoreMode",
                Operation = "update",
                OldValue = status.StoreMode,
                NewValue = storeMode
            },
            new()
            {
                Entity = "MerchelloStore",
                Field = "StoreCurrencyCode",
                Operation = "update",
                OldValue = status.StoreCurrencyCode,
                NewValue = currencyCode
            },
            new()
            {
                Entity = "MerchelloStore",
                Field = "DefaultShippingCountry",
                Operation = "update",
                OldValue = status.DefaultShippingCountry,
                NewValue = countryCode
            },
            new()
            {
                Entity = "MerchelloStore",
                Field = "DisplayPricesIncTax",
                Operation = "update",
                OldValue = status.DisplayPricesIncTax.ToString(),
                NewValue = request.DisplayPricesIncTax.ToString()
            }
        };

        var warnings = new List<string>();
        var skipped = new List<string>();

        if (request.ConfigureTax)
        {
            if (status.TaxGroupCount == 0)
            {
                var groupName = string.IsNullOrWhiteSpace(request.TaxGroupName) ? "Standard Tax" : request.TaxGroupName.Trim();
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "TaxGroup",
                    Field = groupName,
                    Operation = "create",
                    NewValue = $"{request.TaxRate}% (shipping taxable: {request.IsShippingTaxable})"
                });
            }
            else
            {
                skipped.Add($"Existing tax groups ({status.TaxGroupCount}) will be preserved; manual shipping tax setting will be updated.");
            }
        }

        if (warehouses.Count == 0)
        {
            var whName = !string.IsNullOrWhiteSpace(request.WarehouseName)
                ? request.WarehouseName.Trim()
                : (storeMode == "simple" ? $"{request.StoreName} Location" : "Main Warehouse");
            var optionsSummary = request.ShippingOptions is { Count: > 0 }
                ? string.Join(", ", request.ShippingOptions.Select(o => $"{o.Name} ({o.Cost:0.00} {currencyCode})"))
                : $"Standard Shipping (0.00 {currencyCode})";
            changes.Add(new McpProposalChangeItem
            {
                Entity = "Warehouse",
                Field = whName,
                Operation = "create",
                NewValue = $"Regions: {request.ShippingRegionMode ?? "domestic"}; Options: {optionsSummary}"
            });
        }
        else
        {
            skipped.Add($"Existing warehouse(s) ({warehouses.Count}) will be kept; use stage_warehouse_and_shipping_setup for additional shipping rules.");
        }

        if (request.InstallSampleData)
        {
            if (!status.SeedDataEnabled)
            {
                warnings.Add("Sample data installation is disabled in host appsettings.json (Merchello:InstallSeedData is false) and will be skipped.");
            }
            else if (status.ProductCount > 0)
            {
                skipped.Add($"Catalog already contains {status.ProductCount} product variant(s); sample data will not overwrite existing products.");
            }
            else
            {
                changes.Add(new McpProposalChangeItem
                {
                    Entity = "Catalog",
                    Field = "SampleData",
                    Operation = "create",
                    NewValue = $"Install {storeMode}-mode starter catalog"
                });
            }
        }

        var payloadJson = JsonSerializer.Serialize(request, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, ["store:default"], ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            Warnings = warnings,
            Skipped = skipped,
            AffectedCount = Math.Max(1, changes.Count),
            Metadata = new Dictionary<string, object?>
            {
                ["storeMode"] = storeMode,
                ["currencyCode"] = currencyCode,
                ["countryCode"] = countryCode
            }
        };

        var effectivePermissions = request.ConfigureTax
            ? (IReadOnlyList<string>)[MerchelloPermissions.Settings.Write, MerchelloPermissions.Providers.Manage]
            : RequiredPermissions;

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Apply Store Setup: {request.StoreName}",
            Summary = $"Configure '{request.StoreName}' in {storeMode} mode ({currencyCode} / {countryCode}) with tax and shipping defaults.",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = ["store:default"],
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = RequiresTypedConfirm,
            ConfirmationPhrase = BuildConfirmationPhrase(preview),
            RequiredPermissions = effectivePermissions
        };

        return result;
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var status = await storeSetupService.GetSetupStatusAsync(ct);
        var canonical = JsonSerializer.Serialize(new
        {
            status.SetupCompleted,
            status.StoreMode,
            status.StoreName,
            status.StoreCurrencyCode,
            status.DefaultShippingCountry,
            status.DisplayPricesIncTax,
            status.IsCurrencyLocked,
            status.WarehouseCount,
            status.TaxGroupCount,
            status.ShippingOptionCount
        }, JsonOptions);

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var request = JsonSerializer.Deserialize<CompleteStoreSetupDto>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (request == null)
        {
            result.AddErrorMessage("Invalid staged store setup payload.");
            return result;
        }

        var setupResult = await storeSetupService.CompleteSetupAsync(request, ct);
        if (!setupResult.Success || setupResult.ResultObject == null)
        {
            foreach (var msg in setupResult.Messages)
            {
                result.Messages.Add(msg);
            }

            if (result.Success)
            {
                result.AddErrorMessage("Store setup execution failed.");
            }

            return result;
        }

        result.ResultObject = setupResult.ResultObject;
        return result;
    }
}
