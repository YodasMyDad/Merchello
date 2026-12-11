using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Reporting;

public sealed class GetSalesSummaryActionSettings
{
    [Field(
        Label = "Reporting Period",
        Description = "Preset reporting window in UTC (or select Custom to specify explicit start/end dates).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "items", "value": [{ "name": "Today", "value": "Today" }, { "name": "Yesterday", "value": "Yesterday" }, { "name": "Last 7 Days", "value": "Last7Days" }, { "name": "Last 30 Days", "value": "Last30Days" }, { "name": "Custom Range", "value": "Custom" }] }]""",
        SortOrder = 1)]
    public string Period { get; set; } = "Yesterday";

    [Field(
        Label = "Custom Start Date (UTC)",
        Description = "Required when Reporting Period is Custom.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.DatePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.DatePickerDateOnly,
        SupportsBindings = true,
        VisibleWhen = nameof(Period),
        VisibleWhenValues = ["Custom"],
        SortOrder = 2)]
    public string? StartDateUtc { get; set; }

    [Field(
        Label = "Custom End Date (UTC)",
        Description = "Required when Reporting Period is Custom.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.DatePicker,
        EditorConfig = MerchelloAutomateConstants.EditorConfigs.DatePickerDateOnly,
        SupportsBindings = true,
        VisibleWhen = nameof(Period),
        VisibleWhenValues = ["Custom"],
        SortOrder = 3)]
    public string? EndDateUtc { get; set; }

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
