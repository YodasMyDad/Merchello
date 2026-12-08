using System.ComponentModel.DataAnnotations;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class GetOrderActionSettings
{
    [Required]
    [Field(
        Label = "Order ID",
        Description = "The GUID of the Merchello order to retrieve (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 1)]
    public string OrderId { get; set; } = string.Empty;
}
