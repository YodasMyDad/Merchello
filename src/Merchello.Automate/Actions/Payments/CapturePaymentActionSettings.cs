using System.ComponentModel.DataAnnotations;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Payments;

public sealed class CapturePaymentActionSettings
{
    [Required]
    [Field(
        Label = "Payment ID",
        Description = "The authorized Merchello payment GUID to capture (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 1)]
    public string PaymentId { get; set; } = string.Empty;

    [Field(
        Label = "Amount (Optional)",
        Description = "Optional partial capture amount in the invoice's currency. Leave blank to capture the full authorized amount.",
        SupportsBindings = true,
        SortOrder = 2)]
    public decimal? Amount { get; set; }

    [Field(
        Label = "Manual Capture (Offline)",
        Description = "When checked, records the capture locally without invoking the external payment gateway API.",
        SortOrder = 3)]
    public bool IsManualCapture { get; set; }

    [Field(
        Label = "Idempotency Key (Optional)",
        Description = "Optional explicit idempotency key. When omitted, a deterministic key derived from the automation run and step ID is used.",
        Group = "Advanced",
        SupportsBindings = true,
        SortOrder = 10)]
    public string? IdempotencyKey { get; set; }
}
