using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class CreateDraftOrderPaymentLinkActionSettings
{
    [Required]
    [Field(
        Label = "Draft Order",
        Description = "Choose the Merchello draft order to generate a hosted payment link for.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.DraftOrderPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string DraftOrderId { get; set; } = string.Empty;

    [Field(
        Label = "Expires In (Hours)",
        Description = "Number of hours until the payment link expires (default 168 = 7 days).",
        SortOrder = 2)]
    public int ExpiresInHours { get; set; } = 168;

    [Field(
        Label = "Base Storefront URL",
        Description = "Optional storefront base URL (e.g. https://shop.example.com) used to build an absolute checkout link.",
        SupportsBindings = true,
        SortOrder = 3)]
    public string? BaseUrl { get; set; }

    [Field(
        Label = "Custom Landing Path",
        Description = "Optional relative landing path after activating the draft checkout (defaults to /checkout).",
        SupportsBindings = true,
        SortOrder = 4)]
    public string? LandingUrl { get; set; }
}
