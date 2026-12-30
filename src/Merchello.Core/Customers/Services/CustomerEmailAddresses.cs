using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// The email addresses on a customer's records, by what an export, an erasure or a delete may use them for.
/// </summary>
/// <remarks>
/// An order can carry the address of another customer: a partner's wallet paid for it, or staff entered a shared accounts
/// mailbox. That address must not lead to the other customer's records.
/// </remarks>
internal sealed class CustomerEmailAddresses
{
    private const int ChunkSize = 500;

    private readonly HashSet<string> _searchable;
    private readonly HashSet<string> _onlyOfOthers;

    private CustomerEmailAddresses(
        HashSet<string> all,
        HashSet<string> own,
        HashSet<string> ofOthers,
        IEnumerable<Invoice> invoices)
    {
        All = all;
        _onlyOfOthers = ofOthers.Where(e => !own.Contains(e)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _searchable = all.Where(e => !_onlyOfOthers.Contains(e)).Select(e => e.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        Searchable = [.. _searchable];
        Unshared = [.. _searchable.Where(e => !ofOthers.Contains(e))];
        Own = [.. Unshared.Where(own.Contains)];
        OrdersWithAddressOfOther = invoices
            .Where(i => IsOfOtherCustomer(i.BillingAddress?.Email) || IsOfOtherCustomer(i.ShippingAddress?.Email))
            .Select(i => i.InvoiceNumber)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Every address found. Only for text inside the customer's own records, because one can be another customer's.
    /// </summary>
    public IReadOnlyCollection<string> All { get; }

    /// <summary>
    /// In lower case, to find records that do not name a customer. Leaves out the account address of another customer.
    /// Limit the search to records without an owner, and check the result with <see cref="IsSearchable"/>.
    /// </summary>
    public List<string> Searchable { get; }

    /// <summary>
    /// The searchable addresses without an account address of another customer. They only differ for the address of a
    /// merged account that a new customer uses now.
    /// </summary>
    public List<string> Unshared { get; }

    /// <summary>
    /// The account address and those of merged accounts. These may also be taken out of the records of other customers.
    /// </summary>
    public List<string> Own { get; }

    /// <summary>
    /// The numbers of the customer's orders that carry the address of another customer.
    /// </summary>
    public List<string> OrdersWithAddressOfOther { get; }

    /// <summary>
    /// Compares exactly. SQL Server also finds jo@straße.example when it looks for jo@strasse.example.
    /// </summary>
    public bool IsSearchable(string? email) =>
        !string.IsNullOrWhiteSpace(email) && _searchable.Contains(email.Trim().ToLowerInvariant());

    /// <summary>
    /// True for the account address of another customer that was never this customer's own.
    /// </summary>
    public bool IsOfOtherCustomer(string? email) =>
        !string.IsNullOrWhiteSpace(email) && _onlyOfOthers.Contains(email.Trim());

    /// <summary>
    /// For the staff member who erases or deletes the customer. Null when every address is the customer's own.
    /// </summary>
    public string? GetWarning() => (_onlyOfOthers.Count, OrdersWithAddressOfOther) switch
    {
        (0, _) => null,
        (_, []) => "A record of this customer carried the email address of another customer. That customer's own records were not changed.",
        (_, [var number]) => $"Order {number} carried the email address of another customer. That customer's own records were not changed.",
        (_, var numbers) => $"Orders {string.Join(", ", numbers)} carried the email address of another customer. That customer's own records were not changed."
    };

    /// <summary>
    /// The customer, and the customers that were merged into it.
    /// </summary>
    public static List<Guid> GetCustomerIds(Guid customerId, Dictionary<string, object>? extendedData) =>
        GetTexts(extendedData, CustomerMergeService.MergedFromExtendedDataKey)
            .Select(text => Guid.TryParse(text, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Append(customerId)
            .Distinct()
            .ToList();

    /// <param name="db">The database.</param>
    /// <param name="customerId">The customer.</param>
    /// <param name="accountEmail">The address of the customer record, from before it was erased.</param>
    /// <param name="extendedData">The extended data of the customer record. It names the merged accounts.</param>
    /// <param name="invoices">All invoices of the customer, with their addresses.</param>
    /// <param name="otherAddresses">Addresses from records that are gone already, such as a revoked card.</param>
    /// <param name="ct">A token to cancel the search.</param>
    public static async Task<CustomerEmailAddresses> FindAsync(
        MerchelloDbContext db,
        Guid customerId,
        string? accountEmail,
        Dictionary<string, object>? extendedData,
        IReadOnlyCollection<Invoice> invoices,
        IEnumerable<string?> otherAddresses,
        CancellationToken ct)
    {
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddIfReal(own, accountEmail);
        foreach (var mergedEmail in GetTexts(extendedData, CustomerMergeService.MergedFromEmailsExtendedDataKey))
        {
            AddIfReal(own, mergedEmail);
        }

        var all = new HashSet<string>(own, StringComparer.OrdinalIgnoreCase);
        foreach (var address in invoices.SelectMany(i => new[] { i.BillingAddress?.Email, i.ShippingAddress?.Email }).Concat(otherAddresses))
        {
            AddIfReal(all, address);
        }

        await AddFromRecordsAsync(db, customerId, GetCustomerIds(customerId, extendedData), all, ct);
        return new CustomerEmailAddresses(all, own, await FindOfOtherCustomersAsync(db, customerId, all, ct), invoices);
    }

    private static async Task<HashSet<string>> FindOfOtherCustomersAsync(
        MerchelloDbContext db,
        Guid customerId,
        HashSet<string> addresses,
        CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // SQLite only lowers the letters A to Z, so also look for the address as it was written.
        foreach (var chunk in addresses.Concat(addresses.Select(a => a.ToLowerInvariant())).Distinct(StringComparer.Ordinal).Chunk(ChunkSize))
        {
            var candidates = chunk.ToList();
            var emails = await db.Customers.AsNoTracking()
                .Where(c => c.Id != customerId && !c.IsAnonymized && (candidates.Contains(c.Email) || candidates.Contains(c.Email.ToLower())))
                .Select(c => c.Email)
                .ToListAsync(ct);
            found.UnionWith(emails.Where(email => addresses.Any(address => EmailAddressMatch.IsSame(address, email))).Select(email => email.Trim()));
        }

        return found;
    }

    private static void AddIfReal(HashSet<string> addresses, string? value)
    {
        var trimmed = value?.Trim();
        if (trimmed?.Contains('@') == true && !trimmed.EndsWith("@deleted.invalid", StringComparison.OrdinalIgnoreCase))
        {
            addresses.Add(trimmed);
        }
    }

    private static async Task AddFromRecordsAsync(
        MerchelloDbContext db,
        Guid customerId,
        IReadOnlyCollection<Guid> customerIds,
        HashSet<string> addresses,
        CancellationToken ct)
    {
        var abandonedEmails = await db.AbandonedCheckouts.AsNoTracking()
            .Where(a => a.CustomerId == customerId && a.Email != null)
            .Select(a => a.Email)
            .ToListAsync(ct);
        foreach (var email in abandonedEmails)
        {
            AddIfReal(addresses, email);
        }

        var customerBaskets = await db.Baskets.AsNoTracking()
            .Where(b => b.CustomerId == customerId)
            .Select(b => new { BillingEmail = b.BillingAddress.Email, ShippingEmail = b.ShippingAddress.Email })
            .ToListAsync(ct);
        foreach (var basket in customerBaskets)
        {
            AddIfReal(addresses, basket.BillingEmail);
            AddIfReal(addresses, basket.ShippingEmail);
        }

        var savedMethodEmails = await db.SavedPaymentMethods.AsNoTracking()
            .Where(m => m.CustomerId == customerId && m.BillingEmail != null)
            .Select(m => m.BillingEmail)
            .ToListAsync(ct);
        foreach (var email in savedMethodEmails)
        {
            AddIfReal(addresses, email);
        }

        var draftEmails = await db.DraftOrders.AsNoTracking()
            .Where(d => d.CustomerId == customerId)
            .Select(d => new
            {
                d.CustomerEmail,
                BillingEmail = d.BillingAddress.Email,
                ShippingEmail = d.ShippingAddress.Email
            })
            .ToListAsync(ct);
        foreach (var draft in draftEmails)
        {
            AddIfReal(addresses, draft.CustomerEmail);
            AddIfReal(addresses, draft.BillingEmail);
            AddIfReal(addresses, draft.ShippingEmail);
        }

        var reviewInvitationEmails = await db.ReviewInvitations.AsNoTracking()
            .Where(i => i.CustomerId == customerId)
            .Select(i => i.CustomerEmail)
            .ToListAsync(ct);
        foreach (var email in reviewInvitationEmails)
        {
            AddIfReal(addresses, email);
        }

        var backInStockEmails = await db.BackInStockSubscriptions.AsNoTracking()
            .Where(b => b.CustomerId == customerId)
            .Select(b => b.Email)
            .ToListAsync(ct);
        foreach (var email in backInStockEmails)
        {
            AddIfReal(addresses, email);
        }

        var productReviewEmails = await db.ProductReviews.AsNoTracking()
            .Where(r => r.CustomerId == customerId && r.AuthorEmail != null)
            .Select(r => r.AuthorEmail)
            .ToListAsync(ct);
        foreach (var email in productReviewEmails)
        {
            AddIfReal(addresses, email);
        }

        if (customerIds.Count > 0)
        {
            var auditRefs = await db.AuditTrailEntries.AsNoTracking()
                .Where(e => e.EntityType == "Customer" &&
                            customerIds.Contains(e.EntityId) &&
                            e.EntityReference != null)
                .Select(e => e.EntityReference)
                .ToListAsync(ct);
            foreach (var entityRef in auditRefs)
            {
                AddIfReal(addresses, entityRef);
            }
        }
    }

    private static List<string> GetTexts(Dictionary<string, object>? extendedData, string key)
    {
        List<string> values = [];
        if (extendedData == null || !extendedData.TryGetValue(key, out var raw) || raw == null)
        {
            return values;
        }

        if (raw is JsonElement element && element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var str = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    values.Add(str);
                }
            }

            return values;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is IEnumerable<string> stringList)
        {
            values.AddRange(stringList.Where(s => !string.IsNullOrWhiteSpace(s)));
        }
        else if (unwrapped is IEnumerable<object> objectList)
        {
            foreach (var item in objectList)
            {
                var str = item?.UnwrapJsonElement()?.ToString();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    values.Add(str);
                }
            }
        }
        else if (unwrapped is string jsonOrSingle && !string.IsNullOrWhiteSpace(jsonOrSingle))
        {
            if (jsonOrSingle.StartsWith('['))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<string>>(jsonOrSingle);
                    if (parsed != null)
                    {
                        values.AddRange(parsed.Where(s => !string.IsNullOrWhiteSpace(s)));
                    }
                }
                catch
                {
                    // Ignore malformed history payload
                }
            }
            else
            {
                values.Add(jsonOrSingle);
            }
        }

        return values;
    }
}
