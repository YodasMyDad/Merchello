using System.Text.Json;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Tax.Models;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// The amounts of a sale as the tax provider has them. Kept in the extended data of the invoice, because the invoice can
/// change after its sale was recorded.
/// </summary>
/// <param name="Total">The invoice total.</param>
/// <param name="Covered">The part of the total that the provider knows: gift card lines and payment fees are not in it.</param>
/// <param name="Tax">The tax in the covered part.</param>
/// <param name="Shipping">The delivery in the covered part, without tax.</param>
internal sealed record RecordedTaxSale(decimal Total, decimal Covered, decimal Tax, decimal Shipping)
{
    /// <summary>
    /// How much of this sale must have been returned at the provider once all these refunds are known there. Money that was
    /// paid above the total was never part of the sale, so refunds use that up first.
    /// </summary>
    /// <param name="paid">Everything that was paid.</param>
    /// <param name="refunded">Everything that was refunded.</param>
    public decimal GetReturnDue(decimal paid, decimal refunded) =>
        Math.Clamp(refunded - Math.Max(0m, paid - Total), 0m, Math.Max(0m, Covered));

    public static RecordedTaxSale? Read(IReadOnlyDictionary<string, object>? extendedData)
    {
        if (extendedData == null ||
            !extendedData.TryGetValue(TaxLifecycleExtendedDataKeys.CommittedAmounts, out var raw) ||
            raw.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RecordedTaxSale>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Write(IDictionary<string, object> extendedData) =>
        extendedData[TaxLifecycleExtendedDataKeys.CommittedAmounts] = JsonSerializer.Serialize(this);
}
