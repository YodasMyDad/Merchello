using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Reads the attempts that an invoice keeps in its <see cref="Invoice.ExtendedData"/>.
/// </summary>
internal static class StoredAttempts
{
    /// <param name="invoice">The invoice.</param>
    /// <param name="key">Where the attempts are.</param>
    /// <param name="createUnknown">
    /// Makes an attempt whose outcome is unknown. It stands for attempts that cannot be read, because those never count as none.
    /// </param>
    internal static List<T> Read<T>(Invoice invoice, string key, Func<T> createUnknown)
        where T : class
    {
        if (!invoice.ExtendedData.TryGetValue(key, out var value) ||
            value.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            var attempts = JsonSerializer.Deserialize<List<T?>>(json) ?? [];
            if (!attempts.Contains(null))
            {
                return attempts!;
            }
        }
        catch (JsonException)
        {
            // Handled below
        }

        StaticApplicationLogging.CreateLogger(typeof(StoredAttempts)).LogError("{Key} of invoice {InvoiceId} cannot be read. Its outcome counts as unknown.", key, invoice.Id);
        return [createUnknown()];
    }
}
