using Merchello.Core.Settings.Dtos;

namespace Merchello.Core.Settings.Models;

public class StoreConfigurationChangeResult
{
    /// <summary>
    /// The settings that this save replaced.
    /// </summary>
    public required StoreConfigurationDto Previous { get; init; }

    public required StoreConfigurationDto Current { get; init; }
}
