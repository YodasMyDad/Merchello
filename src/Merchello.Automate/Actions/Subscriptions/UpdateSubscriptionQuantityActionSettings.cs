using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Subscriptions;

public sealed class UpdateSubscriptionQuantityActionSettings
{
    [Required]
    [Field(
        Label = "Subscription",
        Description = "Choose the Merchello subscription whose quantity will be updated.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.SubscriptionPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string SubscriptionId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "Quantity",
        Description = "New billed quantity: a whole number from 1 to 10000, or a ${...} binding.",
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 2)]
    [JsonConverter(typeof(NumberTextJsonConverter))]
    public string Quantity { get; set; } = "1";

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
