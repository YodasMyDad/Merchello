using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.GiftCards;

public sealed class IssueGiftCardActionSettings
{
    [Required]
    [Field(
        Label = "Initial Balance",
        Description = "The monetary balance of the issued gift card (must be greater than zero).",
        SortOrder = 1)]
    public decimal InitialBalance { get; set; } = 25m;

    [Field(
        Label = "Currency",
        Description = "Optional gift card currency. Leave as 'Store default currency' to use the store currency.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CurrencyPicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.CurrencyDefaultStore,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 2)]
    public string? CurrencyCode { get; set; }

    [Field(
        Label = "Recipient Email",
        Description = "Optional recipient email address.",
        SupportsBindings = true,
        SortOrder = 3)]
    public string? RecipientEmail { get; set; }

    [Field(
        Label = "Recipient Name",
        Description = "Optional recipient display name.",
        SupportsBindings = true,
        SortOrder = 4)]
    public string? RecipientName { get; set; }

    [Field(
        Label = "Customer",
        Description = "Optional Merchello customer to associate the gift card with.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerPicker,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 5)]
    public string? CustomerId { get; set; }

    [Field(
        Label = "Personal Message",
        Description = "Optional personal message included with the gift card.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.TextArea,
        SupportsBindings = true,
        SortOrder = 6)]
    public string? PersonalMessage { get; set; }

    [Field(
        Label = "Expiry (Days)",
        Description = "Optional number of days until the gift card expires. Leave blank for no expiry.",
        SortOrder = 7)]
    public int? ExpiryDays { get; set; }

    [Field(
        Label = "Activate Immediately",
        Description = "When checked, activates the gift card immediately and triggers delivery notifications.",
        SortOrder = 8)]
    public bool ActivateImmediately { get; set; } = true;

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
        Description = "When checked, suppresses GiftCardCreated trigger bridging for this issued card.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
