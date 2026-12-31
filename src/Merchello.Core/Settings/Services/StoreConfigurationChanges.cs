using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Settings.Services;

/// <summary>
/// Applies single setting changes to a <see cref="StoreConfigurationDto"/> and tells whether two of them are equal.
/// </summary>
internal static class StoreConfigurationChanges
{
    private const string AdministratorScriptField = "checkout.customScriptUrl";
    private const string AdministratorSection = "mcp";

    /// <summary>
    /// Values that <see cref="StoreConfigurationDto"/> only reports. A save does not change them.
    /// </summary>
    private static readonly string[] ReadOnlyFields =
    [
        "version",
        "storeKey",
        "store.logoUrl",
        "store.isCurrencyLocked",
        "store.storeMode",
        "store.defaultWarehouseId",
        "store.setupCompleted",
        "checkout.headerBackgroundImageUrl"
    ];

    /// <summary>
    /// Changes when any setting that can be saved changes. Equal on every server.
    /// </summary>
    public static string GetVersion(StoreConfigurationDto configuration) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(ToEditableJson(configuration), FieldChanges.JsonOptions)));

    public static bool ChangesAdministratorSettings(StoreConfigurationDto current, StoreConfigurationDto target)
    {
        var before = ToEditableJson(current);
        var after = ToEditableJson(target);
        return !JsonNode.DeepEquals(
                   FieldChanges.Find(before, AdministratorScriptField),
                   FieldChanges.Find(after, AdministratorScriptField)) ||
               !JsonNode.DeepEquals(before[AdministratorSection], after[AdministratorSection]);
    }

    /// <summary>
    /// Returns <paramref name="current"/> with the changes in it, or null with errors in <paramref name="result"/>.
    /// </summary>
    public static StoreConfigurationDto? Apply<T>(
        StoreConfigurationDto current,
        IReadOnlyList<StoreSettingChangeDto> changes,
        CrudResult<T> result)
    {
        var configuration = FieldChanges.Apply(current, changes, ReadOnlyFields, result);
        if (configuration != null)
        {
            configuration.StoreKey = current.StoreKey;
        }

        return configuration;
    }

    public static AdministratorRequiredMessage CreateAdministratorRequiredMessage() => new()
    {
        ResultMessageType = ResultMessageType.Error,
        Message = "Only an administrator can change the checkout script and the MCP server settings."
    };

    private static JsonObject ToEditableJson(StoreConfigurationDto configuration) =>
        FieldChanges.ToEditableJson(configuration, ReadOnlyFields);
}
