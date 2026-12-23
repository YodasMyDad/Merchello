using Merchello.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Finds what an erasure or delete left alone, because an address in it can also be read as someone else's.
/// </summary>
internal static class PossibleAddressFinder
{
    private const int MaxNamed = 20;

    /// <summary>
    /// For the caller to tell staff, right before the changes are saved. Null when there is nothing to check.
    /// </summary>
    public static string? GetWarning(MerchelloDbContext db, IReadOnlyCollection<string> emails)
    {
        var holders = db.ChangeTracker.Entries()
            .Where(e => e.State != EntityState.Deleted &&
                        e.Properties.Any(p => PersonalDataText.FindEmail(GetStoredText(p), emails) == PersonalDataMatch.Possible))
            .Select(e => $"{e.Metadata.ClrType.Name} {string.Join(' ', e.Properties.Where(p => p.Metadata.IsPrimaryKey()).Select(p => p.CurrentValue))}")
            .Distinct()
            .ToList();
        if (holders.Count == 0)
        {
            return null;
        }

        var more = holders.Count > MaxNamed ? $" and {holders.Count - MaxNamed} more" : string.Empty;
        return $"These may still hold this customer's address, but it can also be read as someone else's, so it was not changed: {string.Join(", ", holders.Take(MaxNamed))}{more}. " +
               "Please check them yourself.";
    }

    private static string? GetStoredText(PropertyEntry property) => property.CurrentValue switch
    {
        null => null,
        string text => text,
        var value => property.Metadata.GetTypeMapping().Converter?.ConvertToProvider(value) as string
    };
}
