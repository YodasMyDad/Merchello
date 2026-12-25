using Merchello.Core.Settings.Dtos;

namespace Merchello.Core.Settings.Services.Parameters;

public class ChangeStoreConfigurationParameters
{
    /// <summary>
    /// The store the settings were loaded from, or null to skip that check.
    /// </summary>
    public string? StoreKey { get; init; }

    public required IReadOnlyList<StoreSettingChangeDto> Changes { get; init; }

    /// <summary>
    /// Whether the caller may change the checkout script and the MCP server settings.
    /// </summary>
    public bool CanChangeAdministratorSettings { get; init; }
}
