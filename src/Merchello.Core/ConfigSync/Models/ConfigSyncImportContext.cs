namespace Merchello.Core.ConfigSync.Models;

/// <summary>
/// Who asks for a configuration import, and which changes they may make. An import needs the same permissions as making
/// each change by hand, so a caller that acts for a person or an API key must fill in the rights. The defaults are for
/// code that a developer or the server itself runs, such as uSync and Deploy.
/// </summary>
public class ConfigSyncImportContext
{
    /// <summary>
    /// Where the import comes from, for the audit trail. See <see cref="ConfigSyncImportSources"/>. When <c>null</c>, the
    /// audit trail works it out from the request, for example "Backoffice" or "API".
    /// </summary>
    public string? Source { get; init; }

    /// <summary>May change store settings, order statuses, return reasons, documents and emails.</summary>
    public bool CanChangeSettings { get; init; } = true;

    /// <summary>May see markets. Without it, the result says that a market changes, but not how.</summary>
    public bool CanSeeMarkets { get; init; } = true;

    /// <summary>May change markets.</summary>
    public bool CanChangeMarkets { get; init; } = true;

    /// <summary>May change tax groups, which all stores share.</summary>
    public bool CanChangeTaxGroups { get; init; } = true;

    /// <summary>May change settings that need an Administrator: the custom checkout script.</summary>
    public bool CanChangeAdministratorSettings { get; init; } = true;
}
