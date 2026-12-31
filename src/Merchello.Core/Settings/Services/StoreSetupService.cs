using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Parameters;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Settings.Services;

/// <summary>
/// Coordinates first-run store setup across store settings, tax, product types,
/// primary location/warehouse, shipping options, and optional mode-aware sample data.
/// </summary>
public class StoreSetupService(
    IMerchelloStoreSettingsService storeSettingsService,
    ITaxService taxService,
    ITaxProviderManager taxProviderManager,
    IProductTypeService productTypeService,
    IProductService productService,
    IWarehouseService warehouseService,
    ISupplierService supplierService,
    IPaymentProviderManager paymentProviderManager,
    ILocalityCatalog localityCatalog,
    DbSeeder dbSeeder,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<MerchelloSettings> settings,
    ILogger<StoreSetupService> logger,
    IStarterSiteSetupContributor? starterSiteSetupContributor = null,
    IStoreContext? storeContext = null) : IStoreSetupService
{
    public async Task<StoreSetupStatusDto> GetSetupStatusAsync(CancellationToken ct = default)
    {
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var config = await storeSettingsService.GetStoreConfigurationAsync(ct);

        var warehouses = await warehouseService.GetWarehouseListAsync(ct);
        var taxGroups = await taxService.GetTaxGroups(ct);
        var activeTaxProvider = await taxProviderManager.GetActiveProviderAsync(ct);
        bool? isShippingTaxable = null;
        if (activeTaxProvider?.Configuration != null &&
            bool.TryParse(activeTaxProvider.Configuration.GetValue("isShippingTaxable"), out var parsedShippingTaxable))
        {
            isShippingTaxable = parsedShippingTaxable;
        }

        var productCount = await productService.GetProductCountAsync(ct);
        var enabledPaymentProviders = await paymentProviderManager.GetEnabledProvidersAsync(ct);
        var availablePaymentProviders = await paymentProviderManager.GetAvailableProvidersAsync(ct);

        var shippingOptionCount = warehouses.Sum(w => w.ShippingOptionCount);
        var hasLivePaymentProvider = enabledPaymentProviders.Any(p =>
            !string.Equals(p.Metadata.Alias, Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(p.Metadata.Alias, Constants.PaymentProviders.Aliases.PurchaseOrder, StringComparison.OrdinalIgnoreCase));

        var externalPaymentNames = availablePaymentProviders
            .Where(p =>
                !string.Equals(p.Metadata.Alias, Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(p.Metadata.Alias, Constants.PaymentProviders.Aliases.PurchaseOrder, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Metadata.DisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var isSimpleMode = runtime.IsSimpleMode;
        var hasConfiguredStoreDetails = runtime.SetupCompleted &&
            !string.IsNullOrWhiteSpace(config.Store.Name) &&
            !string.Equals(config.Store.Name.Trim(), "Acme Store", StringComparison.OrdinalIgnoreCase);

        StarterKitSetupStatusDto? starterKit = null;
        if (starterSiteSetupContributor != null)
        {
            try
            {
                starterKit = await starterSiteSetupContributor.GetStatusAsync(ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Starter site setup contributor failed to report status.");
            }
        }

        var checklist = new List<SetupChecklistItemDto>();
        if (starterKit != null)
        {
            var starterName = string.IsNullOrWhiteSpace(starterKit.DisplayName)
                ? "Starter Storefront"
                : starterKit.DisplayName;

            checklist.Add(new SetupChecklistItemDto
            {
                Key = "starter-kit",
                Title = starterKit.IsInstalled
                    ? $"{starterName} installed"
                    : $"Install {starterName}",
                Description = starterKit.IsInstalled
                    ? "Starter pages, document types, templates, and navigation are published and ready to browse."
                    : starterKit.CanInstallAutomatically
                        ? (!string.IsNullOrWhiteSpace(starterKit.Description)
                            ? starterKit.Description
                            : "Import the starter document types, templates, and pages so your storefront is immediately live.")
                        : (!string.IsNullOrWhiteSpace(starterKit.ManualInstructions)
                            ? starterKit.ManualInstructions
                            : "Open the uSync dashboard and run Import to load the starter pages and templates."),
                IsCompleted = starterKit.IsInstalled,
                ActionLabel = starterKit.IsInstalled
                    ? "View Storefront"
                    : starterKit.CanInstallAutomatically
                        ? "Install Storefront"
                        : "Open uSync",
                ActionTarget = starterKit.IsInstalled
                    ? "storefront"
                    : starterKit.CanInstallAutomatically
                        ? "install-starter-kit"
                        : "usync"
            });
        }

        checklist.AddRange(
        [
            new()
            {
                Key = "store-details",
                Title = "Configure store details & currency",
                Description = $"Store name, contact details, and base currency ({runtime.Merchello.StoreCurrencyCode}).",
                IsCompleted = hasConfiguredStoreDetails,
                ActionLabel = "Store Settings",
                ActionTarget = "settings"
            },
            new()
            {
                Key = "tax",
                Title = "Set up tax rates",
                Description = taxGroups.Count > 0
                    ? $"{taxGroups.Count} tax group{(taxGroups.Count == 1 ? "" : "s")} configured."
                    : "Create at least one tax group and activate a tax provider.",
                IsCompleted = taxGroups.Count > 0,
                ActionLabel = "Configure Tax",
                ActionTarget = "providers-tax"
            },
            new()
            {
                Key = "shipping",
                Title = isSimpleMode ? "Configure shipping destinations & rates" : "Configure warehouses & shipping",
                Description = warehouses.Count > 0 && shippingOptionCount > 0
                    ? $"{shippingOptionCount} shipping rate{(shippingOptionCount == 1 ? "" : "s")} ready."
                    : "Choose where you ship and add at least one delivery rate.",
                IsCompleted = warehouses.Count > 0 && shippingOptionCount > 0,
                ActionLabel = isSimpleMode ? "Manage Shipping" : "Manage Warehouses",
                ActionTarget = isSimpleMode ? "shipping" : "warehouses"
            },
            new()
            {
                Key = "payments",
                Title = "Connect a payment provider",
                Description = hasLivePaymentProvider
                    ? "Online payment provider enabled and ready for checkout."
                    : "Manual payments are ready. Connect Stripe, PayPal, or Braintree to accept online card payments.",
                IsCompleted = hasLivePaymentProvider,
                ActionLabel = "Payment Providers",
                ActionTarget = "providers-payments"
            },
            new()
            {
                Key = "first-product",
                Title = "Add your first product",
                Description = productCount > 0
                    ? $"{productCount} product variant{(productCount == 1 ? "" : "s")} in your catalog."
                    : "Create a physical or digital product to start selling.",
                IsCompleted = productCount > 0,
                ActionLabel = "Go to Products",
                ActionTarget = "products"
            },
            new()
            {
                Key = "branding",
                Title = "Upload store logo & checkout branding",
                Description = config.Store.LogoMediaKey.HasValue
                    ? "Store logo configured for checkout and customer emails."
                    : "Personalize checkout colors, logo, and email branding.",
                IsCompleted = config.Store.LogoMediaKey.HasValue,
                ActionLabel = "Customize Branding",
                ActionTarget = "settings"
            }
        ]);

        return new StoreSetupStatusDto
        {
            SetupCompleted = runtime.SetupCompleted,
            SetupCompletedUtc = runtime.SetupCompletedUtc,
            GettingStartedDismissed = runtime.GettingStartedDismissed,
            StoreMode = isSimpleMode ? "simple" : "advanced",
            IsSimpleMode = isSimpleMode,
            DefaultWarehouseId = runtime.DefaultWarehouseId,
            StoreName = config.Store.Name,
            StoreEmail = config.Store.Email,
            StorePhone = config.Store.Phone,
            StoreWebsiteUrl = config.Store.WebsiteUrl,
            StoreAddress = config.Store.Address,
            StoreCurrencyCode = runtime.Merchello.StoreCurrencyCode,
            CurrencySymbol = runtime.Merchello.CurrencySymbol,
            DefaultShippingCountry = runtime.Merchello.DefaultShippingCountry,
            DisplayPricesIncTax = config.Store.DisplayPricesIncTax,
            IsShippingTaxable = isShippingTaxable,
            IsCurrencyLocked = config.Store.IsCurrencyLocked,
            SeedDataEnabled = settings.Value.InstallSeedData,
            SeedDataInstalled = productCount > 0,
            WarehouseCount = warehouses.Count,
            ProductCount = productCount,
            TaxGroupCount = taxGroups.Count,
            ShippingOptionCount = shippingOptionCount,
            HasLivePaymentProvider = hasLivePaymentProvider,
            AvailablePaymentProviders = externalPaymentNames,
            Checklist = checklist,
            StarterKit = starterKit
        };
    }

    public async Task<CrudResult<CompleteStoreSetupResultDto>> CompleteSetupAsync(
        CompleteStoreSetupDto request,
        CancellationToken ct = default)
    {
        var result = new CrudResult<CompleteStoreSetupResultDto>();
        if (storeContext is { IsAllStoresScope: true })
        {
            result.AddErrorMessage("Cannot complete store setup while 'All Stores' is selected. Select a specific store first.");
            return result;
        }

        if (request == null)
        {
            result.AddErrorMessage("Setup request is required.");
            return result;
        }

        ValidateSetupRequest(request, result);
        if (!result.Success)
        {
            return result;
        }

        var existingRuntime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var storeMode = ParseStoreMode(request.StoreMode);
        var countryCode = request.DefaultShippingCountry.Trim().ToUpperInvariant();
        var currencyCode = request.StoreCurrencyCode.Trim().ToUpperInvariant();

        // Guard against switching into Simple Mode if multiple warehouses already exist
        var existingWarehouses = await warehouseService.GetWarehouses(ct);
        if (storeMode == StoreMode.Simple && existingWarehouses.Count > 1)
        {
            result.AddErrorMessage(
                $"Cannot select Simple Mode while {existingWarehouses.Count} warehouses exist. Choose Enterprise mode or consolidate warehouses first.");
            return result;
        }

        var willSeedAdvancedSampleWarehouses = storeMode == StoreMode.Advanced &&
            request.InstallSampleData &&
            settings.Value.InstallSeedData &&
            existingWarehouses.Count == 0 &&
            !await productService.AnyProductsExistAsync(ct);

        // A step that fails stops here, before setup is marked complete, so the person sees why and can run setup again.
        // Each step finds what an earlier attempt already created.

        // 1. Tax provider & starter tax group
        await EnsureTaxSetupAsync(request, result, ct);
        if (!result.Success)
        {
            return result;
        }

        // 2. Starter product types so merchants can create their first product immediately
        await EnsureStarterProductTypesAsync(existingRuntime.SetupCompleted, result, ct);
        if (!result.Success)
        {
            return result;
        }

        // 3. Primary location / warehouse (reuse existing single warehouse or create new, unless
        //    Advanced sample data seeding will create the multi-region sample warehouses directly)
        Guid? defaultWarehouseId = existingWarehouses.FirstOrDefault()?.Id;
        if (existingWarehouses.Count == 0 && !willSeedAdvancedSampleWarehouses)
        {
            var warehouseResult = await CreateInitialWarehouseAsync(request, storeMode, countryCode, ct);
            if (!warehouseResult.Success || warehouseResult.ResultObject == null)
            {
                foreach (var msg in warehouseResult.Messages)
                {
                    result.Messages.Add(msg);
                }

                if (result.Success)
                {
                    result.AddErrorMessage("Failed to create initial shipping location.");
                }

                return result;
            }

            defaultWarehouseId = warehouseResult.ResultObject.Id;
        }

        // 4. Persist DB-backed MerchelloStore settings & mark setup complete (preserving existing store display settings)
        var saveResult = await storeSettingsService.ApplySetupStateAsync(new ApplyStoreSetupParameters
        {
            StoreMode = storeMode,
            DefaultWarehouseId = defaultWarehouseId,
            StoreName = request.StoreName.Trim(),
            StoreEmail = request.StoreEmail,
            StorePhone = request.StorePhone,
            StoreWebsiteUrl = request.StoreWebsiteUrl,
            StoreAddress = BuildStoreAddressString(request, countryCode),
            StoreCurrencyCode = currencyCode,
            DefaultShippingCountry = countryCode,
            DisplayPricesIncTax = request.DisplayPricesIncTax,
            ShowStockLevels = existingRuntime.Merchello.ShowStockLevels,
            LowStockThreshold = existingRuntime.Merchello.LowStockThreshold,
            InvoiceNumberPrefix = existingRuntime.Merchello.InvoiceNumberPrefix
        }, ct);

        if (!saveResult.Success)
        {
            foreach (var msg in saveResult.Messages)
            {
                result.Messages.Add(msg);
            }

            return result;
        }

        // 5. Optional mode-appropriate sample data + 6. Optional starter storefront installation.
        // Hold the installation state guard across both phases so background jobs stay paused on SQLite.
        var sampleDataInstalled = false;
        string? sampleDataWarning = null;
        var starterKitInstalled = false;
        string? starterKitWarning = null;
        string? storefrontUrl = null;

        var needsSampleSeed = false;
        if (request.InstallSampleData)
        {
            if (!settings.Value.InstallSeedData)
            {
                sampleDataWarning = "Sample data installation is disabled in configuration (Merchello:InstallSeedData is false).";
            }
            else if (!seedDataInstallationState.IsInstalling && await productService.AnyProductsExistAsync(ct))
            {
                sampleDataInstalled = true;
            }
            else
            {
                needsSampleSeed = true;
            }
        }

        var needsStarterInstall = false;
        if (request.InstallStarterKit && starterSiteSetupContributor != null)
        {
            try
            {
                var starterStatus = await starterSiteSetupContributor.GetStatusAsync(ct);
                if (starterStatus != null)
                {
                    storefrontUrl = starterStatus.StorefrontUrl;
                    if (starterStatus.IsInstalled)
                    {
                        starterKitInstalled = true;
                    }
                    else if (!starterStatus.CanInstallAutomatically)
                    {
                        starterKitWarning = starterStatus.ManualInstructions
                            ?? "Starter storefront automatic import is not available. Import starter content manually via the uSync dashboard.";
                    }
                    else
                    {
                        needsStarterInstall = true;
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to inspect starter storefront status during store setup.");
                starterKitWarning = "Store setup succeeded, but checking starter storefront status failed. You can import starter content from the Getting Started checklist or the uSync dashboard.";
            }
        }

        if (needsSampleSeed || needsStarterInstall)
        {
            if (!seedDataInstallationState.TryBeginInstallation())
            {
                if (needsSampleSeed)
                {
                    sampleDataWarning = "Sample data installation is already running in the background.";
                }

                if (needsStarterInstall)
                {
                    starterKitWarning = "Another installation task is already running. You can install the starter storefront from the Getting Started checklist once it finishes.";
                }
            }
            else
            {
                // An installation that stops halfway cannot be finished later, so a closed browser does not stop it.
                ct = CancellationToken.None;
                try
                {
                    if (needsSampleSeed)
                    {
                        try
                        {
                            await dbSeeder.SeedAsync(storeMode, defaultWarehouseId, ct);
                            sampleDataInstalled = await productService.AnyProductsExistAsync(ct);
                            if (!sampleDataInstalled)
                            {
                                sampleDataWarning = "Store setup succeeded, but sample data installation did not populate products. Check logs for details.";
                            }
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Optional sample data installation failed during store setup.");
                            sampleDataWarning = "Store setup succeeded, but sample data installation encountered an error. You can retry later or start adding your own products.";
                        }
                    }

                    if (needsStarterInstall && starterSiteSetupContributor != null)
                    {
                        try
                        {
                            var starterResult = await starterSiteSetupContributor.InstallAsync(ct);
                            starterKitInstalled = starterResult.Success;
                            storefrontUrl = starterResult.StorefrontUrl ?? storefrontUrl;
                            starterKitWarning = starterResult.Warning ?? (!starterResult.Success ? starterResult.Message : null);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Starter storefront installation failed during store setup.");
                            starterKitWarning = "Store setup succeeded, but starter storefront installation encountered an error. You can retry from the Getting Started checklist or the uSync dashboard.";
                        }
                    }
                }
                finally
                {
                    seedDataInstallationState.EndInstallation();
                }
            }
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var summaryMessage = (sampleDataInstalled, starterKitInstalled) switch
        {
            (true, true) => "Your store is configured, sample data is seeded, and your starter storefront is live.",
            (false, true) => "Your store is configured and your starter storefront is live.",
            (true, false) => "Your store is configured and sample data has been installed.",
            _ => "Your store is configured and ready to use."
        };

        result.ResultObject = new CompleteStoreSetupResultDto
        {
            Success = true,
            Message = summaryMessage,
            DefaultWarehouseId = runtime.DefaultWarehouseId,
            SampleDataInstalled = sampleDataInstalled,
            SampleDataWarning = sampleDataWarning,
            StarterKitInstalled = starterKitInstalled,
            StarterKitWarning = starterKitWarning,
            StorefrontUrl = storefrontUrl,
            Settings = BuildStoreSettingsDto(runtime)
        };

        return result;
    }

    public async Task<CrudResult<StoreSettingsDto>> SkipSetupAsync(CancellationToken ct = default)
    {
        var result = new CrudResult<StoreSettingsDto>();
        var skipResult = await storeSettingsService.MarkSetupSkippedAsync(ct);
        if (!skipResult.Success)
        {
            foreach (var msg in skipResult.Messages)
            {
                result.Messages.Add(msg);
            }

            return result;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        result.ResultObject = BuildStoreSettingsDto(runtime);
        return result;
    }

    public Task<CrudResult<bool>> SetGettingStartedDismissedAsync(bool dismissed, CancellationToken ct = default) =>
        storeSettingsService.SetGettingStartedDismissedAsync(dismissed, ct);

    public async Task<CrudResult<InstallStarterKitResultDto>> InstallStarterKitAsync(CancellationToken ct = default)
    {
        var result = new CrudResult<InstallStarterKitResultDto>();

        if (starterSiteSetupContributor == null)
        {
            result.AddErrorMessage("No starter storefront kit is detected in this site.");
            return result;
        }

        if (!seedDataInstallationState.TryBeginInstallation())
        {
            result.AddErrorMessage("Another installation task is already running. Please wait a moment and try again.");
            return result;
        }

        try
        {
            // Not stopped when the browser is closed: see CompleteSetupAsync.
            var installResult = await starterSiteSetupContributor.InstallAsync(CancellationToken.None);
            if (!installResult.Success)
            {
                result.AddErrorMessage(string.IsNullOrWhiteSpace(installResult.Message)
                    ? "Starter storefront installation failed."
                    : installResult.Message);
                return result;
            }

            result.ResultObject = installResult;
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "On-demand starter storefront installation failed.");
            result.AddErrorMessage("Starter storefront installation encountered an error. Check the logs or run Import from the uSync dashboard.");
            return result;
        }
        finally
        {
            seedDataInstallationState.EndInstallation();
        }
    }

    private static void ValidateSetupRequest(CompleteStoreSetupDto request, CrudResult<CompleteStoreSetupResultDto> result)
    {
        if (string.IsNullOrWhiteSpace(request.StoreName))
        {
            result.AddErrorMessage("Store name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.StoreCurrencyCode) ||
            request.StoreCurrencyCode.Trim().Length != 3 ||
            !request.StoreCurrencyCode.Trim().All(char.IsAsciiLetter))
        {
            result.AddErrorMessage("A valid 3-letter ISO currency code is required.");
        }

        if (string.IsNullOrWhiteSpace(request.DefaultShippingCountry) ||
            request.DefaultShippingCountry.Trim().Length != 2 ||
            !request.DefaultShippingCountry.Trim().All(char.IsAsciiLetter))
        {
            result.AddErrorMessage("A valid 2-letter ISO country code is required.");
        }

        if (request.ConfigureTax && (request.TaxRate < 0m || request.TaxRate > 100m))
        {
            result.AddErrorMessage("Tax rate must be between 0 and 100.");
        }

        foreach (var option in request.ShippingOptions ?? [])
        {
            if (string.IsNullOrWhiteSpace(option.Name))
            {
                result.AddErrorMessage("Each shipping option must have a name.");
                break;
            }

            if (option.Cost < 0m)
            {
                result.AddErrorMessage($"Shipping cost for '{option.Name}' cannot be negative.");
                break;
            }
        }
    }

    private void AddStepFailure<T>(CrudResult<T> result, string problem, IEnumerable<ResultMessage> causes)
    {
        logger.LogWarning("Store setup stopped. {Problem}", problem);
        result.AddErrorMessage($"{problem} Setup is not complete yet. Please try again.");
        result.Messages.AddRange(causes.Where(x => x.ResultMessageType == ResultMessageType.Error));
    }

    private async Task EnsureTaxSetupAsync(
        CompleteStoreSetupDto request,
        CrudResult<CompleteStoreSetupResultDto> result,
        CancellationToken ct)
    {
        var activeProvider = await taxProviderManager.GetActiveProviderAsync(ct);
        var shouldUseManualProvider = activeProvider == null ||
            string.Equals(activeProvider.Metadata.Alias, "manual", StringComparison.OrdinalIgnoreCase);

        if (activeProvider == null && !await taxProviderManager.SetActiveProviderAsync("manual", ct))
        {
            AddStepFailure(result, "The manual tax provider could not be switched on.", []);
            return;
        }

        if (!request.ConfigureTax)
        {
            return;
        }

        var existingGroups = await taxService.GetTaxGroups(ct);
        if (existingGroups.Count == 0)
        {
            var groupName = string.IsNullOrWhiteSpace(request.TaxGroupName)
                ? "Standard Tax"
                : request.TaxGroupName.Trim();

            var taxGroupResult = await taxService.CreateTaxGroup(groupName, request.TaxRate, ct);
            if (!taxGroupResult.Success)
            {
                AddStepFailure(result, $"The tax group '{groupName}' could not be saved.", taxGroupResult.Messages);
                return;
            }
        }

        if (shouldUseManualProvider)
        {
            // Merge into existing manual tax provider settings so shippingTaxGroupId is preserved.
            var mergedSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (activeProvider?.Configuration != null)
            {
                foreach (var kvp in activeProvider.Configuration.GetAll())
                {
                    mergedSettings[kvp.Key] = kvp.Value;
                }
            }

            mergedSettings["isShippingTaxable"] = request.IsShippingTaxable ? "true" : "false";
            if (!await taxProviderManager.SaveProviderSettingsAsync("manual", mergedSettings, ct))
            {
                AddStepFailure(result, "The tax settings could not be saved.", []);
            }
        }
    }

    private async Task EnsureStarterProductTypesAsync(
        bool isSetupCompleted,
        CrudResult<CompleteStoreSetupResultDto> result,
        CancellationToken ct)
    {
        string[] starterTypes = ["General", "Digital Product"];
        var existingNames = (await productTypeService.GetProductTypes(ct))
            .Select(x => x.Name ?? string.Empty)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // An earlier attempt may have created only one of them. Any other product type is the merchant's own.
        if (existingNames.Count > 0 && (isSetupCompleted || !existingNames.IsSubsetOf(starterTypes)))
        {
            return;
        }

        foreach (var name in starterTypes.Where(x => !existingNames.Contains(x)))
        {
            var created = await productTypeService.CreateProductType(name, ct);
            if (!created.Success)
            {
                AddStepFailure(result, $"The product type '{name}' could not be saved.", created.Messages);
                return;
            }
        }
    }

    private async Task<CrudResult<Warehouse>> CreateInitialWarehouseAsync(
        CompleteStoreSetupDto request,
        StoreMode storeMode,
        string defaultCountryCode,
        CancellationToken ct)
    {
        Guid? supplierId = null;
        if (storeMode == StoreMode.Advanced && !string.IsNullOrWhiteSpace(request.SupplierName))
        {
            // An earlier attempt may have saved the supplier and then failed on the warehouse.
            var supplierName = request.SupplierName.Trim();
            supplierId = (await supplierService.GetSuppliersAsync(ct))
                .FirstOrDefault(x => string.Equals(x.Name, supplierName, StringComparison.OrdinalIgnoreCase))
                ?.Id;

            if (supplierId == null)
            {
                var supplierResult = await supplierService.CreateSupplierAsync(new CreateSupplierParameters
                {
                    Name = supplierName
                }, ct);

                if (!supplierResult.Success || supplierResult.ResultObject == null)
                {
                    var failure = new CrudResult<Warehouse>();
                    AddStepFailure(failure, $"The supplier '{supplierName}' could not be saved.", supplierResult.Messages);
                    return failure;
                }

                supplierId = supplierResult.ResultObject.Id;
            }
        }

        var shipFromCountryCode = !string.IsNullOrWhiteSpace(request.ShipFromCountryCode)
            ? request.ShipFromCountryCode.Trim().ToUpperInvariant()
            : defaultCountryCode;

        var countries = await localityCatalog.GetStoreCountriesAsync(ct);
        var countryName = countries
            .FirstOrDefault(c => string.Equals(c.Code, shipFromCountryCode, StringComparison.OrdinalIgnoreCase))
            ?.Name ?? shipFromCountryCode;

        var warehouseName = !string.IsNullOrWhiteSpace(request.WarehouseName)
            ? request.WarehouseName.Trim()
            : storeMode == StoreMode.Simple
                ? $"{request.StoreName.Trim()} Location"
                : "Main Warehouse";

        var warehouseCode = !string.IsNullOrWhiteSpace(request.WarehouseCode)
            ? request.WarehouseCode.Trim().ToUpperInvariant()
            : "MAIN";

        var serviceRegions = BuildServiceRegions(request, defaultCountryCode);
        var shippingOptions = BuildShippingOptions(request);

        return await warehouseService.CreateWarehouse(new CreateWarehouseParameters
        {
            Name = warehouseName,
            Code = warehouseCode,
            SupplierId = supplierId,
            Address = new Address
            {
                Company = request.StoreName.Trim(),
                Email = request.StoreEmail,
                Phone = request.StorePhone,
                AddressOne = string.IsNullOrWhiteSpace(request.ShipFromAddressOne) ? null : request.ShipFromAddressOne.Trim(),
                TownCity = string.IsNullOrWhiteSpace(request.ShipFromTownCity) ? null : request.ShipFromTownCity.Trim(),
                CountyState = string.IsNullOrWhiteSpace(request.ShipFromRegionCode)
                    ? new CountyState()
                    : new CountyState { RegionCode = request.ShipFromRegionCode.Trim().ToUpperInvariant() },
                PostalCode = string.IsNullOrWhiteSpace(request.ShipFromPostalCode) ? null : request.ShipFromPostalCode.Trim(),
                Country = countryName,
                CountryCode = shipFromCountryCode
            },
            ServiceRegions = serviceRegions,
            ShippingOptions = shippingOptions
        }, ct);
    }

    private static List<(string CountryCode, string? RegionCode, bool IsExcluded)> BuildServiceRegions(
        CompleteStoreSetupDto request,
        string defaultCountryCode)
    {
        var mode = (request.ShippingRegionMode ?? "domestic").Trim().ToLowerInvariant();
        if (mode == "worldwide")
        {
            return [("*", null, false)];
        }

        if (mode == "custom")
        {
            var custom = (request.ShippingCountryCodes ?? [])
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(c => (c, (string?)null, false))
                .ToList();

            if (custom.Count > 0)
            {
                return custom;
            }
        }

        return [(defaultCountryCode, null, false)];
    }

    private static List<ShippingOptionConfig> BuildShippingOptions(CompleteStoreSetupDto request)
    {
        if (request.ShippingOptions is not { Count: > 0 })
        {
            return
            [
                new ShippingOptionConfig
                {
                    Name = "Standard Shipping",
                    Cost = 0m,
                    DaysFrom = 3,
                    DaysTo = 5,
                    IsNextDay = false,
                    IsEnabled = true
                }
            ];
        }

        return request.ShippingOptions
            .Where(o => !string.IsNullOrWhiteSpace(o.Name))
            .Select(o => new ShippingOptionConfig
            {
                Name = o.Name.Trim(),
                Cost = Math.Max(0m, o.Cost),
                DaysFrom = Math.Max(0, o.DaysFrom),
                DaysTo = Math.Max(Math.Max(0, o.DaysFrom), o.DaysTo),
                IsNextDay = o.IsNextDay,
                IsEnabled = true
            })
            .ToList();
    }

    private static string BuildStoreAddressString(CompleteStoreSetupDto request, string countryCode)
    {
        if (!string.IsNullOrWhiteSpace(request.StoreAddress))
        {
            return request.StoreAddress.Trim();
        }

        var streetAndLocalityParts = new[]
        {
            request.ShipFromAddressOne?.Trim(),
            string.Join(", ", new[]
            {
                request.ShipFromTownCity?.Trim(),
                request.ShipFromRegionCode?.Trim(),
                request.ShipFromPostalCode?.Trim()
            }.Where(x => !string.IsNullOrWhiteSpace(x)))
        }.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();

        if (streetAndLocalityParts.Count == 0)
        {
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(countryCode))
        {
            streetAndLocalityParts.Add(countryCode);
        }

        return string.Join("\n", streetAndLocalityParts);
    }

    private static StoreMode ParseStoreMode(string? value) =>
        string.Equals(value?.Trim(), "advanced", StringComparison.OrdinalIgnoreCase)
            ? StoreMode.Advanced
            : StoreMode.Simple;

    private static StoreSettingsDto BuildStoreSettingsDto(MerchelloStoreRuntimeSettings runtime) =>
        new()
        {
            CurrencyCode = runtime.Merchello.StoreCurrencyCode,
            CurrencySymbol = runtime.Merchello.CurrencySymbol,
            DefaultShippingCountry = runtime.Merchello.DefaultShippingCountry,
            StoreMode = runtime.IsSimpleMode ? "simple" : "advanced",
            IsSimpleMode = runtime.IsSimpleMode,
            DefaultWarehouseId = runtime.DefaultWarehouseId,
            SetupCompleted = runtime.SetupCompleted,
            InvoiceNumberPrefix = runtime.Merchello.InvoiceNumberPrefix,
            LowStockThreshold = runtime.Merchello.LowStockThreshold
        };
}
