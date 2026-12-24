using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Core.Mcp.Services;

public class McpProviderInspectorService(IServiceProvider serviceProvider) : IMcpProviderInspectorService
{
    private const string SensitiveNotice =
        "Sensitive fields (isSensitive=true) cannot be passed through MCP chat. Use stage_provider_handoff to configure non-sensitive fields and hand the merchant a secure Backoffice link for secret entry.";

    private const string SearchProviderNotice =
        "Sensitive fields (isSensitive=true) cannot be passed through MCP chat. Search providers are configured directly in Umbraco Backoffice under Merchello > Settings > Search (not via stage_provider_handoff).";

    public async Task<object> ListAvailableProvidersAsync(string category, CancellationToken ct = default)
    {
        var cat = NormalizeCategory(category);
        var result = new Dictionary<string, object>(StringComparer.Ordinal);

        if (cat is "all" or "payment")
        {
            var mgr = serviceProvider.GetService<IPaymentProviderManager>();
            var list = (mgr != null ? await mgr.GetAvailableProvidersAsync(ct) : null) ?? [];
            result["payment"] = list.Select(p => new
            {
                alias = p.Metadata.Alias,
                displayName = p.Metadata.DisplayName,
                description = p.Metadata.Description,
                isConfigured = p.Setting != null,
                isEnabled = p.IsEnabled,
                supportsRefunds = p.Metadata.SupportsRefunds,
                supportsVaultedPayments = p.Metadata.SupportsVaultedPayments,
                supportsPaymentLinks = p.Metadata.SupportsPaymentLinks
            }).ToList();
        }

        if (cat is "all" or "shipping")
        {
            var mgr = serviceProvider.GetService<IShippingProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            result["shipping"] = list.Select(p => new
            {
                alias = p.Metadata.Key,
                displayName = p.Metadata.DisplayName,
                description = p.Metadata.Description,
                isConfigured = p.Configuration != null,
                isEnabled = p.IsEnabled,
                usesLiveRates = p.Metadata.ConfigCapabilities.UsesLiveRates
            }).ToList();
        }

        if (cat is "all" or "tax")
        {
            var mgr = serviceProvider.GetService<ITaxProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            result["tax"] = list.Select(p => new
            {
                alias = p.Metadata.Alias,
                displayName = p.Metadata.DisplayName,
                description = p.Metadata.Description,
                isActive = p.IsActive,
                supportsRealTimeCalculation = p.Metadata.SupportsRealTimeCalculation,
                requiresApiCredentials = p.Metadata.RequiresApiCredentials
            }).ToList();
        }

        if (cat is "all" or "fulfilment")
        {
            var mgr = serviceProvider.GetService<IFulfilmentProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            result["fulfilment"] = list.Select(p => new
            {
                alias = p.Metadata.Key,
                displayName = p.Metadata.DisplayName,
                description = p.Metadata.Description,
                isConfigured = p.Configuration != null,
                isEnabled = p.IsEnabled
            }).ToList();
        }

        if (cat is "all" or "exchange-rate")
        {
            var mgr = serviceProvider.GetService<IExchangeRateProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            result["exchangeRate"] = list.Select(p => new
            {
                alias = p.Metadata.Alias,
                displayName = p.Metadata.DisplayName,
                description = p.Metadata.Description,
                isActive = p.IsActive
            }).ToList();
        }

        if (cat is "all" or "address-lookup")
        {
            var mgr = serviceProvider.GetService<IAddressLookupProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            result["addressLookup"] = list.Select(p => new
            {
                alias = p.Metadata.Alias,
                displayName = p.Metadata.DisplayName,
                description = p.Metadata.Description,
                isActive = p.IsActive,
                requiresApiCredentials = p.Metadata.RequiresApiCredentials
            }).ToList();
        }

        if (cat is "all" or "search")
        {
            var mgr = serviceProvider.GetService<ISearchProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            result["search"] = list.Select(p => new
            {
                alias = p.Key,
                displayName = p.DisplayName,
                description = p.Description,
                isActive = p.IsActive,
                supportsFacets = p.SupportsFacets,
                supportsSuggestions = p.SupportsSuggestions,
                supportsIncrementalIndexing = p.SupportsIncrementalIndexing
            }).ToList();
        }

        return new { category = cat, providers = result };
    }

    public async Task<object> ListConfiguredProvidersAsync(string category, CancellationToken ct = default)
    {
        var cat = NormalizeCategory(category);
        var protector = serviceProvider.GetService<IProviderSettingsProtector>();
        var storeContext = serviceProvider.GetService<IStoreContext>();
        var result = new Dictionary<string, object>(StringComparer.Ordinal);

        if (cat is "all" or "payment")
        {
            var mgr = serviceProvider.GetService<IPaymentProviderManager>();
            var list = (mgr != null ? await mgr.GetAvailableProvidersAsync(ct) : null) ?? [];
            var items = new List<object>();
            foreach (var p in list.Where(x => x.Setting != null))
            {
                var fields = (await p.Provider.GetConfigurationFieldsAsync(ct)).ToList();
                var settings = CreateSettingsView(p.Setting!, fields, protector, storeContext);
                items.Add(new
                {
                    id = p.Setting!.Id,
                    alias = p.Metadata.Alias,
                    displayName = p.DisplayName,
                    isEnabled = p.IsEnabled,
                    isTestMode = p.Setting.IsTestMode,
                    sortOrder = p.SortOrder,
                    usesGlobalSettings = settings.UsesGlobal,
                    globalSettingKeys = settings.GlobalKeys,
                    configuration = settings.Values
                });
            }
            result["payment"] = items;
        }

        if (cat is "all" or "shipping")
        {
            var mgr = serviceProvider.GetService<IShippingProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            var items = new List<object>();
            foreach (var p in list.Where(x => x.Configuration != null))
            {
                var fields = (await p.Provider.GetConfigurationFieldsAsync(ct)).ToList();
                var settings = CreateSettingsView(p.Configuration!, fields, protector, storeContext);
                items.Add(new
                {
                    id = p.Configuration!.Id,
                    alias = p.Metadata.Key,
                    displayName = p.DisplayName,
                    isEnabled = p.IsEnabled,
                    sortOrder = p.SortOrder,
                    usesGlobalSettings = settings.UsesGlobal,
                    globalSettingKeys = settings.GlobalKeys,
                    configuration = settings.Values
                });
            }
            result["shipping"] = items;
        }

        if (cat is "all" or "tax")
        {
            var mgr = serviceProvider.GetService<ITaxProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            var items = new List<object>();
            foreach (var p in list.Where(x => x.Setting != null))
            {
                var fields = (await p.Provider.GetConfigurationFieldsAsync(ct)).ToList();
                var settings = CreateSettingsView(p.Setting!, fields, protector, storeContext);
                items.Add(new
                {
                    id = p.Setting!.Id,
                    alias = p.Metadata.Alias,
                    displayName = p.Metadata.DisplayName,
                    isActive = p.IsActive,
                    usesGlobalSettings = settings.UsesGlobal,
                    globalSettingKeys = settings.GlobalKeys,
                    configuration = settings.Values
                });
            }
            result["tax"] = items;
        }

        if (cat is "all" or "fulfilment")
        {
            var mgr = serviceProvider.GetService<IFulfilmentProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            var items = new List<object>();
            foreach (var p in list.Where(x => x.Configuration != null))
            {
                var fields = (await p.Provider.GetConfigurationFieldsAsync(ct)).ToList();
                var settings = CreateSettingsView(p.Configuration!, fields, protector, storeContext);
                items.Add(new
                {
                    id = p.Configuration!.Id,
                    alias = p.Metadata.Key,
                    displayName = p.DisplayName,
                    isEnabled = p.IsEnabled,
                    usesGlobalSettings = settings.UsesGlobal,
                    globalSettingKeys = settings.GlobalKeys,
                    configuration = settings.Values
                });
            }
            result["fulfilment"] = items;
        }

        if (cat is "all" or "exchange-rate")
        {
            var mgr = serviceProvider.GetService<IExchangeRateProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            var items = new List<object>();
            foreach (var p in list.Where(x => x.Setting != null))
            {
                var fields = (await p.Provider.GetConfigurationFieldsAsync(ct)).ToList();
                var settings = CreateSettingsView(p.Setting!, fields, protector, storeContext);
                items.Add(new
                {
                    id = p.Setting!.Id,
                    alias = p.Metadata.Alias,
                    displayName = p.Metadata.DisplayName,
                    isActive = p.IsActive,
                    usesGlobalSettings = settings.UsesGlobal,
                    globalSettingKeys = settings.GlobalKeys,
                    configuration = settings.Values
                });
            }
            result["exchangeRate"] = items;
        }

        if (cat is "all" or "address-lookup")
        {
            var mgr = serviceProvider.GetService<IAddressLookupProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            var items = new List<object>();
            foreach (var p in list.Where(x => x.Setting != null))
            {
                var fields = (await p.Provider.GetConfigurationFieldsAsync(ct)).ToList();
                var settings = CreateSettingsView(p.Setting!, fields, protector, storeContext);
                items.Add(new
                {
                    id = p.Setting!.Id,
                    alias = p.Metadata.Alias,
                    displayName = p.Metadata.DisplayName,
                    isActive = p.IsActive,
                    usesGlobalSettings = settings.UsesGlobal,
                    globalSettingKeys = settings.GlobalKeys,
                    configuration = settings.Values
                });
            }
            result["addressLookup"] = items;
        }

        if (cat is "all" or "search")
        {
            var mgr = serviceProvider.GetService<ISearchProviderManager>();
            var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
            var items = new List<object>();
            foreach (var p in list.Where(x => x.IsActive || x.Configuration.Count > 0))
            {
                var sensitiveKeys = new HashSet<string>(
                    p.ConfigurationFields.Where(f => f.IsSensitive).Select(f => f.Key),
                    StringComparer.OrdinalIgnoreCase);
                var masked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, val) in p.Configuration)
                {
                    if (string.IsNullOrEmpty(val))
                    {
                        masked[key] = string.Empty;
                        continue;
                    }

                    masked[key] = sensitiveKeys.Contains(key) || LooksLikeSensitiveKeyName(key) || McpOutputFilter.ContainsSecretPattern(val)
                        ? ProviderSettingsMaskingHelper.SensitiveMask
                        : val;
                }

                // Search has no store settings: every store shares these values.
                var isGlobalHidden = ProviderConfigurationView.HidesGlobalValues(storeContext);
                items.Add(new
                {
                    alias = p.Key,
                    displayName = p.DisplayName,
                    isActive = p.IsActive,
                    supportsFacets = p.SupportsFacets,
                    supportsSuggestions = p.SupportsSuggestions,
                    usesGlobalSettings = isGlobalHidden,
                    globalSettingKeys = isGlobalHidden
                        ? masked.Where(kvp => !string.IsNullOrWhiteSpace(kvp.Value)).Select(kvp => kvp.Key).ToList()
                        : [],
                    configuration = isGlobalHidden ? [] : masked
                });
            }
            result["search"] = items;
        }

        return new
        {
            category = cat,
            securityNote = "All sensitive provider credentials are masked.",
            configured = result
        };
    }

    public async Task<(bool Found, object? Details, IReadOnlyList<ProviderConfigurationField> Fields, string? ErrorMessage)> GetProviderFieldsAsync(
        string category,
        string alias,
        string baseUrl,
        CancellationToken ct = default)
    {
        var cat = NormalizeCategory(category);
        var normalizedAlias = alias?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedAlias))
        {
            return (false, null, [], "Provider alias is required.");
        }

        IEnumerable<ProviderConfigurationField>? fields = null;
        string? displayName = null;
        string? setupInstructions = null;
        string? webhookUrl = null;
        var cleanBase = baseUrl.TrimEnd('/');

        switch (cat)
        {
            case "payment":
            {
                var mgr = serviceProvider.GetService<IPaymentProviderManager>();
                var p = mgr != null ? await mgr.GetProviderAsync(normalizedAlias, requireEnabled: false, ct) : null;
                if (p != null)
                {
                    displayName = p.Metadata.DisplayName;
                    setupInstructions = p.Metadata.SetupInstructions;
                    fields = await p.Provider.GetConfigurationFieldsAsync(ct);
                    webhookUrl = $"{cleanBase}/umbraco/merchello/webhooks/payments/{Uri.EscapeDataString(p.Metadata.Alias)}";
                }
                break;
            }
            case "shipping":
            {
                var mgr = serviceProvider.GetService<IShippingProviderManager>();
                var p = mgr != null ? await mgr.GetProviderAsync(normalizedAlias, requireEnabled: false, ct) : null;
                if (p != null)
                {
                    displayName = p.Metadata.DisplayName;
                    setupInstructions = p.Metadata.SetupInstructions;
                    fields = await p.Provider.GetConfigurationFieldsAsync(ct);
                }
                break;
            }
            case "tax":
            {
                var mgr = serviceProvider.GetService<ITaxProviderManager>();
                var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
                var p = list.FirstOrDefault(x => x.Metadata.Alias.Equals(normalizedAlias, StringComparison.OrdinalIgnoreCase));
                if (p != null)
                {
                    displayName = p.Metadata.DisplayName;
                    setupInstructions = p.Metadata.SetupInstructions;
                    fields = await p.Provider.GetConfigurationFieldsAsync(ct);
                }
                break;
            }
            case "fulfilment":
            {
                var mgr = serviceProvider.GetService<IFulfilmentProviderManager>();
                var p = mgr != null ? await mgr.GetProviderAsync(normalizedAlias, requireEnabled: false, ct) : null;
                if (p != null)
                {
                    displayName = p.Metadata.DisplayName;
                    setupInstructions = p.Metadata.SetupInstructions;
                    fields = await p.Provider.GetConfigurationFieldsAsync(ct);
                    webhookUrl = $"{cleanBase}/umbraco/merchello/webhooks/fulfilment/{Uri.EscapeDataString(p.Metadata.Key)}";
                }
                break;
            }
            case "exchange-rate":
            {
                var mgr = serviceProvider.GetService<IExchangeRateProviderManager>();
                var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
                var p = list.FirstOrDefault(x => x.Metadata.Alias.Equals(normalizedAlias, StringComparison.OrdinalIgnoreCase));
                if (p != null)
                {
                    displayName = p.Metadata.DisplayName;
                    fields = await p.Provider.GetConfigurationFieldsAsync(ct);
                }
                break;
            }
            case "address-lookup":
            {
                var mgr = serviceProvider.GetService<IAddressLookupProviderManager>();
                var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
                var p = list.FirstOrDefault(x => x.Metadata.Alias.Equals(normalizedAlias, StringComparison.OrdinalIgnoreCase));
                if (p != null)
                {
                    displayName = p.Metadata.DisplayName;
                    setupInstructions = p.Metadata.SetupInstructions;
                    fields = await p.Provider.GetConfigurationFieldsAsync(ct);
                }
                break;
            }
            case "search":
            {
                var mgr = serviceProvider.GetService<ISearchProviderManager>();
                var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
                var p = list.FirstOrDefault(x => x.Key.Equals(normalizedAlias, StringComparison.OrdinalIgnoreCase));
                if (p != null)
                {
                    displayName = p.DisplayName;
                    fields = p.ConfigurationFields.Select(f => new ProviderConfigurationField
                    {
                        Key = f.Key,
                        Label = f.Label,
                        Description = f.Description,
                        FieldType = Enum.TryParse<ConfigurationFieldType>(f.FieldType, ignoreCase: true, out var parsedType)
                            ? parsedType
                            : ConfigurationFieldType.Text,
                        IsRequired = f.IsRequired,
                        IsSensitive = f.IsSensitive,
                        DefaultValue = f.DefaultValue
                    }).ToList();
                }
                break;
            }
            default:
                return (false, null, [], $"Unsupported provider category '{category}'. Use payment, shipping, tax, fulfilment, exchange-rate, address-lookup, or search.");
        }

        if (fields == null)
        {
            return (false, null, [], $"Provider '{normalizedAlias}' was not found in category '{cat}'.");
        }

        var fieldList = fields.ToList();
        var details = new
        {
            category = cat,
            alias = normalizedAlias,
            displayName,
            webhookUrl,
            setupInstructions,
            securityNote = cat == "search" ? SearchProviderNotice : SensitiveNotice,
            fields = fieldList.Select(f => new
            {
                key = f.Key,
                label = f.Label,
                description = f.Description,
                fieldType = f.FieldType.ToString(),
                isRequired = f.IsRequired,
                isSensitive = f.IsSensitive,
                defaultValue = f.IsSensitive ? null : f.DefaultValue,
                placeholder = f.IsSensitive ? null : f.Placeholder,
                options = f.Options?.Select(o => new { o.Value, o.Label }).ToList()
            }).ToList()
        };

        return (true, details, fieldList, null);
    }

    /// <summary>
    /// The settings a tool may show, by the same rule as the backoffice: in a store that uses the global settings, only
    /// the names of the filled-in fields.
    /// </summary>
    private static (bool UsesGlobal, List<string> GlobalKeys, Dictionary<string, string> Values) CreateSettingsView(
        ProviderConfiguration setting,
        IReadOnlyList<ProviderConfigurationField> fields,
        IProviderSettingsProtector? protector,
        IStoreContext? storeContext)
    {
        var view = ProviderConfigurationView.Create(
            setting,
            ReadSettings(setting.SettingsJson, protector),
            fields,
            storeContext);
        var masked = view.Configuration ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Defense-in-depth: also mask any key whose name looks sensitive OR whose value matches a secret pattern
        foreach (var key in masked.Keys.ToList())
        {
            var val = masked[key];
            if (string.IsNullOrEmpty(val) || val == ProviderSettingsMaskingHelper.SensitiveMask)
            {
                continue;
            }

            if (LooksLikeSensitiveKeyName(key) || McpOutputFilter.ContainsSecretPattern(val))
            {
                masked[key] = ProviderSettingsMaskingHelper.SensitiveMask;
            }
        }

        return (view.UsesGlobalConfiguration, view.UsesGlobalConfiguration ? view.GlobalConfigurationKeys : [], masked);
    }

    private static Dictionary<string, string> ReadSettings(string? settingsJson, IProviderSettingsProtector? protector)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return [];
        }

        if (protector != null && protector.IsProtected(settingsJson))
        {
            try
            {
                settingsJson = protector.Unprotect(settingsJson);
            }
            catch
            {
                // If decryption fails in a test/migrated context, return empty rather than leaking raw ciphertext
                return [];
            }
        }

        return ProviderSettingsMaskingHelper.ParseSettingsAsStrings(settingsJson);
    }

    internal static bool LooksLikeSensitiveKeyName(string key) =>
        key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("api_key", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("privatekey", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("private_key", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("clientsecret", StringComparison.OrdinalIgnoreCase) ||
        key.Contains("token", StringComparison.OrdinalIgnoreCase);

    internal static string NormalizeCategory(string? category) =>
        string.IsNullOrWhiteSpace(category)
            ? "all"
            : category.Trim().ToLowerInvariant() switch
            {
                "payments" => "payment",
                "fulfillment" => "fulfilment",
                "exchangerate" or "exchange_rate" or "exchange-rates" => "exchange-rate",
                "addresslookup" or "address_lookup" => "address-lookup",
                "search-providers" or "search_provider" => "search",
                var other => other
            };
}
