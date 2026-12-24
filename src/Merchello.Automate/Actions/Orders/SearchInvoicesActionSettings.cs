using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class SearchInvoicesActionSettings
{
    [Field(
        Label = "Search Text",
        Description = "Optional search filter matching invoice number, billing/shipping name, postal code, or email (supports ${...} bindings).",
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 1)]
    public string? Search { get; set; }

    [Field(
        Label = "Customer",
        Description = "Optional Merchello customer filter.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerPicker,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 2)]
    public string? CustomerId { get; set; }

    [Field(
        Label = "Payment Status",
        Description = "Optional filter for Paid or Unpaid invoices.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "placeholder", "value": "All" }, { "alias": "items", "value": [{ "name": "Paid", "value": "Paid" }, { "name": "Unpaid", "value": "Unpaid" }] }]""",
        SortOrder = 3)]
    public string? PaymentStatus { get; set; }

    [Field(
        Label = "Fulfillment Status",
        Description = "Optional filter for Fulfilled or Unfulfilled invoices.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "placeholder", "value": "All" }, { "alias": "items", "value": [{ "name": "Fulfilled", "value": "Fulfilled" }, { "name": "Unfulfilled", "value": "Unfulfilled" }] }]""",
        SortOrder = 4)]
    public string? FulfillmentStatus { get; set; }

    [Field(
        Label = "Cancellation Status",
        Description = "Optional filter for Active (non-cancelled) or Cancelled invoices.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "items", "value": [{ "name": "Active Only", "value": "Active" }, { "name": "All", "value": "All" }, { "name": "Cancelled Only", "value": "Cancelled" }] }]""",
        SortOrder = 5)]
    public string? CancellationStatus { get; set; } = "Active";

    [Field(
        Label = "Invoice Source",
        Description = "Optional invoice source filter (web, ucp, api, pos, draft, etc.).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.InvoiceSourcesOptional,
        SortOrder = 6)]
    public string? SourceType { get; set; }

    [Field(
        Label = "Created From (UTC)",
        Description = "Optional inclusive start date/time (UTC).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.DatePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.DatePickerDateTime,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 7)]
    public string? DateFromUtc { get; set; }

    [Field(
        Label = "Created To (UTC)",
        Description = "Optional inclusive end date/time (UTC).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.DatePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.DatePickerDateTime,
        SupportsBindings = true,
        BindingMustResolve = true,
        SortOrder = 8)]
    public string? DateToUtc { get; set; }

    [Field(
        Label = "Maximum Results",
        Description = "Maximum number of invoices to return (clamped to Merchello:Automate:MaxSearchResults, default 50, max 100).",
        SortOrder = 9)]
    public int? MaxResults { get; set; } = 25;

    [Field(
        Label = "Store",
        Description = "Optional Merchello store scope. Leave as 'Default store' to use the default store.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.StorePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.StorePickerActionOptional,
        SupportsBindings = true,
        BindingMustResolve = true,
        Group = "Advanced",
        SortOrder = 10)]
    public string? StoreId { get; set; }
}
