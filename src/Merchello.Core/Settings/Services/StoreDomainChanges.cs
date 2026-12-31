using System.Text.Json;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Settings.Services;

/// <summary>
/// Applies single changes to the domain bindings of a store, and refuses a binding that somebody else changed.
/// </summary>
internal static class StoreDomainChanges
{
    /// <summary>
    /// Changes <paramref name="domains"/>, or returns false with errors in <paramref name="result"/>.
    /// </summary>
    /// <param name="domains">The bindings of the store as they are now.</param>
    /// <param name="findOtherStoreConflict">Returns an error when another store already has this address.</param>
    public static bool Apply(
        List<MerchelloStoreDomain> domains,
        ChangeStoreDomainsParameters parameters,
        MerchelloStoreFactory storeFactory,
        Func<MerchelloStoreDomain, string?> findOtherStoreConflict,
        CrudResult<List<MerchelloStoreDomain>> result)
    {
        var liveDomains = domains.Select(ToDto).ToList();
        bool Refuse(string message)
        {
            result.Messages.Add(new StoreSettingConflictMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = message,
                Conflict = new StoreSettingConflictDto
                {
                    Field = "domains",
                    ExpectedValue = JsonSerializer.SerializeToElement<object?>(null),
                    CurrentValue = JsonSerializer.SerializeToElement(liveDomains, FieldChanges.JsonOptions)
                }
            });
            return false;
        }

        MerchelloStoreDomain Create(StoreDomainInput input) => storeFactory.CreateDomain(
            parameters.StoreId,
            input.UmbracoRootKey,
            input.Hostname,
            input.PathPrefix,
            input.Culture,
            input.IsPrimary);

        var choosesPrimary = false;
        foreach (var change in parameters.Changes.OrderBy(c => c.Value != null))
        {
            var live = change.Id.HasValue ? domains.FirstOrDefault(d => d.Id == change.Id.Value) : null;
            var expected = change.ExpectedValue == null ? null : Create(change.ExpectedValue);
            if (change.Value == null)
            {
                if (live == null)
                {
                    continue;
                }

                if (expected != null && !IsSameBinding(live, expected))
                {
                    return Refuse($"The domain '{Describe(live)}' was changed by somebody else. Nothing was saved. Check it and remove it again.");
                }

                domains.Remove(live);
                continue;
            }

            var target = Create(change.Value);
            if (!target.UmbracoRootKey.HasValue && target.Hostname == null && target.PathPrefix == null)
            {
                result.AddErrorMessage("A domain needs a hostname, a path prefix or an Umbraco site root.");
                return false;
            }

            if (change.Id.HasValue && live == null)
            {
                return Refuse($"The domain '{Describe(expected ?? target)}' was removed by somebody else. Nothing was saved. Check it and save again.");
            }

            if (live != null && !IsSameBinding(live, target) && expected != null && !IsSameBinding(live, expected))
            {
                return Refuse($"The domain '{Describe(live)}' was changed by somebody else. Nothing was saved. Check it and save again.");
            }

            if (findOtherStoreConflict(target) is { } conflictMessage)
            {
                result.AddErrorMessage(conflictMessage);
                return false;
            }

            choosesPrimary |= target.IsPrimary;
            if (live == null)
            {
                // The same domain added by two people, or a repeated request, must not become two rows
                if (domains.FirstOrDefault(d => IsSameAddress(d, target)) is { } alreadyAdded)
                {
                    alreadyAdded.IsPrimary |= target.IsPrimary;
                    continue;
                }

                domains.Add(target);
                continue;
            }

            if (!IsSameBinding(live, target))
            {
                live.UmbracoRootKey = target.UmbracoRootKey;
                live.Hostname = target.Hostname;
                live.PathPrefix = target.PathPrefix;
                live.Culture = target.Culture;
                live.IsPrimary = target.IsPrimary;
                live.DateUpdatedUtc = DateTime.UtcNow;
            }
        }

        if (choosesPrimary && domains.Count(d => d.IsPrimary) > 1)
        {
            return Refuse("Somebody else chose another primary domain. Nothing was saved. Check the primary domain and save again.");
        }

        if (domains.Count > 0 && !domains.Any(d => d.IsPrimary))
        {
            domains[0].IsPrimary = true;
            domains[0].DateUpdatedUtc = DateTime.UtcNow;
        }

        return true;
    }

    private static bool IsSameBinding(MerchelloStoreDomain left, MerchelloStoreDomain right) =>
        IsSameAddress(left, right) && left.IsPrimary == right.IsPrimary;

    private static bool IsSameAddress(MerchelloStoreDomain left, MerchelloStoreDomain right) =>
        (left.UmbracoRootKey ?? Guid.Empty) == (right.UmbracoRootKey ?? Guid.Empty) &&
        string.Equals(left.Hostname?.Trim() ?? string.Empty, right.Hostname?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.Culture?.Trim() ?? string.Empty, right.Culture?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(
            MerchelloMultiStoreService.NormalizeConflictPrefix(left.PathPrefix),
            MerchelloMultiStoreService.NormalizeConflictPrefix(right.PathPrefix),
            StringComparison.OrdinalIgnoreCase);

    private static string Describe(MerchelloStoreDomain domain)
    {
        var address = $"{domain.Hostname}{domain.PathPrefix}";
        return address.Length > 0 ? address : domain.UmbracoRootKey?.ToString() ?? string.Empty;
    }

    private static StoreDomainDto ToDto(MerchelloStoreDomain domain) => new()
    {
        Id = domain.Id,
        StoreId = domain.StoreId,
        UmbracoRootKey = domain.UmbracoRootKey,
        Hostname = domain.Hostname,
        PathPrefix = domain.PathPrefix,
        Culture = domain.Culture,
        IsPrimary = domain.IsPrimary
    };
}
