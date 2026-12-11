using System.ComponentModel;

namespace Merchello.AI.Tools;

/// <summary>
/// Arguments for <see cref="GetHealthChecksTool"/>.
/// </summary>
public sealed record GetHealthChecksArgs(
    [property: Description("Optional specific health check alias to execute. Leave empty to list or run all checks.")]
    string? Alias = null,
    [property: Description("When true, executes matching health checks and returns live status results. Defaults to true.")]
    bool RunChecks = true,
    [property: Description("Optional Merchello store key (e.g. 'uk-store') or store GUID. Omit to use the active store.")]
    string? StoreKey = null);
