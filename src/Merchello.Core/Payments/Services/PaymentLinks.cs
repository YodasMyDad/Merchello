using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The payment links of an invoice, kept in <see cref="Invoice.ExtendedData"/>: the current one, and those that Merchello
/// could not close at the gateway. See "Payment links" in docs/internal/subsystems/checkout-and-payments.md.
/// </summary>
internal static class PaymentLinks
{
    /// <summary>
    /// Tells the return page that the visitor comes from a payment link, so their browser may never have seen the checkout.
    /// </summary>
    internal const string ReturnSource = "link";

    internal const string UrlKey = "PaymentLink:Url";
    internal const string ProviderIdKey = "PaymentLink:ProviderId";
    internal const string ProviderAliasKey = "PaymentLink:ProviderAlias";
    internal const string ProviderDisplayNameKey = "PaymentLink:ProviderDisplayName";
    internal const string CreatedAtKey = "PaymentLink:CreatedAt";
    internal const string CreatedByKey = "PaymentLink:CreatedBy";
    internal const string AmountKey = "PaymentLink:Amount";
    internal const string CurrencyKey = "PaymentLink:Currency";
    internal const string StillLiveKey = "PaymentLink:StillLive";

    internal static PaymentLinkReference? GetCurrent(Invoice invoice) =>
        Read(invoice, ProviderIdKey) is { Length: > 0 } linkId
            ? new PaymentLinkReference
            {
                LinkId = linkId,
                ProviderAlias = Read(invoice, ProviderAliasKey),
                ProviderDisplayName = Read(invoice, ProviderDisplayNameKey)
            }
            : null;

    /// <summary>
    /// The links that Merchello tried to close and could not. The customer can still pay with them.
    /// </summary>
    internal static List<PaymentLinkReference> GetStillLive(Invoice invoice)
    {
        try
        {
            return Read(invoice, StillLiveKey) is { Length: > 0 } json
                ? JsonSerializer.Deserialize<List<PaymentLinkReference>>(json) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Every link the customer may still pay with.
    /// </summary>
    internal static List<PaymentLinkReference> GetOpen(Invoice invoice)
    {
        var links = GetStillLive(invoice);
        if (GetCurrent(invoice) is { } current && links.All(l => l.LinkId != current.LinkId))
        {
            links.Add(current);
        }

        return links;
    }

    internal static void SaveCurrent(Invoice invoice, PaymentLinkInfo link)
    {
        RemoveCurrent(invoice);
        invoice.ExtendedData[UrlKey] = link.PaymentUrl!;
        invoice.ExtendedData[ProviderIdKey] = link.ProviderLinkId!;
        invoice.ExtendedData[ProviderAliasKey] = link.ProviderAlias!;
        invoice.ExtendedData[ProviderDisplayNameKey] = link.ProviderDisplayName!;
        invoice.ExtendedData[CreatedAtKey] = link.CreatedAt!.Value.ToString("O");
        invoice.ExtendedData[AmountKey] = link.Amount!.Value.ToString(CultureInfo.InvariantCulture);
        invoice.ExtendedData[CurrencyKey] = link.CurrencyCode!;
        if (!string.IsNullOrEmpty(link.CreatedBy))
        {
            invoice.ExtendedData[CreatedByKey] = link.CreatedBy;
        }
    }

    /// <summary>
    /// Forgets a link that can no longer be paid.
    /// </summary>
    internal static void Remove(Invoice invoice, string linkId)
    {
        if (Read(invoice, ProviderIdKey) == linkId)
        {
            RemoveCurrent(invoice);
        }

        SaveStillLive(invoice, GetStillLive(invoice).Where(l => l.LinkId != linkId));
    }

    /// <returns>False when it was known already that this link is still live.</returns>
    internal static bool AddStillLive(Invoice invoice, PaymentLinkReference link, DateTime nowUtc)
    {
        var links = GetStillLive(invoice);
        var isNew = links.RemoveAll(l => l.LinkId == link.LinkId) == 0;
        SaveStillLive(invoice, links.Append(link with { CloseFailedUtc = nowUtc }));
        return isNew;
    }

    internal static string? Read(Invoice invoice, string key) =>
        invoice.ExtendedData.TryGetValue(key, out var value) ? value.UnwrapJsonElement() as string : null;

    private static void RemoveCurrent(Invoice invoice)
    {
        foreach (var key in (string[])[UrlKey, ProviderIdKey, ProviderAliasKey, ProviderDisplayNameKey, CreatedAtKey, CreatedByKey, AmountKey, CurrencyKey])
        {
            invoice.ExtendedData.Remove(key);
        }
    }

    private static void SaveStillLive(Invoice invoice, IEnumerable<PaymentLinkReference> links)
    {
        var list = links.ToList();
        if (list.Count == 0)
        {
            invoice.ExtendedData.Remove(StillLiveKey);
        }
        else
        {
            invoice.ExtendedData[StillLiveKey] = JsonSerializer.Serialize(list);
        }
    }
}
