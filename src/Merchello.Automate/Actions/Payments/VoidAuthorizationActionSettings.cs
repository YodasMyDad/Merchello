using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Payments;

public sealed class VoidAuthorizationActionSettings
{
    [Required]
    [Field(
        Label = "Payment",
        Description = "Choose the authorized Merchello payment to void/release.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.PaymentPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string PaymentId { get; set; } = string.Empty;

    [Field(
        Label = "Reason",
        Description = "Optional audit reason for voiding the authorization (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 2)]
    public string? Reason { get; set; }

    [Field(
        Label = "Manual Void (Offline)",
        Description = "When checked, marks the authorization as voided locally without calling the external payment gateway API.",
        SortOrder = 3)]
    public bool IsManualVoid { get; set; }
}
