using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class GetOrderActionSettings
{
    [Required]
    [Field(
        Label = "Order",
        Description = "Choose the Merchello fulfillment order to retrieve.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.OrderPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string OrderId { get; set; } = string.Empty;
}
