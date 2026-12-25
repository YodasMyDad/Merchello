using System.Text.Json;
using Merchello.Core.Accounting.Models;

namespace Merchello.Core.Shared.Helpers;

/// <summary>
/// The notes of an invoice are saved as one value, so whoever read them a while ago would undo what others wrote since.
/// </summary>
internal static class InvoiceNoteMerger
{
    /// <summary>
    /// Makes the changes between <paramref name="before"/> and <paramref name="after"/> in <paramref name="current"/>.
    /// Notes are normally only added. When both sides changed older notes as well, those of <paramref name="after"/> count.
    /// </summary>
    internal static List<InvoiceNote> Merge(List<InvoiceNote> current, List<InvoiceNote> before, List<InvoiceNote> after)
    {
        if (StartsWith(after, before))
        {
            return [.. current, .. after.Skip(before.Count)];
        }

        return StartsWith(current, before) ? [.. after, .. current.Skip(before.Count)] : after;
    }

    private static bool StartsWith(List<InvoiceNote> notes, List<InvoiceNote> first) =>
        notes.Count >= first.Count &&
        notes.Zip(first).All(pair => string.Equals(
            JsonSerializer.Serialize(pair.First), JsonSerializer.Serialize(pair.Second), StringComparison.Ordinal));
}
