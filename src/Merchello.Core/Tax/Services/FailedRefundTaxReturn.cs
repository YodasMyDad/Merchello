using System.Text.Json;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Tax.Models;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// Keeps the list of refunds that the tax provider knows right when a refund fails later. A provider cannot take a return
/// back, so the return stays in <see cref="TaxLifecycleExtendedDataKeys.ReturnedTotal"/> and the next refund uses it.
/// </summary>
/// <remarks>Works on the extended data of an invoice. Read and write that in one transaction, with the invoice row locked.</remarks>
internal static class FailedRefundTaxReturn
{
    /// <summary>Whether the provider has a return for the refund, or was asked for one and will be asked again.</summary>
    public static bool Exists(IReadOnlyDictionary<string, object>? data, Guid refundId)
    {
        var key = refundId.ToString("N");
        return ReadKeys(data).Contains(key) ||
               (TaxProviderLedger.GetOpenRequest(data) is { } open && (open.ReturnKey == key || open.FailedPartKeys.Contains(key)));
    }

    /// <summary>
    /// Part of a refund failed and got a record of its own. When the provider knows the refund, it knows that part too.
    /// </summary>
    public static void AddFailedPart(Dictionary<string, object> data, Guid refundId, Guid failedPartId)
    {
        var keys = ReadKeys(data);
        if (keys.Contains(refundId.ToString("N")))
        {
            keys.Add(failedPartId.ToString("N"));
            WriteKeys(data, keys);
            return;
        }

        TaxProviderLedger.AddFailedPart(data, refundId.ToString("N"), failedPartId.ToString("N"));
    }

    /// <summary>
    /// A refund that had failed was made after all. Another refund can have used its return since, so it counts as a new
    /// refund: what is still missing at the provider is then returned, which is nothing when the return was not used.
    /// </summary>
    public static void MadeAfterAll(Dictionary<string, object> data, Guid refundId)
    {
        // Without a total, the list is the only record of what was returned. No refund has used a return then.
        var keys = ReadKeys(data);
        if (data.ContainsKey(TaxLifecycleExtendedDataKeys.ReturnedTotal) && keys.Remove(refundId.ToString("N")))
        {
            keys.Add(GetEarlierKey(refundId));
            WriteKeys(data, keys);
        }
    }

    /// <summary>
    /// The reference of a return. A second return for one refund needs another one, or the provider takes it for the first.
    /// </summary>
    public static string GetReference(IReadOnlyDictionary<string, object> data, string invoiceNumber, Guid refundId, decimal returnedBefore)
    {
        var reference = $"{invoiceNumber}-refund-{refundId.ToString("N")[..12]}";
        return ReadKeys(data).Contains(GetEarlierKey(refundId))
            ? FormattableString.Invariant($"{reference}-{returnedBefore * 1000m:0}")
            : reference;
    }

    private static string GetEarlierKey(Guid refundId) => $"{refundId:N}-earlier";

    private static HashSet<string> ReadKeys(IReadOnlyDictionary<string, object>? data)
    {
        if (data == null ||
            !data.TryGetValue(Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds, out var raw) ||
            raw.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            return new HashSet<string>(JsonSerializer.Deserialize<List<string>>(json) ?? [], StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void WriteKeys(Dictionary<string, object> data, HashSet<string> keys) =>
        data[Constants.ExtendedDataKeys.TaxProviderRefundedPaymentIds] = JsonSerializer.Serialize(keys);
}
