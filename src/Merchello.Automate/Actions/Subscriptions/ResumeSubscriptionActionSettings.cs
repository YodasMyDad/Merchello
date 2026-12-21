using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Subscriptions;

public sealed class ResumeSubscriptionActionSettings
{
    [Required]
    [Field(
        Label = "Subscription",
        Description = "Choose the Merchello subscription to resume.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.SubscriptionPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string SubscriptionId { get; set; } = string.Empty;

    [Field(
        Label = "Store",
        Description = "Optional Merchello store scope. Leave as 'Default store' to use the default store.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.StorePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.StorePickerActionOptional,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Advanced",
        SortOrder = 9)]
    public string? StoreId { get; set; }

    [Field(
        Label = "Suppress Re-Triggering",
        Description = "Suppresses Automate trigger bridging for this change to prevent loops.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
