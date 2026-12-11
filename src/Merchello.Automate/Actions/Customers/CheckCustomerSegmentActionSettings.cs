using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Customers;

public sealed class CheckCustomerSegmentActionSettings
{
    [Required]
    [Field(
        Label = "Customer",
        Description = "Choose the Merchello customer to evaluate.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string CustomerId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "Customer Segment",
        Description = "Choose the manual or automated Merchello customer segment to check.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.CustomerSegmentPicker,
        SupportsBindings = true,
        SortOrder = 2)]
    public string SegmentId { get; set; } = string.Empty;
}
