using System.ComponentModel.DataAnnotations;
using Merchello.Automate.Configuration;
using Umbraco.Automate.Core.Settings;

namespace Merchello.Automate.Actions.Payments;

public sealed class ProcessRefundActionSettings
{
    [Required]
    [Field(
        Label = "Payment",
        Description = "Choose the original Merchello payment to refund.",
        EditorUiAlias = MerchelloAutomateConstants.EditorUiAliases.PaymentPicker,
        SupportsBindings = true,
        SortOrder = 1)]
    public string PaymentId { get; set; } = string.Empty;

    [Field(
        Label = "Amount (Optional)",
        Description = "Refund amount in the payment's currency. Leave blank for a full refund (for manual refunds, an explicit amount or full remaining balance is used).",
        SupportsBindings = true,
        SortOrder = 2)]
    public decimal? Amount { get; set; }

    [Required]
    [Field(
        Label = "Reason",
        Description = "Mandatory audit reason for issuing the refund (supports ${...} bindings).",
        SupportsBindings = true,
        SortOrder = 3)]
    public string Reason { get; set; } = string.Empty;

    [Field(
        Label = "Record as Manual Refund",
        Description = "When checked, records an offline/manual refund in Merchello without calling an external payment gateway API. Still enforces refund caps and AllowFinancialMutations.",
        SortOrder = 4)]
    public bool IsManualRefund { get; set; }

    [Field(
        Label = "Idempotency Key (Optional)",
        Description = "Optional explicit idempotency key. When omitted, a deterministic key derived from the automation run and step ID is used.",
        Group = "Advanced",
        SupportsBindings = true,
        SortOrder = 10)]
    public string? IdempotencyKey { get; set; }
}
