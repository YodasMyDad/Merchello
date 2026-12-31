using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Merchello.Automate.Bridge.Notifications;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.StepTypes;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Base;

/// <summary>
/// Base class for Merchello Umbraco Automate triggers backed by pre-enriched bridge notifications.
/// Keeps <c>MapEvent</c> and <c>CanHandle</c> purely synchronous, deterministic, and free of database I/O.
/// </summary>
public abstract class MerchelloNotificationTriggerBase<TSettings, TOutput, TBridgeNotification>(
    TriggerInfrastructure infrastructure)
    : NotificationTriggerBase<TSettings, TOutput, TBridgeNotification>(infrastructure), ITrigger
    where TSettings : class, new()
    where TOutput : class
    where TBridgeNotification : MerchelloAutomateBridgeNotificationBase
{
    /// <summary>
    /// Reads the stored filters. One that refers to an empty configuration value keeps its stored text, which matches
    /// nothing. Without it, the trigger would run for every store.
    /// </summary>
    object? IStepType.ResolveSettings(Dictionary<string, object?> settings)
    {
        var resolved = ResolveSettings(settings);
        if (resolved is not null)
        {
            foreach (var (setting, stored) in EmptySettingReferences.Find(resolved, settings).ToList())
            {
                setting.SetValue(resolved, stored);
            }
        }

        return resolved;
    }

    bool ITrigger.CanHandle(object output, object? settings)
    {
        if (output is not TOutput typedOutput)
        {
            return false;
        }

        if (settings is MerchelloTriggerSettingsBase merchelloSettings &&
            output is MerchelloTriggerOutputBase storeOutput &&
            !MatchesOptionalStore(merchelloSettings.StoreId, storeOutput.StoreId))
        {
            return false;
        }

        return CanHandle(typedOutput, settings as TSettings);
    }

    protected TriggerEvent<TOutput> CreateTriggerEvent(
        TBridgeNotification notification,
        TOutput output,
        params object?[] idempotencyParts)
    {
        if (output is MerchelloTriggerOutputBase storeOutput)
        {
            storeOutput.StoreId ??= notification.StoreId;
            storeOutput.StoreKey ??= notification.StoreKey;
        }

        return new TriggerEvent<TOutput>
        {
            TriggerAlias = Alias,
            InitiatorType = TriggerInitiatorType.System,
            IdempotencyKey = BuildIdempotencyKey(Alias, idempotencyParts),
            OriginRunId = notification.OriginRunId,
            OriginAutomationChain = notification.OriginAutomationChain ?? [],
            Output = output
        };
    }

    protected static string BuildIdempotencyKey(string alias, params object?[] parts)
    {
        var sb = new StringBuilder(alias);
        foreach (var part in parts)
        {
            sb.Append('|');
            sb.Append(part switch
            {
                null => string.Empty,
                Guid g => g.ToString("N"),
                DateTime dt => dt.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture),
                DateTimeOffset dto => dto.UtcTicks.ToString(CultureInfo.InvariantCulture),
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => part.ToString()
            });
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return $"{alias}:{Convert.ToHexString(hash)[..24].ToLowerInvariant()}";
    }

    protected static bool MatchesOptionalGuid(string? filterValue, Guid actualValue)
    {
        if (string.IsNullOrWhiteSpace(filterValue))
        {
            return true;
        }

        return Guid.TryParse(filterValue.Trim(), out var expected) && expected == actualValue;
    }

    /// <summary>
    /// Matches an optional store filter (empty matches all stores for 100% single-store &amp; multi-store compatibility).
    /// </summary>
    protected static bool MatchesOptionalStore(string? filterStoreId, Guid? actualStoreId)
    {
        if (string.IsNullOrWhiteSpace(filterStoreId))
        {
            return true;
        }

        return Guid.TryParse(filterStoreId.Trim(), out var expected) &&
               actualStoreId.HasValue &&
               actualStoreId.Value == expected;
    }

    protected static bool MatchesOptionalString(string? filterValue, string? actualValue)
    {
        if (string.IsNullOrWhiteSpace(filterValue))
        {
            return true;
        }

        return string.Equals(filterValue.Trim(), actualValue?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    protected static bool MatchesOptionalTriStateBool(string? filterValue, bool actualValue)
    {
        if (string.IsNullOrWhiteSpace(filterValue))
        {
            return true;
        }

        return bool.TryParse(filterValue.Trim(), out var expected) && expected == actualValue;
    }

    protected static bool MatchesOptionalMinDecimal(decimal? minValue, decimal actualValue) =>
        !minValue.HasValue || actualValue >= minValue.Value;

    protected static bool MatchesOptionalMaxInt(int? maxValue, int actualValue) =>
        !maxValue.HasValue || actualValue <= maxValue.Value;

    protected static bool MatchesOptionalMinInt(int? minValue, int actualValue) =>
        !minValue.HasValue || actualValue >= minValue.Value;
}
