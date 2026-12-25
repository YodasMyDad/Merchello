using System.Diagnostics.CodeAnalysis;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Merchello.AI.Tools;

internal static class MerchelloAIToolResults
{
    internal static object Unauthorized(string? requiredPermission = null) => new
    {
        error = string.IsNullOrWhiteSpace(requiredPermission)
            ? "Unauthorized: access to the Merchello backoffice section is required to use this tool."
            : $"Unauthorized: Merchello permission '{requiredPermission}' is required to use this tool."
    };

    internal static object UnauthorizedStore() => new
    {
        error = "Unauthorized: you do not have access to the active Merchello store."
    };

    /// <summary>
    /// Verifies that the authenticated backoffice user has access to the active Merchello store
    /// whenever multi-store services or the concrete <see cref="MerchelloAIToolAuthorizer"/> are active.
    /// </summary>
    internal static async Task<object?> EnsureActiveStoreAccessAsync(
        IServiceProvider scopedServices,
        IMerchelloAIToolAuthorizer authorizer,
        CancellationToken cancellationToken)
    {
        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();
        if (authorizer is not MerchelloAIToolAuthorizer && storeContext is null && multiStoreService is null)
        {
            return null;
        }

        var activeStoreId = storeContext?.CurrentStoreId ?? Guid.Empty;
        if (!await authorizer.HasStoreAccessAsync(activeStoreId, cancellationToken))
        {
            return UnauthorizedStore();
        }

        return null;
    }

    /// <summary>
    /// Verifies that the authenticated backoffice user has access to a specific entity's store
    /// whenever multi-store services or the concrete <see cref="MerchelloAIToolAuthorizer"/> are active.
    /// </summary>
    internal static async Task<bool> HasEntityStoreAccessAsync(
        IServiceProvider scopedServices,
        IMerchelloAIToolAuthorizer authorizer,
        Guid? entityStoreId,
        CancellationToken cancellationToken)
    {
        var storeContext = scopedServices.GetService<IStoreContext>();
        var multiStoreService = scopedServices.GetService<IMerchelloMultiStoreService>();

        // Enforce active single-store scope match first so an explicit storeKey (or Store B scope)
        // never returns entities owned by the Default Store (StoreId == null) or another store.
        if (storeContext is { IsAllStoresScope: false } activeStoreContext &&
            activeStoreContext.CurrentStoreId != Guid.Empty &&
            !entityStoreId.MatchesStoreScope(activeStoreContext))
        {
            return false;
        }

        // Resolve legacy StoreId == null (or Guid.Empty) directly to the Default Store ID
        // rather than falling back to ambient storeContext.CurrentStoreId.
        if (!entityStoreId.HasValue || entityStoreId.Value == Guid.Empty)
        {
            if (multiStoreService is not null)
            {
                var defaultStore = await multiStoreService.GetDefaultStoreAsync(cancellationToken);
                if (defaultStore is null)
                {
                    return false;
                }

                return await authorizer.HasStoreAccessAsync(defaultStore.Id, cancellationToken);
            }

            return await authorizer.HasStoreAccessAsync(Guid.Empty, cancellationToken);
        }

        return await authorizer.HasStoreAccessAsync(entityStoreId.Value, cancellationToken);
    }

    internal static object NotFound(string message) => new
    {
        error = message
    };

    internal static object InvalidArgument(string message) => new
    {
        error = message
    };

    /// <summary>
    /// Reads an optional filter by the names of <typeparamref name="TEnum"/>. A value that is not one of them gives an
    /// error: ignoring it would present the unfiltered list as the answer. Numbers are refused, because they can stand
    /// for a value that does not exist.
    /// </summary>
    internal static bool TryParseFilter<TEnum>(
        string? value,
        string argumentName,
        out TEnum? parsed,
        [NotNullWhen(false)] out object? error)
        where TEnum : struct, Enum
    {
        parsed = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var names = Enum.GetNames<TEnum>();
        if (names.FirstOrDefault(n => n.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase)) is not { } name)
        {
            error = InvalidArgument($"Invalid {argumentName} '{value}'. Valid values: {string.Join(", ", names)}.");
            return false;
        }

        parsed = Enum.Parse<TEnum>(name);
        return true;
    }

    /// <summary>
    /// Tells the assistant that details are missing on purpose, so that it does not report them as absent or as zero.
    /// </summary>
    internal static string? GetWithheldNote(string details, bool isAllowed, string requiredPermission) =>
        isAllowed ? null : $"{details} left out: this needs the Merchello permission '{requiredPermission}'.";

    /// <summary>
    /// Joins the notes of a result that has details from several areas.
    /// </summary>
    internal static string? JoinWithheldNotes(params string?[] notes)
    {
        var joined = string.Join(" ", notes.Where(note => note is not null));
        return joined.Length == 0 ? null : joined;
    }

    internal static string? GetWithheldCustomerNote(bool canReadCustomerPii) =>
        GetWithheldNote(
            "Customer names and full email addresses cannot be searched and are",
            canReadCustomerPii,
            MerchelloPermissions.Customers.Read);
}
