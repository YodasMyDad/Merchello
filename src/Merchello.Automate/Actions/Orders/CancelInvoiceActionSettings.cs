using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Orders;

public sealed class CancelInvoiceActionSettings
{
    [Required]
    [Field(
        Label = "Invoice",
        Description = "Choose the Merchello invoice to cancel.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.InvoicePicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string InvoiceId { get; set; } = string.Empty;

    [Required]
    [Field(
        Label = "Cancellation Reason",
        Description = "Reason recorded on the cancelled invoice and timeline. The customer can receive this text by email. Supports ${...} bindings.",
        SupportsBindings = true,
        SortOrder = 2)]
    public string Reason { get; set; } = string.Empty;

    [Field(
        Label = "Suppress Re-Triggering",
        Description = "When checked, suppresses Merchello Automate trigger bridging for this cancellation.",
        Group = "Advanced",
        SortOrder = 10)]
    public bool SuppressReTrigger { get; set; } = true;
}
