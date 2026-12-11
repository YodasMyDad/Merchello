using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Fulfilment;

public sealed class SubmitOrderToFulfilmentActionSettings
{
    [Required]
    [Field(
        Label = "Order",
        Description = "Choose the Merchello fulfillment order to submit or retry.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.OrderPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string OrderId { get; set; } = string.Empty;

    [Field(
        Label = "Mode",
        Description = "Submit a new order (supports Supplier Direct ExplicitRelease) or Retry a failed submission.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.Dropdown,
        EditorConfig = """[{ "alias": "items", "value": [{ "name": "Submit (Explicit Release)", "value": "Submit" }, { "name": "Retry Failed Submission", "value": "Retry" }] }]""",
        SortOrder = 2)]
    public string Mode { get; set; } = "Submit";

    [Field(
        Label = "Require Paid Invoice",
        Description = "When checked in Submit mode, blocks submission unless the invoice is fully paid.",
        VisibleWhen = nameof(Mode),
        VisibleWhenValues = ["Submit"],
        SortOrder = 3)]
    public bool RequirePaidInvoice { get; set; } = true;
}
