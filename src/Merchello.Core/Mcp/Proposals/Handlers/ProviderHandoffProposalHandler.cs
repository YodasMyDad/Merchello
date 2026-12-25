using System.Text.Json;
using System.Text.Json.Nodes;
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

    private const string TestModeOfOtherCredentialsMessage =
        "Test mode belongs to the credentials. Enter this store's own credentials to change it.";

    private const string RealPaymentsStopMessage =
        "This store takes real payments with this provider now. In test mode it takes only test payments: shoppers still see the payment methods, but no real card is charged. You can still switch to Live Mode below before you save.";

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
        if (!McpProposalArguments<ProviderHandoffPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        var payload = args.Value;
        var category = McpProviderInspectorService.NormalizeCategory(payload.Category);
        if (category is not ("payment" or "shipping" or "tax" or "fulfilment" or "exchange-rate" or "address-lookup"))
        {
            return McpProposalResult.Rejected("category must be one of: payment, shipping, tax, fulfilment, exchange-rate, address-lookup.");
        }

        if (string.IsNullOrWhiteSpace(payload.Alias))
        {
            return McpProposalResult.Rejected("alias is required.");
        }

        var (found, _, fields, errorMessage) = await providerInspector.GetProviderFieldsAsync(category, payload.Alias, context.BaseUrl, ct);
        if (!found)
        {
            return McpProposalResult.Rejected(errorMessage ?? $"Provider {McpProposalText.Quote(payload.Alias)} was not found in category {McpProposalText.Quote(category)}.");
        }

        var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
        var configuration = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // HARD SECURITY CHECK: Reject any sensitive key name or secret-looking value on input!
        foreach (var (rawKey, value) in payload.Configuration ?? [])
        {
            var key = rawKey.Trim();
            if (sensitiveKeys.Contains(key) ||
                McpProviderInspectorService.LooksLikeSensitiveKeyName(key) ||
                McpOutputFilter.ContainsSecretPattern(value ?? string.Empty))
            {
                return McpProposalResult.Rejected(ZeroSecretError);
            }

            configuration[key] = value ?? string.Empty;
        }

        // Only keys the provider declares may be staged (same filter as the backoffice provider controllers)
        var declaredConfiguration = ProviderSettingsMaskingHelper.FilterToDeclaredKeys(configuration, fields);
        var ignoredKeys = configuration.Keys
            .Where(k => !declaredConfiguration.ContainsKey(k))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (IsFrankfurter(category, payload.Alias) &&
            declaredConfiguration.TryGetValue(FrankfurterExchangeRateProvider.BaseUrlKey, out var baseUrl) &&
            baseUrl.Length > 0)
        {
            if (!FrankfurterExchangeRateProvider.TryValidateBaseUrl(baseUrl, out var normalizedBaseUrl, out var baseUrlError))
            {
                return McpProposalResult.Rejected(baseUrlError);
            }

            declaredConfiguration[FrankfurterExchangeRateProvider.BaseUrlKey] = normalizedBaseUrl;
        }

        var existing = await InspectExistingProviderAsync(category, payload.Alias, ct);
        var alias = existing.CanonicalAlias ?? payload.Alias;
        var getsOwnSet = GetsOwnSet(existing, declaredConfiguration.Count, fields);
        var isNewConfiguration = !existing.IsConfigured;
        var fieldsToEnter = GetFieldsToEnter(fields, GetFilledInKeys(declaredConfiguration!), getsOwnSet);
        var warnings = new List<string>();
        if (await DescribeSettingsAfterSaveAsync(existing.Source, getsOwnSet, fieldsToEnter.Count > 0, ct) is { } settingsAfterSave)
        {
            warnings.Add(settingsAfterSave);
        }

        // The payload has only what will be saved: what was sent, and for a new configuration also its defaults
        var change = new JsonObject { ["category"] = category, ["alias"] = alias };
        if (category is "payment" or "shipping" or "fulfilment")
        {
            if (payload.DisplayName != null || isNewConfiguration)
            {
                change["displayName"] = payload.DisplayName ?? existing.DisplayName ?? alias;
            }
        }
        else if (args.Has("displayName"))
        {
            args.Ignored.Add("'displayName' is not used by this kind of provider and was not applied.");
        }

        if (category == "payment")
        {
            // Force Test Mode = true when creating a new payment provider so live billing can never be silently flipped on
            // The test mode belongs to the credentials, so a store with new ones of its own does not take over the global mode.
            if (isNewConfiguration || getsOwnSet)
            {
                change["isTestMode"] = true;
                if (payload.IsTestMode == false)
                {
                    warnings.Add("New payment providers are forced into Test Mode for safety. You can switch to Live Mode in Backoffice after verifying test transactions.");
                }
            }
            else if (payload.IsTestMode.HasValue)
            {
                if (existing.Source == SettingsSource.Global && payload.IsTestMode != existing.IsTestMode)
                {
                    return McpProposalResult.Rejected(TestModeOfOtherCredentialsMessage);
                }

                change["isTestMode"] = payload.IsTestMode;
            }

            if (payload.IsVaultingEnabled == true && !existing.SupportsVaulting)
            {
                args.Ignored.Add("'isVaultingEnabled' was not applied, because this provider cannot save payment methods.");
            }
            else if (payload.IsVaultingEnabled.HasValue)
            {
                change["isVaultingEnabled"] = payload.IsVaultingEnabled;
            }
        }
        else if (args.Has("isTestMode") || args.Has("isVaultingEnabled"))
        {
            args.Ignored.Add("'isTestMode' and 'isVaultingEnabled' are only for payment providers and were not applied.");
        }

        var enableAfterSave = payload.EnableAfterSave ?? (isNewConfiguration || existing.IsEnabled);
        if (HasSingleActiveProvider(category) && existing.IsEnabled && !enableAfterSave)
        {
            return McpProposalResult.Rejected("This provider is the active one. Activate another provider instead of switching it off.");
        }

        if (payload.EnableAfterSave.HasValue || isNewConfiguration)
        {
            change["enableAfterSave"] = enableAfterSave;
        }

        if (declaredConfiguration.Count > 0)
        {
            var values = new JsonObject();
            foreach (var (key, value) in declaredConfiguration.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                values[key] = value.Length == 0 ? null : value;
            }

            change["configuration"] = values;
        }

        var cleanBase = context.BaseUrl.TrimEnd('/');
        string? webhookUrl = category switch
        {
            "payment" => $"{cleanBase}/umbraco/merchello/webhooks/payments/{Uri.EscapeDataString(alias)}",
            "fulfilment" => $"{cleanBase}/umbraco/merchello/webhooks/fulfilment/{Uri.EscapeDataString(alias)}",
            _ => null
        };

        var fieldSpecs = fieldsToEnter
            .Select(f => new Dictionary<string, object?>
            {
                ["key"] = f.Key,
                ["label"] = f.Label,
                ["description"] = IsCredential(f)
                    ? f.Description
                    : DescribeMissingSetting(f),
                ["isRequired"] = f.IsRequired,
                ["isSensitive"] = IsCredential(f),
                ["fieldType"] = f.FieldType.ToString()
            })
            .ToList();

        var credentialCount = fieldsToEnter.Count(IsCredential);
        if (credentialCount > 0)
        {
            warnings.Add($"You will enter {credentialCount} sensitive credential field(s) directly inside Umbraco Backoffice — never in AI chat.");
        }

        if (ignoredKeys.Count > 0)
        {
            warnings.Add($"The assistant sent settings that this provider does not have, so they were not applied. It called them {McpProposalText.QuoteAll(ignoredKeys, 5, McpProposalText.MaxNameLength)}.");
        }

        // The screen uses this name in its own sentences. A new name from the assistant is only in the list of changes.
        var displayName = existing.DisplayName ?? alias;
        IReadOnlyList<string> targetIds = [$"provider:{category}:{alias}"];
        var payloadJson = McpProposalJson.Serialize(change);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var preview = new McpProposalPreview
        {
            Warnings = warnings,
            Skipped = args.Ignored,
            AffectedCount = 1,
            Metadata = new Dictionary<string, object?>
            {
                ["category"] = category,
                ["alias"] = alias,
                ["displayName"] = displayName,
                ["isNew"] = isNewConfiguration,
                ["isTestMode"] = category == "payment" ? change["isTestMode"]?.GetValue<bool>() ?? existing.IsTestMode ?? true : null,
                // The window warns when this is true and its own switches say test mode
                ["takesRealPayments"] = TakesRealPayments(category, existing, fields),
                ["enableAfterSave"] = enableAfterSave,
                ["webhookUrl"] = webhookUrl,
                ["sensitiveFields"] = fieldSpecs,
                ["nonSensitiveConfiguration"] = declaredConfiguration
            }
        };

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = $"Secure Provider Handoff: {McpProposalText.Quote(displayName)}",
                Summary = $"Prepare non-sensitive configuration for {category} provider {McpProposalText.Quote(alias)} and enter secret credentials securely in Backoffice.",
                PayloadJson = payloadJson,
                Preview = preview,
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = RequiresTypedConfirm,
                ConfirmationPhrase = BuildConfirmationPhrase(preview),
                RequiredPermissions = RequiredPermissions,
                ReviewPath = "/umbraco/section/merchello/workspace/merchello-providers/edit/providers?mcpHandoff={proposalId}"
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        var change = payload.Deserialize<ProviderHandoffPayload>(McpProposalJson.Options)!;
        var existing = await InspectExistingProviderAsync(change.Category, change.Alias, ct);
        if (existing.CanonicalAlias == null)
        {
            return null;
        }

        var current = new JsonObject
        {
            ["category"] = change.Category,
            ["alias"] = change.Alias,
            ["enableAfterSave"] = existing.IsEnabled
        };
        if (existing.IsConfigured)
        {
            current["displayName"] = existing.DisplayName;
            current["isTestMode"] = existing.IsTestMode;
            current["isVaultingEnabled"] = existing.IsVaultingEnabled;
        }

        // Only the keys of the payload. Another value of the set in use stays as it is, and may be a secret. A store that
        // gets a set of its own starts without values: the global ones do not come along and are not shown.
        var (found, _, fields, _) = await providerInspector.GetProviderFieldsAsync(change.Category, change.Alias, string.Empty, ct);
        var configuration = change.Configuration ?? [];
        var getsOwnSet = GetsOwnSet(existing, configuration.Count, found ? fields : []);
        if (!getsOwnSet)
        {
            var stored = new JsonObject();
            foreach (var key in configuration.Keys)
            {
                stored[key] = existing.Values.GetValueOrDefault(key);
            }

            current["configuration"] = stored;
        }

        List<McpProposalChangeItem> effects = [];
        if (getsOwnSet && existing.Source != SettingsSource.None)
        {
            effects.Add(DescribeSwitchToOwnSet($"Provider ({change.Category}): {existing.CanonicalAlias}", existing, GetFilledInKeys(configuration), fields));
        }

        var willBeActive = change.EnableAfterSave ?? existing.IsEnabled;
        if (HasSingleActiveProvider(change.Category) && willBeActive && !existing.IsEnabled && existing.OtherActiveProvider != null)
        {
            effects.Add(new McpProposalChangeItem
            {
                Entity = $"Provider ({change.Category}): {existing.OtherActiveProvider}",
                Field = "IsActive",
                OldValue = "true",
                NewValue = "false",
                Note = "Only one provider of this kind can be active."
            });
        }

        var notes = new Dictionary<string, string>
        {
            ["enableAfterSave"] = "You can still change this below before you save."
        };
        if (change.IsTestMode == true && willBeActive && TakesRealPayments(change.Category, existing, found ? fields : []))
        {
            notes["isTestMode"] = RealPaymentsStopMessage;
        }

        return new McpProposalState
        {
            IsNew = !existing.IsConfigured,
            Current = current,
            EntityLabels = new Dictionary<string, string>
            {
                [string.Empty] = $"Provider ({change.Category}): {existing.CanonicalAlias}",
                ["configuration"] = $"ProviderConfig: {existing.CanonicalAlias}"
            },
            DictionaryPaths = new HashSet<string> { "configuration" },
            Notes = notes,
            Effects = effects
        };
    }

    /// <summary>
    /// Whether the store gets a complete set of its own when this is saved. It uses its own set or the global one, never a
    /// mix. A provider that needs credentials is always handed over with them; any other one only when settings were sent.
    /// </summary>
    private static bool GetsOwnSet(ExistingProviderState existing, int sentSettings, IReadOnlyList<ProviderConfigurationField> fields) =>
        existing.Source is SettingsSource.None or SettingsSource.Global or SettingsSource.Unreadable &&
        (sentSettings > 0 || ProviderCredentialResolver.NeedsCredentials(fields));

    /// <summary>
    /// Whether shoppers are really charged with the set in use. Test mode belongs to the credentials, so a payment provider
    /// without any, such as manual payment, has none.
    /// </summary>
    private static bool TakesRealPayments(
        string category,
        ExistingProviderState existing,
        IReadOnlyList<ProviderConfigurationField> fields) =>
        category == "payment" &&
        existing is { IsConfigured: true, IsEnabled: true, IsTestMode: false } &&
        existing.Source != SettingsSource.Unreadable &&
        fields.Any(f => f.IsRequired || IsCredential(f));

    /// <summary>What the store uses after the save, or null in a shop with one store.</summary>
    private async Task<string?> DescribeSettingsAfterSaveAsync(
        SettingsSource source,
        bool getsOwnSet,
        bool canEnterValues,
        CancellationToken ct)
    {
        if (source != SettingsSource.Shared)
        {
            var text = DescribeSettingsOfStore(source, getsOwnSet);
            return canEnterValues && !getsOwnSet && source != SettingsSource.Own
                ? $"{text} If you enter a value below, it uses only its own settings instead."
                : text;
        }

        var stores = serviceProvider.GetService<IMerchelloMultiStoreService>();
        return stores != null && (await stores.GetAllStoresAsync(ct: ct)).Count > 1
            ? "These are the global settings of this provider. Every store without its own settings uses them too."
            : null;
    }

    private static string DescribeSettingsOfStore(SettingsSource source, bool getsOwnSet) => source switch
    {
        SettingsSource.Own => "This store has its own settings for this provider, and keeps using them. The global settings do not apply to it.",
        SettingsSource.Global when getsOwnSet => "This store uses the global settings of this provider now. After you save, it uses only its own settings. The two are never mixed.",
        SettingsSource.Unreadable when getsOwnSet => "The stored settings of this store cannot be read. After you save, they are replaced, and the store uses only the settings of this proposal.",
        _ when getsOwnSet => "After you save, this store uses only its own settings for this provider.",
        SettingsSource.Unreadable => "The stored settings of this store cannot be read. They stay as they are.",
        SettingsSource.Global => "This store uses the global settings of this provider, and keeps using them.",
        _ => "This store follows the global settings of this provider. There are none now."
    };

    private static McpProposalChangeItem DescribeSwitchToOwnSet(
        string entity,
        ExistingProviderState existing,
        IReadOnlyCollection<string> filledInKeys,
        IReadOnlyList<ProviderConfigurationField> fields)
    {
        var fieldsToEnter = GetFieldsToEnter(fields, filledInKeys, getsOwnSet: true);
        var notSent = existing.GlobalKeys.Except(filledInKeys, StringComparer.OrdinalIgnoreCase).ToList();
        var lost = notSent.Except(fieldsToEnter.Select(f => f.Key), StringComparer.OrdinalIgnoreCase).ToList();
        var optional = notSent.Intersect(fieldsToEnter.Where(f => !f.IsRequired).Select(f => f.Key), StringComparer.OrdinalIgnoreCase).ToList();
        var note = "The global settings no longer apply to this store.";
        if (lost.Count > 0)
        {
            note += $" These have a global value, and this store gets none: {string.Join(", ", lost)}.";
        }

        if (optional.Count > 0)
        {
            note += $" These have a global value, and this store gets none unless you enter one below: {string.Join(", ", optional)}.";
        }

        var isGlobal = existing.Source == SettingsSource.Global;
        return new McpProposalChangeItem
        {
            Entity = entity,
            Field = "SettingsInUse",
            OldValue = !isGlobal
                ? "this store's own settings (they cannot be read)"
                : $"global settings ({(existing.GlobalKeys.Count == 0 ? "none" : string.Join(", ", existing.GlobalKeys))})",
            NewValue = "only this store's own settings",
            Note = isGlobal ? note : "The settings that cannot be read are replaced."
        };
    }

    /// <summary>
    /// What the person enters: the credentials, and for a new set of a store also what it needs and the assistant did not send.
    /// </summary>
    private static List<ProviderConfigurationField> GetFieldsToEnter(
        IReadOnlyList<ProviderConfigurationField> fields,
        IReadOnlyCollection<string> filledInKeys,
        bool getsOwnSet) =>
        fields
            .Where(f => IsCredential(f) ||
                        (getsOwnSet &&
                         ProviderCredentialResolver.NeedsCredentials([f]) &&
                         !filledInKeys.Contains(f.Key, StringComparer.OrdinalIgnoreCase)))
            .ToList();

    private static List<string> GetFilledInKeys(IEnumerable<KeyValuePair<string, string?>> configuration) =>
        configuration.Where(kvp => !string.IsNullOrWhiteSpace(kvp.Value)).Select(kvp => kvp.Key).ToList();

    private static string DescribeMissingSetting(ProviderConfigurationField field)
    {
        var description = field.Description?.Trim() ?? string.Empty;
        var end = description.Length == 0 ? string.Empty : description[^1] is '.' or '!' or '?' ? " " : ". ";
        return $"{description}{end}Not a secret. The assistant did not send it, and this store needs its own value.";
    }

    private static bool IsCredential(ProviderConfigurationField field) =>
        field.IsSensitive || McpProviderInspectorService.LooksLikeSensitiveKeyName(field.Key);

    private static bool HasSingleActiveProvider(string category) => category is "tax" or "exchange-rate" or "address-lookup";

    private static bool IsFrankfurter(string category, string alias) =>
        category == "exchange-rate" && string.Equals(alias, "frankfurter", StringComparison.OrdinalIgnoreCase);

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
            state.UpdateDateUtc,
            source = state.Source.ToString()
        });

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
        var payload = McpProposalJson.Read<ProviderHandoffPayload>(JsonNode.Parse(proposal.PayloadJson ?? "{}")!);
        var category = McpProviderInspectorService.NormalizeCategory(payload.Category);
        var alias = payload.Alias.Trim();
        var (found, _, fields, errorMessage) = await providerInspector.GetProviderFieldsAsync(category, alias, context.BaseUrl, ct);
        if (!found)
        {
            result.AddErrorMessage(errorMessage ?? $"Provider {McpProposalText.Quote(alias)} not found.");
            return result;
        }

        var sensitiveKeys = ProviderSettingsMaskingHelper.GetSensitiveKeys(fields);
        var combinedInput = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (payload.Configuration != null)
        {
            foreach (var kvp in payload.Configuration)
            {
                combinedInput[kvp.Key] = kvp.Value ?? string.Empty;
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

        var shouldEnable = enableAfterSave
            ?? payload.EnableAfterSave
            ?? (await InspectExistingProviderAsync(category, alias, ct)).IsEnabled;

        switch (category)
        {
            case "payment":
                return await SavePaymentProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, isTestModeOverride, secretKeysProvided, ct);
            case "shipping":
                return await SaveShippingProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, secretKeysProvided, ct);
            case "fulfilment":
                return await SaveFulfilmentProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, secretKeysProvided, ct);
            case "tax":
                return await SaveTaxProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, secretKeysProvided, context.Progress, ct);
            case "exchange-rate":
                return await SaveExchangeRateProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, secretKeysProvided, context.Progress, ct);
            case "address-lookup":
                return await SaveAddressLookupProviderAsync(payload, combinedInput, sensitiveKeys, fields, shouldEnable, secretKeysProvided, context.Progress, ct);
            default:
                result.AddErrorMessage($"Unsupported provider category {McpProposalText.Quote(category)}.");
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
            result.AddErrorMessage($"Payment provider {McpProposalText.Quote(payload.Alias)} not found.");
            return result;
        }

        var existingSettings = (await mgr.GetProviderSettingsAsync(ct)).ToList();
        var existing = existingSettings.FirstOrDefault(s =>
            s.ProviderAlias.Equals(provider.Metadata.Alias, StringComparison.OrdinalIgnoreCase));

        var settings = ResolveSettingsToSave(
            payload,
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(existing?.Configuration),
            existing,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (settings == null)
        {
            return result;
        }

        var setting = existing ?? new PaymentProviderSetting
        {
            ProviderAlias = provider.Metadata.Alias,
            SortOrder = existingSettings.GetNextSortOrder(s => s.SortOrder)
        };

        var isTestMode = isTestModeOverride ?? payload.IsTestMode ?? setting.IsTestMode;
        if (settings.KeepsSettingsInUse && existing != null && existing.IsTestMode != isTestMode)
        {
            result.AddErrorMessage(TestModeOfOtherCredentialsMessage);
            return result;
        }

        setting.DisplayName = payload.DisplayName ?? setting.DisplayName ?? provider.Metadata.DisplayName;
        setting.IsEnabled = shouldEnable;
        setting.IsTestMode = isTestMode;
        if (payload.IsVaultingEnabled.HasValue)
        {
            setting.IsVaultingEnabled = provider.Metadata.SupportsVaultedPayments && payload.IsVaultingEnabled.Value;
        }

        setting.Configuration = settings.ToJson();
        setting.UsesGlobalConfiguration = settings.UsesGlobal;
        setting.KeepsSettingsInUse = settings.KeepsSettingsInUse;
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
            result.AddErrorMessage($"Shipping provider {McpProposalText.Quote(payload.Alias)} not found.");
            return result;
        }

        var allProviders = await mgr.GetProvidersAsync(ct);
        var existing = provider.Configuration;
        var settings = ResolveSettingsToSave(
            payload,
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(existing?.SettingsJson),
            existing,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (settings == null)
        {
            return result;
        }

        var config = new ShippingProviderConfiguration
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            ProviderKey = provider.Metadata.Key,
            DisplayName = payload.DisplayName ?? existing?.DisplayName ?? provider.Metadata.DisplayName,
            IsEnabled = shouldEnable,
            SettingsJson = settings.ToJson(),
            UsesGlobalConfiguration = settings.UsesGlobal,
            KeepsSettingsInUse = settings.KeepsSettingsInUse,
            HasUnreadableConfiguration = settings.KeepsSettingsInUse && existing is { HasUnreadableConfiguration: true },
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
            result.AddErrorMessage($"Fulfilment provider {McpProposalText.Quote(payload.Alias)} not found.");
            return result;
        }

        var allProviders = await mgr.GetProvidersAsync(ct);
        var existing = provider.Configuration;
        var settings = ResolveSettingsToSave(
            payload,
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(existing?.SettingsJson),
            existing,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (settings == null)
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
            SettingsJson = settings.ToJson(),
            UsesGlobalConfiguration = settings.UsesGlobal,
            KeepsSettingsInUse = settings.KeepsSettingsInUse,
            HasUnreadableConfiguration = settings.KeepsSettingsInUse && existing is { HasUnreadableConfiguration: true },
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
        McpProposalProgress progress,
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
            result.AddErrorMessage($"Tax provider {McpProposalText.Quote(payload.Alias)} not found.");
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

        var settings = ResolveSettingsToSave(
            payload,
            storedValues,
            provider.Setting,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (settings == null)
        {
            return result;
        }

        var failed = await SaveAndActivateAsync(
            progress,
            $"tax provider {McpProposalText.Quote(provider.Metadata.Alias)}",
            settings.Values is { } values
                ? () => mgr.SaveProviderSettingsAsync(provider.Metadata.Alias, values, ct)
                : settings.UsesGlobal ? () => mgr.UseGlobalSettingsAsync(provider.Metadata.Alias, ct) : null,
            shouldEnable ? () => mgr.SetActiveProviderAsync(provider.Metadata.Alias, ct) : null);
        if (failed != null)
        {
            return failed;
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
        McpProposalProgress progress,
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
            result.AddErrorMessage($"Exchange rate provider {McpProposalText.Quote(payload.Alias)} not found.");
            return result;
        }

        var settings = ResolveSettingsToSave(
            payload,
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(provider.Setting?.SettingsJson),
            provider.Setting,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (settings == null)
        {
            return result;
        }

        if (string.Equals(provider.Metadata.Alias, "frankfurter", StringComparison.OrdinalIgnoreCase) &&
            settings.Values is { } merged &&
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
            else if (ProviderStoreScopeHelper.ResolveTargetStoreId(serviceProvider.GetService<IStoreContext>()).HasValue)
            {
                // Blank means the public service. Kept for a store, so that it can choose that over the global address.
                merged[FrankfurterExchangeRateProvider.BaseUrlKey] = string.Empty;
            }
        }

        var failed = await SaveAndActivateAsync(
            progress,
            $"exchange rate provider {McpProposalText.Quote(provider.Metadata.Alias)}",
            settings.Values is { } values
                ? () => mgr.SaveProviderSettingsAsync(provider.Metadata.Alias, values, ct)
                : settings.UsesGlobal ? () => mgr.UseGlobalSettingsAsync(provider.Metadata.Alias, ct) : null,
            shouldEnable ? () => mgr.SetActiveProviderAsync(provider.Metadata.Alias, ct) : null);
        if (failed != null)
        {
            return failed;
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
        McpProposalProgress progress,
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
            result.AddErrorMessage($"Address lookup provider {McpProposalText.Quote(payload.Alias)} not found.");
            return result;
        }

        var settings = ResolveSettingsToSave(
            payload,
            ProviderSettingsMaskingHelper.ParseSettingsAsStrings(provider.Setting?.SettingsJson),
            provider.Setting,
            combinedInput,
            fields,
            sensitiveKeys,
            result);
        if (settings == null)
        {
            return result;
        }

        var failed = await SaveAndActivateAsync(
            progress,
            $"address lookup provider {McpProposalText.Quote(provider.Metadata.Alias)}",
            settings.Values is { } values
                ? () => mgr.SaveProviderSettingsAsync(provider.Metadata.Alias, values, ct)
                : settings.UsesGlobal ? () => mgr.UseGlobalSettingsAsync(provider.Metadata.Alias, ct) : null,
            shouldEnable ? () => mgr.SetActiveProviderAsync(provider.Metadata.Alias, ct) : null);
        if (failed != null)
        {
            return failed;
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

    /// <summary>
    /// Saves the settings and then makes the provider the active one. The services do these separately.
    /// </summary>
    private static Task<CrudResult<object>?> SaveAndActivateAsync(
        McpProposalProgress progress,
        string provider,
        Func<Task<bool>>? save,
        Func<Task<bool>>? activate)
    {
        if (save != null)
        {
            progress.AddStep($"settings of {provider}", $"Failed to save settings for {provider}.", save);
        }

        if (activate != null)
        {
            progress.AddStep($"use of {provider} as the active one", $"Failed to activate {provider}.", activate);
        }

        return progress.RunStepsAsync();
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
    /// The settings that a completed hand-off saves, by the rules of the provider pages. In a store they are a complete set
    /// of the store's own, or nothing when it keeps the settings in use. Global settings never come along, and neither do
    /// stored credentials when the connection target changes. Returns null with an error on <paramref name="result"/> when
    /// something required was not entered.
    /// </summary>
    private SettingsToSave? ResolveSettingsToSave(
        ProviderHandoffPayload payload,
        Dictionary<string, string> existingValues,
        ProviderConfiguration? existing,
        Dictionary<string, string> incomingValues,
        IReadOnlyList<ProviderConfigurationField> fields,
        HashSet<string> sensitiveKeys,
        CrudResult<object> result)
    {
        var state = WithSettingsSource(new ExistingProviderState { Values = existingValues }, existing);
        Dictionary<string, string>? stored = new(state.Values, StringComparer.OrdinalIgnoreCase);
        if (state.Source is not SettingsSource.Shared)
        {
            var isKept = state.Source is not SettingsSource.Own &&
                         incomingValues.Count == 0 &&
                         !GetsOwnSet(state, payload.Configuration?.Count ?? 0, fields);
            if (isKept)
            {
                return new SettingsToSave(null, state.Source is not SettingsSource.Unreadable);
            }

            var missing = ProviderCredentialResolver.GetMissingRequiredFields(
                MergeNonSecretAndSecretValues(stored, incomingValues, sensitiveKeys), fields);
            if (missing.Count > 0)
            {
                result.AddErrorMessage(ProviderConfigurationChange.IncompleteMessage(missing));
                return null;
            }
        }

        stored = RemoveCredentialsOfOtherTarget(stored, incomingValues, fields, sensitiveKeys, result);
        if (stored == null)
        {
            return null;
        }

        var merged = MergeNonSecretAndSecretValues(stored, incomingValues, sensitiveKeys);
        ValidateRequiredSensitiveFields(fields, merged, result);
        return result.Success ? new SettingsToSave(merged, UsesGlobal: false) : null;
    }

    private static Dictionary<string, string>? RemoveCredentialsOfOtherTarget(
        Dictionary<string, string> existingValues,
        Dictionary<string, string> incomingValues,
        IReadOnlyList<ProviderConfigurationField> fields,
        HashSet<string> sensitiveKeys,
        CrudResult<object> result)
    {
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
                result.AddErrorMessage($"Required sensitive field {McpProposalText.Quote(field.Label)} ({field.Key}) must be provided.");
            }
        }
    }

    private async Task<ExistingProviderState> InspectExistingProviderAsync(string category, string alias, CancellationToken ct)
    {
        var (state, setting) = await ReadProviderAsync(category, alias, ct);
        return WithSettingsSource(state, setting);
    }

    /// <summary>
    /// Says whose settings are in use, by the same rule as the provider pages. The global values are removed in a store:
    /// neither its staff nor an assistant may see them, and they are not part of a set of its own.
    /// </summary>
    private ExistingProviderState WithSettingsSource(ExistingProviderState state, ProviderConfiguration? setting)
    {
        if (!ProviderStoreScopeHelper.ResolveTargetStoreId(serviceProvider.GetService<IStoreContext>()).HasValue)
        {
            return state with { Source = SettingsSource.Shared };
        }

        var source = setting switch
        {
            null => SettingsSource.None,
            { StoreId: null } or { UsesGlobalConfiguration: true } => SettingsSource.Global,
            { HasUnreadableConfiguration: true } => SettingsSource.Unreadable,
            _ => SettingsSource.Own
        };
        if (source == SettingsSource.Own)
        {
            return state with { Source = source };
        }

        // A manager that does not resolve the global settings itself hands out the global row without the names
        var globalKeys = setting is { StoreId: null, GlobalConfigurationKeys.Count: 0 }
            ? state.Values.Where(v => !string.IsNullOrWhiteSpace(v.Value)).Select(v => v.Key)
            : setting?.GlobalConfigurationKeys ?? [];
        return state with
        {
            Source = source,
            GlobalKeys = [.. globalKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase)],
            Values = new Dictionary<string, string>()
        };
    }

    private async Task<(ExistingProviderState State, ProviderConfiguration? Setting)> ReadProviderAsync(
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
                return (new ExistingProviderState
                {
                    IsConfigured = p?.Setting != null,
                    ConfigurationId = p?.Setting?.Id,
                    CanonicalAlias = p?.Metadata.Alias,
                    DisplayName = p?.DisplayName,
                    IsEnabled = p?.IsEnabled ?? false,
                    IsTestMode = p?.Setting?.IsTestMode,
                    IsVaultingEnabled = p?.Setting?.IsVaultingEnabled,
                    SupportsVaulting = p?.Metadata.SupportsVaultedPayments ?? false,
                    UpdateDateUtc = p?.Setting?.DateUpdated,
                    Values = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(p?.Setting?.Configuration)
                }, p?.Setting);
            }
            case "shipping":
            {
                var mgr = serviceProvider.GetService<IShippingProviderManager>();
                var p = mgr != null ? await mgr.GetProviderAsync(alias, requireEnabled: false, ct) : null;
                return (new ExistingProviderState
                {
                    IsConfigured = p?.Configuration != null,
                    ConfigurationId = p?.Configuration?.Id,
                    CanonicalAlias = p?.Metadata.Key,
                    DisplayName = p?.DisplayName,
                    IsEnabled = p?.IsEnabled ?? false,
                    UpdateDateUtc = p?.Configuration?.UpdateDate,
                    Values = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(p?.Configuration?.SettingsJson)
                }, p?.Configuration);
            }
            case "fulfilment":
            {
                var mgr = serviceProvider.GetService<IFulfilmentProviderManager>();
                var p = mgr != null ? await mgr.GetProviderAsync(alias, requireEnabled: false, ct) : null;
                return (new ExistingProviderState
                {
                    IsConfigured = p?.Configuration != null,
                    ConfigurationId = p?.Configuration?.Id,
                    CanonicalAlias = p?.Metadata.Key,
                    DisplayName = p?.DisplayName,
                    IsEnabled = p?.IsEnabled ?? false,
                    UpdateDateUtc = p?.Configuration?.UpdateDate,
                    Values = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(p?.Configuration?.SettingsJson)
                }, p?.Configuration);
            }
            case "tax":
            {
                var mgr = serviceProvider.GetService<ITaxProviderManager>();
                var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
                var p = list.FirstOrDefault(x => x.Metadata.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));
                return (new ExistingProviderState
                {
                    IsConfigured = p?.Setting != null,
                    ConfigurationId = p?.Setting?.Id,
                    CanonicalAlias = p?.Metadata.Alias,
                    DisplayName = p?.Metadata.DisplayName,
                    IsEnabled = p?.IsActive ?? false,
                    UpdateDateUtc = p?.Setting?.UpdateDate,
                    Values = new Dictionary<string, string>(
                        p?.Configuration?.GetAll() ?? new Dictionary<string, string>(),
                        StringComparer.OrdinalIgnoreCase),
                    OtherActiveProvider = list.FirstOrDefault(x => x.IsActive && x != p)?.Metadata.DisplayName
                }, p?.Setting);
            }
            case "exchange-rate":
            {
                var mgr = serviceProvider.GetService<IExchangeRateProviderManager>();
                var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
                var p = list.FirstOrDefault(x => x.Metadata.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));
                return (new ExistingProviderState
                {
                    IsConfigured = p?.Setting != null,
                    ConfigurationId = p?.Setting?.Id,
                    CanonicalAlias = p?.Metadata.Alias,
                    DisplayName = p?.Metadata.DisplayName,
                    IsEnabled = p?.IsActive ?? false,
                    UpdateDateUtc = p?.Setting?.UpdateDate,
                    Values = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(p?.Setting?.SettingsJson),
                    OtherActiveProvider = list.FirstOrDefault(x => x.IsActive && x != p)?.Metadata.DisplayName
                }, p?.Setting);
            }
            case "address-lookup":
            {
                var mgr = serviceProvider.GetService<IAddressLookupProviderManager>();
                var list = (mgr != null ? await mgr.GetProvidersAsync(ct) : null) ?? [];
                var p = list.FirstOrDefault(x => x.Metadata.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));
                return (new ExistingProviderState
                {
                    IsConfigured = p?.Setting != null,
                    ConfigurationId = p?.Setting?.Id,
                    CanonicalAlias = p?.Metadata.Alias,
                    DisplayName = p?.Metadata.DisplayName,
                    IsEnabled = p?.IsActive ?? false,
                    UpdateDateUtc = p?.Setting?.UpdateDate,
                    Values = ProviderSettingsMaskingHelper.ParseSettingsAsStrings(p?.Setting?.SettingsJson),
                    OtherActiveProvider = list.FirstOrDefault(x => x.IsActive && x != p)?.Metadata.DisplayName
                }, p?.Setting);
            }
            default:
                return (new ExistingProviderState { CanonicalAlias = alias, DisplayName = alias }, null);
        }
    }

    private sealed record ExistingProviderState
    {
        public bool IsConfigured { get; init; }
        public Guid? ConfigurationId { get; init; }
        public string? CanonicalAlias { get; init; }
        public string? DisplayName { get; init; }
        public bool IsEnabled { get; init; }
        public bool? IsTestMode { get; init; }
        public bool? IsVaultingEnabled { get; init; }
        public bool SupportsVaulting { get; init; }
        public DateTime? UpdateDateUtc { get; init; }

        public SettingsSource Source { get; init; }

        /// <summary>Names of the filled-in global settings, when the current store uses them.</summary>
        public IReadOnlyList<string> GlobalKeys { get; init; } = [];

        /// <summary>
        /// Stored settings, secrets included. Never put these in a preview as a whole. Empty in a store that uses the global ones.
        /// </summary>
        public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();

        /// <summary>The provider that stops being active when this one is activated.</summary>
        public string? OtherActiveProvider { get; init; }
    }

    /// <summary>Whose settings of a provider are in use.</summary>
    private enum SettingsSource
    {
        /// <summary>The global ones are being changed: not in a store, or in the default store.</summary>
        Shared,

        /// <summary>A store, and nobody has set up the provider.</summary>
        None,

        /// <summary>A store that uses the global settings.</summary>
        Global,

        /// <summary>A store with a set of its own.</summary>
        Own,

        /// <summary>A store with a set of its own that cannot be read.</summary>
        Unreadable
    }

    /// <summary>The complete settings to store. Without values, the settings in use stay.</summary>
    private sealed record SettingsToSave(Dictionary<string, string>? Values, bool UsesGlobal)
    {
        public bool KeepsSettingsInUse => Values == null;

        public string? ToJson() => Values == null ? null : JsonSerializer.Serialize(Values);
    }

    private sealed class ProviderHandoffPayload
    {
        public string Category { get; set; } = string.Empty;
        public string Alias { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
        public bool? IsTestMode { get; set; }
        public bool? IsVaultingEnabled { get; set; }
        public bool? EnableAfterSave { get; set; }
        public Dictionary<string, string?>? Configuration { get; set; }
    }
}
