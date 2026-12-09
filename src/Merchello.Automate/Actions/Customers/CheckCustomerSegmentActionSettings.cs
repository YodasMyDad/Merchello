using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Customers;

public sealed class CheckCustomerSegmentActionSettings
{
    [Required]
    [Field(
        Label = "Customer ID",
        Description = "The Merchello customer GUID to evaluate (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 1)]
    public string CustomerId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "Customer Segment",
        Description = "The manual or automated Merchello customer segment to check (supports ${...} bindings).",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerSegmentPicker,
        SupportsBindings = true,
        SortOrder = 2)]
    public string SegmentId { get; set; } = string.Empty;
}
