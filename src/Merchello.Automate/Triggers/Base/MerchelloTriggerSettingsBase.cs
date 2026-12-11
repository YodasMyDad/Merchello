using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;
using Umbraco.Automate.Core.Triggers;

namespace Merchello.Automate.Triggers.Base;

/// <summary>
/// Base settings class for Merchello Automate triggers.
/// Exposes Umbraco Automate's standard loop-prevention dropdown (<c>OnAutomationOriginatedEvent</c>)
/// defaulting to <see cref="AutomationOriginatedEventBehavior.SkipOnCycle"/>.
/// </summary>
public abstract class MerchelloTriggerSettingsBase : IAutomationOriginatedEventBehavior
{
    [Field(
        Label = "Store",
        Description = "Optional Merchello store filter. Leave empty to match events from all stores.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.StorePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.StorePickerTriggerOptional,
        Group = "Filter",
        SortOrder = 1)]
    public string? StoreId { get; set; }

    [Field(
        Label = "When triggered by another automation",
        Description = "Controls whether this trigger runs when the event was caused by an Automate workflow.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.AutomationOriginatedEvent,
        Group = "Advanced",
        SortOrder = 999)]
    public string OnAutomationOriginatedEvent { get; set; } = nameof(AutomationOriginatedEventBehavior.SkipOnCycle);

    AutomationOriginatedEventBehavior IAutomationOriginatedEventBehavior.OnAutomationOriginated =>
        Enum.TryParse<AutomationOriginatedEventBehavior>(OnAutomationOriginatedEvent, ignoreCase: true, out var parsed)
            ? parsed
            : AutomationOriginatedEventBehavior.SkipOnCycle;
}
