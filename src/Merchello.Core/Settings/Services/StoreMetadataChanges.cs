using System.Text.Json;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Settings.Services;

internal static class StoreMetadataChanges
{
    private static readonly string[] SeparateFields = ["allowedUserGroupKeys"];

    public static bool ChoosesDefaultStore(ChangeStoreMetadataParameters parameters) =>
        parameters.CanChangeAdministratorFields &&
        parameters.Changes.Any(change =>
            string.Equals(change.Field?.Trim(), "isDefault", StringComparison.OrdinalIgnoreCase) &&
            change.Value.ValueKind == JsonValueKind.True);

    /// <summary>
    /// Applies the changes to the store as it is now. Returns null with errors in <paramref name="result"/> when they
    /// are not allowed.
    /// </summary>
    public static UpdateStoreMetadataParameters? Apply(
        MerchelloStore store,
        ChangeStoreMetadataParameters parameters,
        CrudResult<MerchelloStore> result)
    {
        var current = new UpdateStoreMetadataDto
        {
            DisplayName = store.GetDisplayNameOrFallback(),
            IsActive = store.IsActive,
            IsDefault = store.IsDefault,
            SortOrder = store.SortOrder,
            StoreMode = store.StoreMode
        };
        var target = FieldChanges.Apply(current, parameters.Changes, SeparateFields, result);
        if (target == null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(target.DisplayName))
        {
            result.AddErrorMessage("Display name is required.");
            return null;
        }

        var changesGroups = parameters.AddAllowedUserGroupKeys.Count > 0 || parameters.RemoveAllowedUserGroupKeys.Count > 0;
        if (!parameters.CanChangeAdministratorFields &&
            (changesGroups || target.IsActive != store.IsActive || target.IsDefault != store.IsDefault))
        {
            result.Messages.Add(new AdministratorRequiredMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Only an administrator can archive or reactivate a store, make it the default or choose its user groups."
            });
            return null;
        }

        return new UpdateStoreMetadataParameters
        {
            StoreId = store.Id,
            DisplayName = target.DisplayName,
            IsActive = target.IsActive,
            IsDefault = target.IsDefault,
            SortOrder = target.SortOrder,
            StoreMode = target.StoreMode,
            AllowedUserGroupKeys = changesGroups
                ? (store.AllowedUserGroupKeys ?? [])
                    .Except(parameters.RemoveAllowedUserGroupKeys)
                    .Union(parameters.AddAllowedUserGroupKeys)
                    .ToList()
                : null
        };
    }
}
