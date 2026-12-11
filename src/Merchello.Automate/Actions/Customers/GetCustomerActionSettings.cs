using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Customers;

public sealed class GetCustomerActionSettings
{
    [Field(
        Label = "Lookup By",
        Description = "Choose which identifier to search by (Customer ID, Email, or Umbraco Member Key).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "items", "value": [{ "name": "Customer ID", "value": "CustomerId" }, { "name": "Email Address", "value": "Email" }, { "name": "Umbraco Member Key", "value": "MemberKey" }] }]""",
        SortOrder = 1)]
    public string LookupBy { get; set; } = "CustomerId";

    [Field(
        Label = "Customer ID",
        Description = "The Merchello customer GUID (supports ${...} bindings).",
        SupportsBindings = true,
        VisibleWhen = nameof(LookupBy),
        VisibleWhenValues = ["CustomerId"],
        SortOrder = 2)]
    public string? CustomerId { get; set; }

    [Field(
        Label = "Email Address",
        Description = "The customer's email address (supports ${...} bindings).",
        SupportsBindings = true,
        VisibleWhen = nameof(LookupBy),
        VisibleWhenValues = ["Email"],
        SortOrder = 3)]
    public string? Email { get; set; }

    [Field(
        Label = "Umbraco Member Key",
        Description = "The linked Umbraco Member GUID (supports ${...} bindings).",
        SupportsBindings = true,
        VisibleWhen = nameof(LookupBy),
        VisibleWhenValues = ["MemberKey"],
        SortOrder = 4)]
    public string? MemberKey { get; set; }

    [Field(
        Label = "Store",
        Description = "Optional Merchello store scope for order count and spend metrics. Leave blank to use the default store.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.StorePicker,
        SupportsBindings = true,
        Group = "Advanced",
        SortOrder = 9)]
    public string? StoreId { get; set; }
}
