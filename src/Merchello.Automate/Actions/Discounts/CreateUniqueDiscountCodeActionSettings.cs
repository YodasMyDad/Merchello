using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Discounts;

public sealed class CreateUniqueDiscountCodeActionSettings
{
    [Required]
    [Field(
        Label = "Discount Name",
        Description = "Internal name for the generated discount (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 1)]
    public string Name { get; set; } = string.Empty;

    [Field(
        Label = "Code Prefix",
        Description = "Optional uppercase prefix prepended to the random code (for example WINBACK- or VIP-).",
        SupportsBindings = true,
        SortOrder = 2)]
    public string? CodePrefix { get; set; }

    [Field(
        Label = "Value Type",
        Description = "Percentage off or Fixed Amount off the order (store currency).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "items", "value": [{ "name": "Percentage (%)", "value": "Percentage" }, { "name": "Fixed Amount (Store Currency)", "value": "FixedAmount" }] }]""",
        SortOrder = 3)]
    public string ValueType { get; set; } = "Percentage";

    [Required]
    [Field(
        Label = "Discount Value",
        Description = "Discount percentage (up to 100) or fixed amount in store currency, for example 10 or 12.50 (supports ${...} bindings).",
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 4)]
    [JsonConverter(typeof(NumberTextJsonConverter))]
    public string Value { get; set; } = "10";

    [Field(
        Label = "Expires In Hours",
        Description = "Optional number of hours until the code expires. Leave blank for no expiry.",
        SortOrder = 5)]
    public int? ExpiresInHours { get; set; }

    [Field(
        Label = "Total Usage Limit",
        Description = "Maximum number of redemptions across all customers (defaults to 1 for single-use codes).",
        SortOrder = 6)]
    public int? TotalUsageLimit { get; set; } = 1;

    [Field(
        Label = "Minimum Purchase Amount",
        Description = "Optional minimum order subtotal in store currency required to redeem this code.",
        SortOrder = 7)]
    public decimal? MinimumPurchaseAmount { get; set; }

    [Field(
        Label = "Restrict to Customer",
        Description = "Optional Merchello customer to restrict eligibility exclusively to that customer.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerPicker,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 8)]
    public string? CustomerId { get; set; }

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
}
