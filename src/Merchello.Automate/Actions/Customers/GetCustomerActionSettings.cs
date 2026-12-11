using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Customers;

public sealed class GetCustomerActionSettings
{
    [Field(
        Label = "Lookup By",
        Description = "Choose how to find the customer: Customer picker, Email Address, or Umbraco Member.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "items", "value": [{ "name": "Customer", "value": "CustomerId" }, { "name": "Email Address", "value": "Email" }, { "name": "Umbraco Member", "value": "MemberKey" }] }]""",
        SortOrder = 1)]
    public string LookupBy { get; set; } = "CustomerId";

    [Field(
        Label = "Customer",
        Description = "Choose the Merchello customer to retrieve.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerPicker,
        SupportsBindings = true,
        VisibleWhen = nameof(LookupBy),
        VisibleWhenValues = ["CustomerId"],
        SortOrder = 2)]
    public string? CustomerId { get; set; }

    [Field(
        Label = "Email Address",
        Description = "The customer's email address.",
        SupportsBindings = true,
        VisibleWhen = nameof(LookupBy),
        VisibleWhenValues = ["Email"],
        SortOrder = 3)]
    public string? Email { get; set; }

    [Field(
        Label = "Umbraco Member",
        Description = "Choose the linked Umbraco Member.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.MemberPicker,
        SupportsBindings = true,
        VisibleWhen = nameof(LookupBy),
        VisibleWhenValues = ["MemberKey"],
        SortOrder = 4)]
    public string? MemberKey { get; set; }

    [Field(
        Label = "Store",
        Description = "Optional Merchello store scope for order count and spend metrics. Leave as 'Default store' to use the default store.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.StorePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.StorePickerActionOptional,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Advanced",
        SortOrder = 9)]
    public string? StoreId { get; set; }
}
