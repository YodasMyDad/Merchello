using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Authorization;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class StoreSetupProposalHandler(
    IStoreSetupService storeSetupService,
    IWarehouseService warehouseService,
    IStoreContext? storeContext = null,
    IProductTypeService? productTypeService = null,
    ITaxProviderManager? taxProviderManager = null,
    IEFCoreScopeProvider<MerchelloDbContext>? efCoreScopeProvider = null) : IMcpProposalHandler
{
    private const string Worldwide = "*";

    // The service creates these when there are no product types
    private static readonly string[] StarterProductTypes = ["General", "Digital Product"];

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
        if (storeContext?.IsAllStoresScope == true)
        {
            return McpProposalResult.Rejected("Select a specific store before staging store setup. 'All Stores' is read-only for store configuration.");
        }

        if (!McpProposalArguments<SetupArguments>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var request = args.Value;
        var invalid = Normalize(request, args);
        if (invalid != null)
        {
            return McpProposalResult.Rejected(invalid);
        }

        var status = await storeSetupService.GetSetupStatusAsync(ct);
        var warehouses = await warehouseService.GetWarehouses(ct);
        var storeMode = request.StoreMode ?? status.StoreMode;
        if (storeMode == "simple" && warehouses.Count > 1)
        {
            return McpProposalResult.Rejected(
                $"Cannot select Simple Mode while {warehouses.Count} warehouses exist. Choose 'advanced' mode or consolidate warehouses first.");
        }

        if (status.IsCurrencyLocked &&
            !string.Equals(status.StoreCurrencyCode, request.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return McpProposalResult.Rejected(
                $"Store currency is locked to {McpProposalText.Quote(status.StoreCurrencyCode)} because invoices already exist and cannot be changed to {McpProposalText.Quote(request.StoreCurrencyCode)}.");
        }

        var warnings = new List<string>();
        var skipped = args.Ignored;
        var installsSampleData = request.InstallSampleData && CanInstallSampleData(status, warnings, skipped);
        var installsStarterKit = request.InstallStarterKit && CanInstallStarterKit(status, warnings, skipped);

        // The payload has only what the setup will really do, so the reviewer does not see values without effect
        var payload = args.ToChangePayload();
        foreach (var name in payload.Select(p => p.Key).Where(k => !StoreFields.Contains(k)).ToList())
        {
            payload.Remove(name);
        }

        if (string.IsNullOrWhiteSpace(status.StoreAddress) && request.StoreAddress == null && FormatAddress(request) is { } address)
        {
            payload["storeAddress"] = address;
        }

        if (request.ConfigureTax)
        {
            if (status.TaxGroupCount == 0)
            {
                payload["taxGroup"] = McpProposalJson.ToObject(new TaxGroupSetup
                {
                    Name = request.TaxGroupName ?? "Standard Tax",
                    TaxPercentage = request.TaxRate
                });
            }
            else if (args.Has("taxRate") || args.Has("taxGroupName"))
            {
                skipped.Add($"The {status.TaxGroupCount} existing tax group(s) stay as they are. Use stage_tax_setup to change them.");
            }

            if (args.Has("isShippingTaxable"))
            {
                if (await UsesManualTaxProviderAsync(ct))
                {
                    payload["isShippingTaxable"] = request.IsShippingTaxable;
                }
                else
                {
                    skipped.Add("'isShippingTaxable' is not applied, because another tax provider than the manual one is active.");
                }
            }
        }

        if (warehouses.Count > 0)
        {
            skipped.Add($"Existing warehouse(s) ({warehouses.Count}) will be kept; use stage_warehouse_and_shipping_setup for additional shipping rules.");
        }
        else if (storeMode == "advanced" && installsSampleData)
        {
            skipped.Add("The sample data brings its own warehouses, so no other warehouse is created.");
        }
        else
        {
            payload["warehouse"] = McpProposalJson.ToObject(BuildWarehouse(request, storeMode));
        }

        if (installsSampleData)
        {
            payload["installSampleData"] = true;
        }

        if (installsStarterKit)
        {
            payload["installStarterKit"] = true;
        }

        var changesTax = payload.ContainsKey("taxGroup") || payload.ContainsKey("isShippingTaxable");
        var payloadJson = McpProposalJson.Serialize(payload);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var preview = new McpProposalPreview
        {
            Warnings = warnings,
            Skipped = skipped,
            AffectedCount = 1 + (payload.ContainsKey("taxGroup") ? 1 : 0) + (payload.ContainsKey("warehouse") ? 1 : 0),
            Metadata = new Dictionary<string, object?>
            {
                ["storeMode"] = storeMode,
                ["currencyCode"] = request.StoreCurrencyCode,
                ["countryCode"] = request.DefaultShippingCountry
            }
        };

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Apply Store Setup: {McpProposalText.Quote(request.StoreName)}",
                Summary = $"Configure {McpProposalText.Quote(request.StoreName)} in {storeMode} mode ({request.StoreCurrencyCode} / {request.DefaultShippingCountry}) with tax and shipping defaults.",
                PayloadJson = payloadJson,
                Preview = preview,
                TargetIds = ["store:default"],
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, ["store:default"], ct),
                RequiresTypedConfirm = RequiresTypedConfirm,
                ConfirmationPhrase = BuildConfirmationPhrase(preview),
                RequiredPermissions = changesTax
                    ? [MerchelloPermissions.Settings.Write, MerchelloPermissions.Providers.Manage]
                    : RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<SetupPayload>(McpProposalJson.Options)!;
        var status = await storeSetupService.GetSetupStatusAsync(ct);
        var warehouses = await warehouseService.GetWarehouses(ct);
        const string store = "MerchelloStore";

        var effects = new List<McpProposalChangeItem>();
        if (!status.SetupCompleted)
        {
            effects.Add(new McpProposalChangeItem { Entity = store, Field = "SetupCompleted", OldValue = "false", NewValue = "true" });
        }

        var newDefault = warehouses.FirstOrDefault();
        if (newDefault != null && newDefault.Id != status.DefaultWarehouseId)
        {
            effects.Add(new McpProposalChangeItem
            {
                Entity = store,
                Field = "DefaultWarehouse",
                OldValue = warehouses.FirstOrDefault(w => w.Id == status.DefaultWarehouseId) is { } oldDefault
                    ? $"{oldDefault.Id:D} ({oldDefault.Name})"
                    : status.DefaultWarehouseId?.ToString("D"),
                NewValue = $"{newDefault.Id:D} ({newDefault.Name})",
                Note = "Setup uses the first warehouse as the default."
            });
        }
        else if (change.Warehouse != null)
        {
            effects.Add(new McpProposalChangeItem { Entity = store, Field = "DefaultWarehouse", NewValue = change.Warehouse.Name });
        }

        if (productTypeService != null && (await productTypeService.GetProductTypes(ct)).Count == 0)
        {
            foreach (var name in StarterProductTypes)
            {
                effects.Add(new McpProposalChangeItem
                {
                    Entity = $"ProductType: {name}",
                    Field = "Name",
                    NewValue = name,
                    Operation = "create",
                    Note = "Setup creates starter product types when there are none."
                });
            }
        }

        var current = StoreDetails(status);
        current["isShippingTaxable"] = status.IsShippingTaxable ?? false;
        current["installSampleData"] = false;
        current["installStarterKit"] = false;
        return new McpProposalState
        {
            Current = current,
            EntityLabels = new Dictionary<string, string>
            {
                [string.Empty] = store,
                ["taxGroup"] = $"TaxGroup: {change.TaxGroup?.Name}",
                ["warehouse"] = $"Warehouse: {change.Warehouse?.Name}"
            },
            Notes = new Dictionary<string, string>
            {
                ["installSampleData"] = $"Adds the {change.StoreMode ?? status.StoreMode} mode sample catalog to the empty store.",
                ["installStarterKit"] = "Installs the starter storefront: document types, templates and pages.",
                ["warehouse.name"] = "The address of this warehouse also gets the name, email and phone of the store."
            },
            Effects = effects
        };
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
        });

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var change = JsonNode.Parse(proposal.PayloadJson ?? "{}")!.AsObject();
        var status = await storeSetupService.GetSetupStatusAsync(ct);

        // The setup writes all store details, so everything the payload does not name goes back unchanged
        var setup = McpProposalJson.Overlay(
            new SetupPayload
            {
                StoreMode = status.StoreMode,
                StoreName = status.StoreName,
                StoreEmail = status.StoreEmail,
                StorePhone = status.StorePhone,
                StoreWebsiteUrl = status.StoreWebsiteUrl,
                StoreAddress = status.StoreAddress,
                StoreCurrencyCode = status.StoreCurrencyCode,
                DefaultShippingCountry = status.DefaultShippingCountry,
                DisplayPricesIncTax = status.DisplayPricesIncTax,
                IsShippingTaxable = status.IsShippingTaxable
            },
            change);

        // The setup saves the store, taxes, warehouse, shipping and sample data one after the other
        context.Progress.SetUnknown("The setup stopped. Some of the changes may have been saved, and later ones were not.");
        var recordsBefore = efCoreScopeProvider == null ? null : await McpStoreSetupRecords.ReadAsync(efCoreScopeProvider, ct);
        var warehouse = setup.Warehouse;
        var request = new CompleteStoreSetupDto
        {
            StoreMode = setup.StoreMode ?? "simple",
            StoreName = setup.StoreName ?? string.Empty,
            StoreEmail = setup.StoreEmail,
            StorePhone = setup.StorePhone,
            StoreWebsiteUrl = setup.StoreWebsiteUrl,
            StoreAddress = setup.StoreAddress,
            StoreCurrencyCode = setup.StoreCurrencyCode ?? string.Empty,
            DefaultShippingCountry = setup.DefaultShippingCountry ?? string.Empty,
            DisplayPricesIncTax = setup.DisplayPricesIncTax ?? false,
            ConfigureTax = setup.TaxGroup != null || change.ContainsKey("isShippingTaxable"),
            TaxGroupName = setup.TaxGroup?.Name ?? string.Empty,
            TaxRate = setup.TaxGroup?.TaxPercentage ?? 0m,
            IsShippingTaxable = setup.IsShippingTaxable ?? false,
            WarehouseName = warehouse?.Name,
            WarehouseCode = warehouse?.Code,
            SupplierName = warehouse?.SupplierName,
            ShipFromAddressOne = warehouse?.AddressOne,
            ShipFromTownCity = warehouse?.TownCity,
            ShipFromRegionCode = warehouse?.RegionCode,
            ShipFromPostalCode = warehouse?.PostalCode,
            ShipFromCountryCode = warehouse?.CountryCode,
            ShippingRegionMode = warehouse?.ShipsTo.Contains(Worldwide) == true ? "worldwide" : "custom",
            ShippingCountryCodes = warehouse?.ShipsTo ?? [],
            ShippingOptions = warehouse?.ShippingOptions ?? [],
            InstallSampleData = setup.InstallSampleData,
            InstallStarterKit = setup.InstallStarterKit
        };

        CrudResult<CompleteStoreSetupResultDto> applied;
        try
        {
            applied = await storeSetupService.CompleteSetupAsync(request, ct);
        }
        catch
        {
            await FindSavedAsync(context.Progress, change, setup, status, recordsBefore, null);
            throw;
        }

        // The setup goes on when the tax group, the supplier, the sample data or the storefront could not be saved
        var missing = await FindSavedAsync(context.Progress, change, setup, status, recordsBefore, applied.ResultObject);
        if (!applied.Success || applied.ResultObject == null)
        {
            return McpProposalResult.NotApplied(applied, "Store setup execution failed.");
        }

        if (!missing)
        {
            return McpProposalResult.Applied(applied.ResultObject);
        }

        var unfinished = McpProposalResult.NotApplied("The setup finished, but it did not save every change.");
        foreach (var warning in (string?[])[applied.ResultObject.SampleDataWarning, applied.ResultObject.StarterKitWarning])
        {
            if (!string.IsNullOrWhiteSpace(warning))
            {
                unfinished.AddErrorMessage(warning);
            }
        }

        return unfinished;
    }

    /// <summary>
    /// Compares the store with the proposal and tells the progress what was saved and what was not.
    /// Returns whether something is missing.
    /// </summary>
    private async Task<bool> FindSavedAsync(
        McpProposalProgress progress,
        JsonObject change,
        SetupPayload setup,
        StoreSetupStatusDto before,
        Dictionary<Guid, string>? recordsBefore,
        CompleteStoreSetupResultDto? result)
    {
        if (efCoreScopeProvider == null || recordsBefore == null)
        {
            return false;
        }

        // Also after a cancelled request: the person has to know what is there
        var records = await McpStoreSetupRecords.ReadAsync(efCoreScopeProvider, CancellationToken.None);
        var saved = records.Where(r => !recordsBefore.ContainsKey(r.Key)).Select(r => r.Value).ToList();
        var planned = new List<string>();
        if (setup.TaxGroup != null)
        {
            planned.Add(McpStoreSetupRecords.TaxGroup(setup.TaxGroup.Name));
        }

        if (!recordsBefore.Values.Any(McpStoreSetupRecords.IsProductType))
        {
            planned.AddRange(StarterProductTypes.Select(McpStoreSetupRecords.ProductType));
        }

        if (setup.Warehouse is { } warehouse)
        {
            if (warehouse.SupplierName != null)
            {
                planned.Add(McpStoreSetupRecords.Supplier(warehouse.SupplierName));
            }

            planned.Add(McpStoreSetupRecords.Warehouse(warehouse.Name));
            planned.AddRange(warehouse.ShippingOptions.Select(o => McpStoreSetupRecords.ShippingOption(o.Name)));
        }

        var status = await storeSetupService.GetSetupStatusAsync(CancellationToken.None);
        AddSetting("details of the store", change.Any(p => StoreFields.Contains(p.Key)) || !before.SetupCompleted, status.SetupCompleted && HasStoreDetails(status, change));
        AddSetting("tax on shipping", change.ContainsKey("isShippingTaxable") && before.IsShippingTaxable != setup.IsShippingTaxable, status.IsShippingTaxable == setup.IsShippingTaxable);
        AddSetting("sample data", setup.InstallSampleData, result?.SampleDataInstalled == true);
        AddSetting("starter storefront", setup.InstallStarterKit, result?.StarterKitInstalled == true);

        var notSaved = planned.Except(saved).ToList();
        progress.SetFound(saved, notSaved);
        return notSaved.Count > 0;

        void AddSetting(string name, bool isPlanned, bool isSaved)
        {
            if (isPlanned)
            {
                planned.Add(name);
                if (isSaved)
                {
                    saved.Add(name);
                }
            }
        }
    }

    /// <summary>The store details are saved together, so the ones that were sent are all there or none is.</summary>
    private static bool HasStoreDetails(StoreSetupStatusDto status, JsonObject change)
    {
        var current = StoreDetails(status);
        return change
            .Where(p => StoreFields.Contains(p.Key))
            .All(p => McpProposalChangeListBuilder.AreEqual(p.Value, McpProposalJson.GetProperty(current, p.Key)));
    }

    private static JsonObject StoreDetails(StoreSetupStatusDto status) => new()
    {
        ["storeMode"] = status.StoreMode,
        ["storeName"] = status.StoreName,
        ["storeEmail"] = status.StoreEmail,
        ["storePhone"] = status.StorePhone,
        ["storeWebsiteUrl"] = status.StoreWebsiteUrl,
        ["storeAddress"] = status.StoreAddress,
        ["storeCurrencyCode"] = status.StoreCurrencyCode,
        ["defaultShippingCountry"] = status.DefaultShippingCountry,
        ["displayPricesIncTax"] = status.DisplayPricesIncTax
    };

    private static string? Normalize(SetupArguments request, McpProposalArguments<SetupArguments> args)
    {
        if (request.StoreName == null)
        {
            return "storeName is required.";
        }

        if ((McpStoreTextChecker.FindEmailProblem("storeEmail", request.StoreEmail) ??
             McpStoreTextChecker.FindUrlProblem("storeWebsiteUrl", request.StoreWebsiteUrl)) is { } problem)
        {
            return problem;
        }

        request.StoreCurrencyCode = request.StoreCurrencyCode?.ToUpperInvariant();
        if (request.StoreCurrencyCode is not { Length: 3 } || !request.StoreCurrencyCode.All(char.IsAsciiLetter))
        {
            return "storeCurrencyCode must be a valid 3-letter ISO currency code (e.g. USD, GBP, EUR).";
        }

        request.DefaultShippingCountry = request.DefaultShippingCountry?.ToUpperInvariant();
        if (request.DefaultShippingCountry is not { Length: 2 } || !request.DefaultShippingCountry.All(char.IsAsciiLetter))
        {
            return "defaultShippingCountry must be a valid 2-letter ISO country code (e.g. US, GB, DE).";
        }

        if (args.FirstNull("storeMode", "storeWebsiteUrl", "storeAddress", "displayPricesIncTax", "isShippingTaxable") is { } field)
        {
            return $"{field} cannot be cleared by store setup. Leave it out to keep its value.";
        }

        if (request.StoreMode != null)
        {
            request.StoreMode = request.StoreMode.ToLowerInvariant();
            if (request.StoreMode is not ("simple" or "advanced"))
            {
                return "storeMode must be 'simple' or 'advanced'.";
            }
        }

        if (request.TaxRate is < 0m or > 100m)
        {
            return "taxRate must be between 0 and 100.";
        }

        request.ShippingRegionMode = request.ShippingRegionMode?.ToLowerInvariant() ?? "domestic";
        if (request.ShippingRegionMode is not ("domestic" or "worldwide" or "custom"))
        {
            return "shippingRegionMode must be 'domestic', 'worldwide' or 'custom'.";
        }

        if (request.ShippingRegionMode == "custom" && request.ShippingCountryCodes is not { Count: > 0 })
        {
            return "shippingCountryCodes is required when shippingRegionMode is 'custom'.";
        }

        foreach (var option in request.ShippingOptions ?? [])
        {
            if (string.IsNullOrWhiteSpace(option.Name))
            {
                return "Each shipping option must include a non-empty name.";
            }

            if (option.Cost < 0m)
            {
                return $"Shipping cost for {McpProposalText.Quote(option.Name)} cannot be negative.";
            }

            if (option.DaysFrom < 0 || option.DaysTo < option.DaysFrom)
            {
                return $"Shipping option {McpProposalText.Quote(option.Name)} needs daysFrom of 0 or more and daysTo not before daysFrom.";
            }
        }

        return null;
    }

    private static WarehouseSetup BuildWarehouse(SetupArguments request, string storeMode) => new()
    {
        Name = request.WarehouseName ?? (storeMode == "simple" ? $"{request.StoreName} Location" : "Main Warehouse"),
        Code = request.WarehouseCode?.ToUpperInvariant() ?? "MAIN",
        SupplierName = storeMode == "advanced" ? request.SupplierName : null,
        AddressOne = request.ShipFromAddressOne,
        TownCity = request.ShipFromTownCity,
        RegionCode = request.ShipFromRegionCode?.ToUpperInvariant(),
        PostalCode = request.ShipFromPostalCode,
        CountryCode = request.ShipFromCountryCode?.ToUpperInvariant() ?? request.DefaultShippingCountry!,
        ShipsTo = request.ShippingRegionMode switch
        {
            "worldwide" => [Worldwide],
            "custom" => request.ShippingCountryCodes!
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.ToUpperInvariant())
                .Distinct()
                .ToList(),
            _ => [request.DefaultShippingCountry!]
        },
        ShippingOptions = request.ShippingOptions is { Count: > 0 }
            ? request.ShippingOptions
            : [new SetupShippingOptionDto { Name = "Standard Shipping", Cost = 0m, DaysFrom = 3, DaysTo = 5 }]
    };

    /// <summary>
    /// The store address in the form the setup gives it when only the ship-from address was sent.
    /// </summary>
    private static string? FormatAddress(SetupArguments request)
    {
        var locality = string.Join(", ", new[] { request.ShipFromTownCity, request.ShipFromRegionCode, request.ShipFromPostalCode }
            .Where(part => part != null));
        var lines = new[] { request.ShipFromAddressOne, locality }.Where(line => !string.IsNullOrEmpty(line)).ToList();
        return lines.Count == 0 ? null : string.Join('\n', lines.Append(request.DefaultShippingCountry));
    }

    private static bool CanInstallSampleData(StoreSetupStatusDto status, List<string> warnings, List<string> skipped)
    {
        if (!status.SeedDataEnabled)
        {
            warnings.Add("Sample data installation is disabled in host appsettings.json (Merchello:InstallSeedData is false) and will be skipped.");
            return false;
        }

        if (status.ProductCount > 0)
        {
            skipped.Add($"Catalog already contains {status.ProductCount} product variant(s); sample data will not overwrite existing products.");
            return false;
        }

        return true;
    }

    private static bool CanInstallStarterKit(StoreSetupStatusDto status, List<string> warnings, List<string> skipped)
    {
        if (status.StarterKit is not { } starterKit)
        {
            skipped.Add("There is no starter storefront in this site to install.");
            return false;
        }

        if (starterKit.IsInstalled)
        {
            skipped.Add("The starter storefront is already installed.");
            return false;
        }

        if (!starterKit.CanInstallAutomatically)
        {
            warnings.Add(starterKit.ManualInstructions ?? "The starter storefront cannot be installed automatically in this site.");
            return false;
        }

        return true;
    }

    private async Task<bool> UsesManualTaxProviderAsync(CancellationToken ct)
    {
        var active = taxProviderManager == null ? null : await taxProviderManager.GetActiveProviderAsync(ct);
        return active == null || string.Equals(active.Metadata.Alias, "manual", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> StoreFields =
    [
        "storeMode", "storeName", "storeEmail", "storePhone", "storeWebsiteUrl", "storeAddress",
        "storeCurrencyCode", "defaultShippingCountry", "displayPricesIncTax"
    ];

    private sealed class SetupArguments
    {
        public string? StoreMode { get; set; }
        public string? StoreName { get; set; }
        public string? StoreEmail { get; set; }
        public string? StorePhone { get; set; }
        public string? StoreWebsiteUrl { get; set; }
        public string? StoreAddress { get; set; }
        public string? StoreCurrencyCode { get; set; }
        public string? DefaultShippingCountry { get; set; }
        public bool? DisplayPricesIncTax { get; set; }
        public bool ConfigureTax { get; set; } = true;
        public string? TaxGroupName { get; set; }
        public decimal TaxRate { get; set; }
        public bool? IsShippingTaxable { get; set; }
        public string? WarehouseName { get; set; }
        public string? WarehouseCode { get; set; }
        public string? SupplierName { get; set; }
        public string? ShipFromAddressOne { get; set; }
        public string? ShipFromTownCity { get; set; }
        public string? ShipFromRegionCode { get; set; }
        public string? ShipFromPostalCode { get; set; }
        public string? ShipFromCountryCode { get; set; }
        public string? ShippingRegionMode { get; set; }
        public List<string>? ShippingCountryCodes { get; set; }
        public List<SetupShippingOptionDto>? ShippingOptions { get; set; }
        public bool InstallSampleData { get; set; }
        public bool InstallStarterKit { get; set; }
    }

    private sealed class SetupPayload
    {
        public string? StoreMode { get; set; }
        public string? StoreName { get; set; }
        public string? StoreEmail { get; set; }
        public string? StorePhone { get; set; }
        public string? StoreWebsiteUrl { get; set; }
        public string? StoreAddress { get; set; }
        public string? StoreCurrencyCode { get; set; }
        public string? DefaultShippingCountry { get; set; }
        public bool? DisplayPricesIncTax { get; set; }
        public bool? IsShippingTaxable { get; set; }
        public TaxGroupSetup? TaxGroup { get; set; }
        public WarehouseSetup? Warehouse { get; set; }
        public bool InstallSampleData { get; set; }
        public bool InstallStarterKit { get; set; }
    }

    private sealed class TaxGroupSetup
    {
        public string Name { get; set; } = string.Empty;
        public decimal TaxPercentage { get; set; }
    }

    private sealed class WarehouseSetup
    {
        public string Name { get; set; } = string.Empty;
        public string? Code { get; set; }
        public string? SupplierName { get; set; }
        public string? AddressOne { get; set; }
        public string? TownCity { get; set; }
        public string? RegionCode { get; set; }
        public string? PostalCode { get; set; }
        public string CountryCode { get; set; } = string.Empty;
        public List<string> ShipsTo { get; set; } = [];
        public List<SetupShippingOptionDto> ShippingOptions { get; set; } = [];
    }
}
