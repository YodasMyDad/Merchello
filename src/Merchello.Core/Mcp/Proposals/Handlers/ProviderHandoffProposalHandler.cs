using System.Text.Json;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class ProviderHandoffProposalHandler(
    IMcpProviderInspectorService providerInspector,
    IServiceProvider serviceProvider) : IMcpProposalHandler, IMcpProviderHandoffCompleter
{
    private const string ZeroSecretError =
        "Never pass API keys, passwords, private keys, or secrets through chat. Omit sensitive fields — Merchello will generate a secure Backoffice handoff link where the merchant enters them directly.";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public McpActionKind ActionKind => McpActionKind.ProviderHandoff;

    public McpProposalMode Mode => McpProposalMode.ProviderSecretHandoff;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Providers.Manage];

    public bool RequiresTypedConfirm => true;

    public bool RequiresGlobalResourceAuthorization(JsonElement payload, IStoreContext? storeContext) =>
        ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext) == null;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => "SAVE PROVIDER";

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var result = new CrudResult<McpStagedProposalData>();
        ProviderHandoffPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<ProviderHandoffPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid provider handoff arguments: {ex.Message}");
            return result;
        }

        if (payload == null)
        {
            result.AddErrorMessage("Provider handoff arguments are required.");
            return result;
        }

        var category = McpProviderInspectorService.NormalizeCategory(payload.Category);
        if (category is not ("payment" or "shipping" or "tax" or "fulfilment" or "exchange-rate" or "address-lookup"))
        {
            result.AddErrorMessage("category must be one of: payment, shipping, tax, fulfilment, exchange-rate, address-lookup.");
            return result;
        }

        var alias = payload.Alias?.Trim();
        if (string.IsNullOrWhiteSpace(alias))
        {
            result.AddErrorMessage("alias is required.");
            return result;
        }

        var (found, _, fields, errorMessage) = await providerInspector.GetProviderFieldsAsync(category, alias, context.BaseUrl, ct);
        if (!found)
        {
            result.AddErrorMessage(errorMessage ?? $"Provider '{alias}' was not found in category '{category}'.");
            return result;
        }

        var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
        var sanitizedConfig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // HARD SECURITY CHECK: Reject any sensitive key name or secret-looking value on input!
        if (payload.Configuration != null)
        {
            foreach (var kvp in payload.Configuration)
            {
                var key = kvp.Key?.Trim() ?? string.Empty;
                var val = kvp.Value ?? string.Empty;

                if (sensitiveKeys.Contains(key) ||
                    McpProviderInspectorService.LooksLikeSensitiveKeyName(key) ||
                    McpOutputFilter.ContainsSecretPattern(val))
                {
                    result.AddErrorMessage(ZeroSecretError);
                    return result;
                }

                sanitizedConfig[key] = val;
            }
        }

        // Only keys the provider declares may be staged (same filter as the backoffice provider controllers)
        var declaredConfig = ProviderSettingsMaskingHelper.FilterToDeclaredKeys(sanitizedConfig, fields);
        var ignoredKeys = sanitizedConfig.Keys
            .Where(k => !declaredConfig.ContainsKey(k))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
        sanitizedConfig = declaredConfig;

        var existingState = await InspectExistingProviderAsync(category, alias, ct);
        var isNewConfiguration = !existingState.IsConfigured;

        // Force Test Mode = true when creating a new payment provider so live billing can never be silently flipped on
        var effectiveTestMode = category == "payment"
            ? (isNewConfiguration ? true : (payload.IsTestMode ?? existingState.IsTestMode ?? true))
            : (bool?)null;

        var cleanBase = context.BaseUrl.TrimEnd('/');
        string? webhookUrl = category switch
        {
            "payment" => $"{cleanBase}/umbraco/merchello/webhooks/payments/{Uri.EscapeDataString(existingState.CanonicalAlias ?? alias)}",
            "fulfilment" => $"{cleanBase}/umbraco/merchello/webhooks/fulfilment/{Uri.EscapeDataString(existingState.CanonicalAlias ?? alias)}",
            _ => null
        };

        var normalizedPayload = new ProviderHandoffPayload
        {
            Category = category,
            Alias = existingState.CanonicalAlias ?? alias,
            DisplayName = !string.IsNullOrWhiteSpace(payload.DisplayName)
                ? payload.DisplayName.Trim()
                : (existingState.DisplayName ?? alias),
            IsTestMode = effectiveTestMode,
            IsVaultingEnabled = payload.IsVaultingEnabled,
            EnableAfterSave = payload.EnableAfterSave ?? true,
            Configuration = sanitizedConfig
        };

        var sensitiveFieldSpecs = fields
            .Where(f => f.IsSensitive || McpProviderInspectorService.LooksLikeSensitiveKeyName(f.Key))
            .Select(f => new Dictionary<string, object?>
            {
                ["key"] = f.Key,
                ["label"] = f.Label,
                ["description"] = f.Description,
                ["isRequired"] = f.IsRequired,
                ["fieldType"] = f.FieldType.ToString()
            })
            .ToList();

        var changes = new List<McpProposalChangeItem>
        {
            new()
            {
                Entity = $"Provider:{category}",
                Field = normalizedPayload.Alias,
                Operation = isNewConfiguration ? "create" : "update",
                OldValue = existingState.IsConfigured ? $"Configured (Enabled={existingState.IsEnabled})" : "Not configured",
                NewValue = $"DisplayName={normalizedPayload.DisplayName}, EnableAfterSave={normalizedPayload.EnableAfterSave}" +
                        (effectiveTestMode.HasValue ? $", IsTestMode={effectiveTestMode.Value}" : string.Empty)
            }
        };

        foreach (var kvp in sanitizedConfig.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = $"ProviderConfig:{normalizedPayload.Alias}",
                Field = kvp.Key,
                Operation = "set",
                NewValue = kvp.Value
            });
        }

        var warnings = new List<string>();
        if (category == "payment" && isNewConfiguration && payload.IsTestMode == false)
        {
            warnings.Add("New payment providers are forced into Test Mode for safety. You can switch to Live Mode in Backoffice after verifying test transactions.");
        }

        if (sensitiveFieldSpecs.Count > 0)
        {
            warnings.Add($"You will enter {sensitiveFieldSpecs.Count} sensitive credential field(s) directly inside Umbraco Backoffice — never in AI chat.");
        }

        if (ignoredKeys.Count > 0)
        {
            warnings.Add($"Ignored configuration key(s) not declared by this provider: {string.Join(", ", ignoredKeys)}.");
        }

        var payloadJson = JsonSerializer.Serialize(normalizedPayload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var targetIds = new List<string> { $"provider:{category}:{normalizedPayload.Alias}" };
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            Warnings = warnings,
            AffectedCount = 1,
            Metadata = new Dictionary<string, object?>
            {
                ["category"] = category,
                ["alias"] = normalizedPayload.Alias,
                ["displayName"] = normalizedPayload.DisplayName,
                ["isNew"] = isNewConfiguration,
                ["isTestMode"] = effectiveTestMode,
                ["enableAfterSave"] = normalizedPayload.EnableAfterSave,
                ["webhookUrl"] = webhookUrl,
                ["sensitiveFields"] = sensitiveFieldSpecs,
                ["nonSensitiveConfiguration"] = sanitizedConfig
            }
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = $"Secure Provider Handoff: {normalizedPayload.DisplayName}",
            Summary = $"Prepare non-sensitive configuration for {category} provider '{normalizedPayload.Alias}' and enter secret credentials securely in Backoffice.",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = targetIds,
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = RequiresTypedConfirm,
            ConfirmationPhrase = BuildConfirmationPhrase(preview),
            RequiredPermissions = RequiredPermissions,
            ReviewPath = "/umbraco/section/merchello/workspace/merchello-providers/edit/providers?mcpHandoff={proposalId}"
        };

        return result;
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        var category = payload.TryGetProperty("category", out var c) ? c.GetString() ?? string.Empty : string.Empty;
        var alias = payload.TryGetProperty("alias", out var a) ? a.GetString() ?? string.Empty : string.Empty;
        var state = await InspectExistingProviderAsync(category, alias, ct);

        var canonical = JsonSerializer.Serialize(new
        {
            category,
            alias = state.CanonicalAlias ?? alias,
            state.IsConfigured,
            state.ConfigurationId,
            state.IsEnabled,
            state.IsTestMode,
            state.UpdateDateUtc
        }, JsonOptions);

        return McpCryptoHelper.ComputeSha256Hex(canonical);
    }

    public Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        result.AddErrorMessage("Provider handoff proposals must be completed via CompleteProviderHandoffAsync.");
        return Task.FromResult(result);
    }

    public async Task<CrudResult<object>> CompleteHandoffAsync(
        McpActionProposal proposal,
        IReadOnlyDictionary<string, string> secretFields,
        bool? enableAfterSave,
        bool? isTestModeOverride,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<ProviderHandoffPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid provider handoff payload.");
            return result;
        }

        var category = McpProviderInspectorService.NormalizeCategory(payload.Category);
        var alias = payload.Alias.Trim();
        var (found, _, fields, errorMessage) = await providerInspector.GetProviderFieldsAsync(category, alias, context.BaseUrl, ct);
        if (!found)
        {
            result.AddErrorMessage(errorMessage ?? $"Provider '{alias}' not found.");
            return result;
        }

        var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
        var combinedInput = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (payload.Configuration != null)
        {
            foreach (var kvp in payload.Configuration)
            {
                combinedInput[kvp.Key] = kvp.Value;
            }
        }

        var secretKeysProvided = new List<string>();
        foreach (var kvp in secretFields)
        {
            if (string.IsNullOrWhiteSpace(kvp.Key) || string.IsNullOrWhiteSpace(kvp.Value))
            {
                continue;
            }

            combinedInput[kvp.Key.Trim()] = kvp.Value;
            secretKeysProvided.Add(kvp.Key.Trim());
        }

        // Re-apply the declared-key filter at completion (covers proposals staged before the filter existed)
        combinedInput = ProviderSettingsMaskingHelper.FilterToDeclaredKeys(combinedInput, fields);
        secretKeysProvided.RemoveAll(k => !combinedInput.ContainsKey(k));

        var shouldEnable = enableAfterSave ?? payload.EnableAfterSave ?? true;

        switch (category)
        {
            case "payment":
                return await SavePaymentProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, isTestModeOverride, secretKeysProvided, ct);
            case "shipping":
                return await SaveShippingProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, secretKeysProvided, ct);
            case "fulfilment":
                return await SaveFulfilmentProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, secretKeysProvided, ct);
            case "tax":
                return await SaveTaxProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, secretKeysProvided, ct);
            case "exchange-rate":
                return await SaveExchangeRateProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, secretKeysProvided, ct);
            case "address-lookup":
                return await SaveAddressLookupProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, secretKeysProvided, ct);
            default:
                result.AddErrorMessage($"Unsupported provider category '{category}'.");
                return result;
        }
    }

    private async Task<CrudResult<object>> SavePaymentProviderAsync(
        ProviderHandoffPayload payload,
        Dictionary<string, string> combinedInput,
        HashSet<string> sensitiveKeys,
        IReadOnlyList<ProviderConfigurationField> fields,
        bool shouldEnable,
        bool? isTestModeOverride,
        List<string> secretKeysProvided,
        CancellationToken ct)
    {
        var result = new CrudResult<object>();
        var mgr = serviceProvider.GetService<IPaymentProviderManager>();
        if (mgr == null)
        {
            result.AddErrorMessage("Payment provider manager is not available.");
            return result;
        }

        var provider = await mgr.GetProviderAsync(payload.Alias, requireEnabled: false, ct);
        if (provider == null)
        {
            result.AddErrorMessage($"Payment provider '{payload.Alias}' not found.");
            return result;
        }

        var existingSettings = (await mgr.GetProviderSettingsAsync(ct)).ToList();
        var existing = existingSettings.FirstOrDefault(s =>
            s.ProviderAlias.Equals(provider.Metadata.Alias, StringComparison.OrdinalIgnoreCase));

        var existingValues = ApplyCredentialCarryOverGuards(
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(existing?.Configuration),
            existing,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (existingValues == null)
        {
            return result;
        }

        var merged = MergeNonSecretAndSecretValues(existingValues, combinedInput, sensitiveKeys);
        ValidateRequiredSensitiveFields(fields, merged, result);
        if (!result.Success)
        {
            return result;
        }

        var setting = existing ?? new PaymentProviderSetting
        {
            ProviderAlias = provider.Metadata.Alias,
            SortOrder = existingSettings.GetNextSortOrder(s => s.SortOrder)
        };

        setting.DisplayName = payload.DisplayName ?? setting.DisplayName ?? provider.Metadata.DisplayName;
        setting.IsEnabled = shouldEnable;
        setting.IsTestMode = isTestModeOverride ?? payload.IsTestMode ?? setting.IsTestMode;
        if (payload.IsVaultingEnabled.HasValue)
        {
            setting.IsVaultingEnabled = provider.Metadata.SupportsVaultedPayments && payload.IsVaultingEnabled.Value;
        }

        setting.Configuration = JsonSerializer.Serialize(merged);
        setting.DateUpdated = DateTime.UtcNow;

        var saveResult = await mgr.SaveProviderSettingAsync(setting, ct);
        if (!saveResult.Success || saveResult.ResultObject == null)
        {
            foreach (var msg in saveResult.Messages)
            {
                result.Messages.Add(msg);
            }

            if (result.Success)
            {
                result.AddErrorMessage("Failed to save payment provider configuration.");
            }

            return result;
        }

        result.ResultObject = new
        {
            saved = true,
            category = "payment",
            alias = provider.Metadata.Alias,
            providerSettingId = saveResult.ResultObject.Id,
            isEnabled = saveResult.ResultObject.IsEnabled,
            isTestMode = saveResult.ResultObject.IsTestMode,
            secretFieldKeysSaved = secretKeysProvided
        };
        return result;
    }

    private async Task<CrudResult<object>> SaveShippingProviderAsync(
        ProviderHandoffPayload payload,
        Dictionary<string, string> combinedInput,
        HashSet<string> sensitiveKeys,
        IReadOnlyList<ProviderConfigurationField> fields,
        bool shouldEnable,
        List<string> secretKeysProvided,
        CancellationToken ct)
    {
        var result = new CrudResult<object>();
        var mgr = serviceProvider.GetService<IShippingProviderManager>();
        if (mgr == null)
        {
            result.AddErrorMessage("Shipping provider manager is not available.");
            return result;
        }

        var provider = await mgr.GetProviderAsync(payload.Alias, requireEnabled: false, ct);
        if (provider == null)
        {
            result.AddErrorMessage($"Shipping provider '{payload.Alias}' not found.");
            return result;
        }

        var allProviders = await mgr.GetProvidersAsync(ct);
        var existing = provider.Configuration;
        var existingValues = ApplyCredentialCarryOverGuards(
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(existing?.SettingsJson),
            existing,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (existingValues == null)
        {
            return result;
        }

        var merged = MergeNonSecretAndSecretValues(existingValues, combinedInput, sensitiveKeys);
        ValidateRequiredSensitiveFields(fields, merged, result);
        if (!result.Success)
        {
            return result;
        }

        var config = new ShippingProviderConfiguration
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            ProviderKey = provider.Metadata.Key,
            DisplayName = payload.DisplayName ?? existing?.DisplayName ?? provider.Metadata.DisplayName,
            IsEnabled = shouldEnable,
            SettingsJson = JsonSerializer.Serialize(merged),
            SortOrder = existing?.SortOrder ?? allProviders.Where(p => p.Configuration != null).GetNextSortOrder(p => p.Configuration!.SortOrder),
            CreateDate = existing?.CreateDate ?? DateTime.UtcNow,
            UpdateDate = DateTime.UtcNow
        };

        var saved = await mgr.SaveConfigurationAsync(config, ct);
        result.ResultObject = new
        {
            saved = true,
            category = "shipping",
            alias = provider.Metadata.Key,
            providerSettingId = saved.Id,
            isEnabled = saved.IsEnabled,
            secretFieldKeysSaved = secretKeysProvided
        };
        return result;
    }

    private async Task<CrudResult<object>> SaveFulfilmentProviderAsync(
        ProviderHandoffPayload payload,
        Dictionary<string, string> combinedInput,
        HashSet<string> sensitiveKeys,
        IReadOnlyList<ProviderConfigurationField> fields,
        bool shouldEnable,
        List<string> secretKeysProvided,
        CancellationToken ct)
    {
        var result = new CrudResult<object>();
        var mgr = serviceProvider.GetService<IFulfilmentProviderManager>();
        if (mgr == null)
        {
            result.AddErrorMessage("Fulfilment provider manager is not available.");
            return result;
        }

        var provider = await mgr.GetProviderAsync(payload.Alias, requireEnabled: false, ct);
        if (provider == null)
        {
            result.AddErrorMessage($"Fulfilment provider '{payload.Alias}' not found.");
            return result;
        }

        var allProviders = await mgr.GetProvidersAsync(ct);
        var existing = provider.Configuration;
        var existingValues = ApplyCredentialCarryOverGuards(
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(existing?.SettingsJson),
            existing,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (existingValues == null)
        {
            return result;
        }

        var merged = MergeNonSecretAndSecretValues(existingValues, combinedInput, sensitiveKeys);
        ValidateRequiredSensitiveFields(fields, merged, result);
        if (!result.Success)
        {
            return result;
        }

        var config = new FulfilmentProviderConfiguration
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            ProviderKey = provider.Metadata.Key,
            DisplayName = payload.DisplayName ?? existing?.DisplayName ?? provider.Metadata.DisplayName,
            IsEnabled = shouldEnable,
            InventorySyncMode = existing?.InventorySyncMode ?? InventorySyncMode.Full,
            SettingsJson = JsonSerializer.Serialize(merged),
            SortOrder = existing?.SortOrder ?? allProviders.Where(p => p.Configuration != null).GetNextSortOrder(p => p.Configuration!.SortOrder),
            CreateDate = existing?.CreateDate ?? DateTime.UtcNow,
            UpdateDate = DateTime.UtcNow
        };

        FulfilmentProviderConfiguration saved;
        try
        {
            saved = await mgr.SaveConfigurationAsync(config, ct);
        }
        catch (FulfilmentAccountInUseException ex)
        {
            result.AddErrorMessage(ex.Message);
            return result;
        }

        result.ResultObject = new
        {
            saved = true,
            category = "fulfilment",
            alias = provider.Metadata.Key,
            providerSettingId = saved.Id,
            isEnabled = saved.IsEnabled,
            secretFieldKeysSaved = secretKeysProvided
        };
        return result;
    }

    private async Task<CrudResult<object>> SaveTaxProviderAsync(
        ProviderHandoffPayload payload,
        Dictionary<string, string> combinedInput,
        HashSet<string> sensitiveKeys,
        IReadOnlyList<ProviderConfigurationField> fields,
        bool shouldEnable,
        List<string> secretKeysProvided,
        CancellationToken ct)
    {
        var result = new CrudResult<object>();
        var mgr = serviceProvider.GetService<ITaxProviderManager>();
        if (mgr == null)
        {
            result.AddErrorMessage("Tax provider manager is not available.");
            return result;
        }

        var providers = await mgr.GetProvidersAsync(ct);
        var provider = providers.FirstOrDefault(p => p.Metadata.Alias.Equals(payload.Alias, StringComparison.OrdinalIgnoreCase));
        if (provider == null)
        {
            result.AddErrorMessage($"Tax provider '{payload.Alias}' not found.");
            return result;
        }

        var storedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (provider.Configuration != null)
        {
            foreach (var kvp in provider.Configuration.GetAll())
            {
                storedValues[kvp.Key] = kvp.Value;
            }
        }

        var existingValues = ApplyCredentialCarryOverGuards(
            storedValues,
            provider.Setting,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (existingValues == null)
        {
            return result;
        }

        var merged = MergeNonSecretAndSecretValues(existingValues, combinedInput, sensitiveKeys);
        ValidateRequiredSensitiveFields(fields, merged, result);
        if (!result.Success)
        {
            return result;
        }

        var saved = await mgr.SaveProviderSettingsAsync(provider.Metadata.Alias, merged, ct);
        if (!saved)
        {
            result.AddErrorMessage($"Failed to save settings for tax provider '{provider.Metadata.Alias}'.");
            return result;
        }

        if (shouldEnable)
        {
            await mgr.SetActiveProviderAsync(provider.Metadata.Alias, ct);
        }

        result.ResultObject = new
        {
            saved = true,
            category = "tax",
            alias = provider.Metadata.Alias,
            isActive = shouldEnable,
            secretFieldKeysSaved = secretKeysProvided
        };
        return result;
    }

    private async Task<CrudResult<object>> SaveExchangeRateProviderAsync(
        ProviderHandoffPayload payload,
        Dictionary<string, string> combinedInput,
        HashSet<string> sensitiveKeys,
        IReadOnlyList<ProviderConfigurationField> fields,
        bool shouldEnable,
        List<string> secretKeysProvided,
        CancellationToken ct)
    {
        var result = new CrudResult<object>();
        var mgr = serviceProvider.GetService<IExchangeRateProviderManager>();
        if (mgr == null)
        {
            result.AddErrorMessage("Exchange rate provider manager is not available.");
            return result;
        }

        var providers = await mgr.GetProvidersAsync(ct);
        var provider = providers.FirstOrDefault(p => p.Metadata.Alias.Equals(payload.Alias, StringComparison.OrdinalIgnoreCase));
        if (provider == null)
        {
            result.AddErrorMessage($"Exchange rate provider '{payload.Alias}' not found.");
            return result;
        }

        var existingValues = ApplyCredentialCarryOverGuards(
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(provider.Setting?.SettingsJson),
            provider.Setting,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (existingValues == null)
        {
            return result;
        }

        var merged = MergeNonSecretAndSecretValues(existingValues, combinedInput, sensitiveKeys);
        ValidateRequiredSensitiveFields(fields, merged, result);
        if (!result.Success)
        {
            return result;
        }

        if (string.Equals(provider.Metadata.Alias, "frankfurter", StringComparison.OrdinalIgnoreCase) &&
            merged.TryGetValue(FrankfurterExchangeRateProvider.BaseUrlKey, out var baseUrlRaw))
        {
            merged.Remove(FrankfurterExchangeRateProvider.BaseUrlKey);
            if (!string.IsNullOrWhiteSpace(baseUrlRaw))
            {
                if (!FrankfurterExchangeRateProvider.TryValidateBaseUrl(
                        baseUrlRaw,
                        out var normalizedBaseUrl,
                        out var baseUrlError))
                {
                    result.AddErrorMessage(baseUrlError);
                    return result;
                }

                merged[FrankfurterExchangeRateProvider.BaseUrlKey] = normalizedBaseUrl;
            }
        }

        var saved = await mgr.SaveProviderSettingsAsync(provider.Metadata.Alias, merged, ct);
        if (!saved)
        {
            result.AddErrorMessage($"Failed to save settings for exchange rate provider '{provider.Metadata.Alias}'.");
            return result;
        }

        if (shouldEnable)
        {
            await mgr.SetActiveProviderAsync(provider.Metadata.Alias, ct);
        }

        result.ResultObject = new
        {
            saved = true,
            category = "exchange-rate",
            alias = provider.Metadata.Alias,
            isActive = shouldEnable,
            secretFieldKeysSaved = secretKeysProvided
        };
        return result;
    }

    private async Task<CrudResult<object>> SaveAddressLookupProviderAsync(
        ProviderHandoffPayload payload,
        Dictionary<string, string> combinedInput,
        HashSet<string> sensitiveKeys,
        IReadOnlyList<ProviderConfigurationField> fields,
        bool shouldEnable,
        List<string> secretKeysProvided,
        CancellationToken ct)
    {
        var result = new CrudResult<object>();
        var mgr = serviceProvider.GetService<IAddressLookupProviderManager>();
        if (mgr == null)
        {
            result.AddErrorMessage("Address lookup provider manager is not available.");
            return result;
        }

        var providers = await mgr.GetProvidersAsync(ct);
        var provider = providers.FirstOrDefault(p => p.Metadata.Alias.Equals(payload.Alias, StringComparison.OrdinalIgnoreCase));
        if (provider == null)
        {
            result.AddErrorMessage($"Address lookup provider '{payload.Alias}' not found.");
            return result;
        }

        var existingValues = ApplyCredentialCarryOverGuards(
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(provider.Setting?.SettingsJson),
            provider.Setting,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (existingValues == null)
        {
            return result;
        }

        var merged = MergeNonSecretAndSecretValues(existingValues, combinedInput, sensitiveKeys);
        ValidateRequiredSensitiveFields(fields, merged, result);
        if (!result.Success)
        {
            return result;
        }

        var saved = await mgr.SaveProviderSettingsAsync(provider.Metadata.Alias, merged, ct);
        if (!saved)
        {
            result.AddErrorMessage($"Failed to save settings for address lookup provider '{provider.Metadata.Alias}'.");
            return result;
        }

        if (shouldEnable)
        {
            await mgr.SetActiveProviderAsync(provider.Metadata.Alias, ct);
        }

        result.ResultObject = new
        {
            saved = true,
            category = "address-lookup",
            alias = provider.Metadata.Alias,
            isActive = shouldEnable,
            secretFieldKeysSaved = secretKeysProvided
        };
        return result;
    }

    private static Dictionary<string, string> MergeNonSecretAndSecretValues(
        Dictionary<string, string> existingValues,
        Dictionary<string, string> incomingValues,
        HashSet<string> sensitiveKeys)
    {
        var merged = new Dictionary<string, string>(existingValues, StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in incomingValues)
        {
            if (sensitiveKeys.Contains(kvp.Key) &&
                (string.IsNullOrWhiteSpace(kvp.Value) || kvp.Value == ProviderSettingsMaskingHelper.SensitiveMask))
            {
                continue;
            }

            merged[kvp.Key] = kvp.Value;
        }

        return merged;
    }

    /// <summary>
    /// Applies the backoffice provider controllers' secret-redirection guards: global settings are never carried into a
    /// store's own set, nor stored credentials to a changed connection target. In the second case every stored credential
    /// must be re-entered and the merge starts from the stored non-credential values only.
    /// Returns null (with an error on <paramref name="result"/>) when something required was not entered.
    /// </summary>
    private Dictionary<string, string>? ApplyCredentialCarryOverGuards(
        Dictionary<string, string> existingValues,
        ProviderConfiguration? existing,
        Dictionary<string, string> incomingValues,
        IReadOnlyList<ProviderConfigurationField> fields,
        HashSet<string> sensitiveKeys,
        CrudResult<object> result)
    {
        // A store has a complete set of its own or uses the global one. Same rule and same refusal as the provider pages.
        if (ProviderStoreScopeHelper.ResolveTargetStoreId(serviceProvider.GetService<IStoreContext>()).HasValue)
        {
            var hasOwnSet = existing is { StoreId: not null, UsesGlobalConfiguration: false, HasUnreadableConfiguration: false };
            Dictionary<string, string> ownValues = hasOwnSet ? existingValues : new(StringComparer.OrdinalIgnoreCase);
            var missing = ProviderCredentialResolver.GetMissingRequiredFields(
                MergeNonSecretAndSecretValues(ownValues, incomingValues, sensitiveKeys), fields);
            if (missing.Count > 0)
            {
                result.AddErrorMessage(ProviderConfigurationChange.IncompleteMessage(missing));
                return null;
            }

            if (!hasOwnSet)
            {
                return ownValues;
            }
        }

        var targetChanged = ProviderSettingsMaskingHelper.HasConnectionTargetChanged(incomingValues, existingValues, fields);
        if (!targetChanged)
        {
            return existingValues;
        }

        bool IsCredentialKey(string key) =>
            sensitiveKeys.Contains(key) || McpProviderInspectorService.LooksLikeSensitiveKeyName(key);

        var notReEntered = fields
            .Where(f => !string.IsNullOrWhiteSpace(f.Key) && IsCredentialKey(f.Key))
            .Where(f => existingValues.TryGetValue(f.Key, out var stored) && !string.IsNullOrEmpty(stored))
            .Where(f => !incomingValues.TryGetValue(f.Key, out var entered) ||
                        string.IsNullOrWhiteSpace(entered) ||
                        ProviderSettingsMaskingHelper.IsMaskedValue(entered))
            .Select(f => $"{f.Label} ({f.Key})")
            .ToList();

        if (notReEntered.Count > 0)
        {
            result.AddErrorMessage(
                "Credentials must be re-entered when changing the provider target host or endpoint URL. " +
                $"Re-enter: {string.Join(", ", notReEntered)}.");
            return null;
        }

        return existingValues
            .Where(kvp => !IsCredentialKey(kvp.Key))
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static void ValidateRequiredSensitiveFields(
        IReadOnlyList<ProviderConfigurationField> fields,
        Dictionary<string, string> merged,
        CrudResult<object> result)
    {
        foreach (var field in fields.Where(f => f.IsRequired && f.IsSensitive))
        {
            if (!merged.TryGetValue(field.Key, out var value) || string.IsNullOrWhiteSpace(value))
            {
                result.AddErrorMessage($"Required sensitive field '{field.Label}' ({field.Key}) must be provided.");
            }
        }
    }

    private async Task<ExistingProviderState> InspectExistingProviderAsync(
        string category,
        string alias,
        CancellationToken ct)
    {
        switch (category)
        {
            case "payment":
            {
                var mgr = serviceProvider.GetService<IPaymentProviderManager>();
                var p = mgr != null ? await mgr.GetProviderAsync(alias, requireEnabled: false, ct) : null;
                return new ExistingProviderState(
                    p?.Setting != null,
                    p?.Setting?.Id,
                    p?.Metadata.Alias,
                    p?.DisplayName,
                    p?.IsEnabled ?? false,
                    p?.Setting?.IsTestMode,
                    p?.Setting?.DateUpdated);
            }
            case "shipping":
            {
                var mgr = serviceProvider.GetService<IShippingProviderManager>();
                var p = mgr != null ? await mgr.GetProviderAsync(alias, requireEnabled: false, ct) : null;
                return new ExistingProviderState(
                    p?.Configuration != null,
                    p?.Configuration?.Id,
                    p?.Metadata.Key,
                    p?.DisplayName,
                    p?.IsEnabled ?? false,
                    null,
                    p?.Configuration?.UpdateDate);
            }
            case "fulfilment":
            {
                var mgr = serviceProvider.GetService<IFulfilmentProviderManager>();
                var p = mgr != null ? await mgr.GetProviderAsync(alias, requireEnabled: false, ct) : null;
                return new ExistingProviderState(
                    p?.Configuration != null,
                    p?.Configuration?.Id,
                    p?.Metadata.Key,
                    p?.DisplayName,
                    p?.IsEnabled ?? false,
                    null,
                    p?.Configuration?.UpdateDate);
            }
            case "tax":
            {
                var mgr = serviceProvider.GetService<ITaxProviderManager>();
                var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
                var p = list.FirstOrDefault(x => x.Metadata.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));
                return new ExistingProviderState(
                    p?.Setting != null,
                    p?.Setting?.Id,
                    p?.Metadata.Alias,
                    p?.Metadata.DisplayName,
                    p?.IsActive ?? false,
                    null,
                    p?.Setting?.UpdateDate);
            }
            case "exchange-rate":
            {
                var mgr = serviceProvider.GetService<IExchangeRateProviderManager>();
                var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
                var p = list.FirstOrDefault(x => x.Metadata.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));
                return new ExistingProviderState(
                    p?.Setting != null,
                    p?.Setting?.Id,
                    p?.Metadata.Alias,
                    p?.Metadata.DisplayName,
                    p?.IsActive ?? false,
                    null,
                    p?.Setting?.UpdateDate);
            }
            case "address-lookup":
            {
                var mgr = serviceProvider.GetService<IAddressLookupProviderManager>();
                var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
                var p = list.FirstOrDefault(x => x.Metadata.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));
                return new ExistingProviderState(
                    p?.Setting != null,
                    p?.Setting?.Id,
                    p?.Metadata.Alias,
                    p?.Metadata.DisplayName,
                    p?.IsActive ?? false,
                    null,
                    p?.Setting?.UpdateDate);
            }
            default:
                return new ExistingProviderState(false, null, alias, alias, false, null, null);
        }
    }

    private sealed record ExistingProviderState(
        bool IsConfigured,
        Guid? ConfigurationId,
        string? CanonicalAlias,
        string? DisplayName,
        bool IsEnabled,
        bool? IsTestMode,
        DateTime? UpdateDateUtc);

    private sealed class ProviderHandoffPayload
    {
        public string Category { get; set; } = string.Empty;
        public string Alias { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public bool? IsTestMode { get; set; }
        public bool? IsVaultingEnabled { get; set; }
        public bool? EnableAfterSave { get; set; }
        public Dictionary<string, string>? Configuration { get; set; }
    }
}
