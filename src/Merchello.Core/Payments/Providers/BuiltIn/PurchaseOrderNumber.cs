namespace Merchello.Core.Payments.Providers.BuiltIn;

/// <summary>
/// The number that a buyer gives with a purchase order.
/// </summary>
internal static class PurchaseOrderNumber
{
    private const int MaxLength = 100;

    /// <summary>
    /// Reads the number, or says why there is none that can be used.
    /// </summary>
    public static (string Number, string? Error) Read(IReadOnlyDictionary<string, string>? formData)
    {
        var number = formData?.GetValueOrDefault(Constants.FormFields.PurchaseOrderNumber)?.Trim() ?? string.Empty;
        return number.Length switch
        {
            0 => (number, "Purchase order number is required."),
            > MaxLength => (number, $"Purchase order number must be {MaxLength} characters or fewer."),
            _ => (number, null)
        };
    }
}
