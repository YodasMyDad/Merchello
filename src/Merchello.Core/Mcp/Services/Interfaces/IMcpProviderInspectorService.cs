using Merchello.Core.Shared.Providers;

namespace Merchello.Core.Mcp.Services.Interfaces;

/// <summary>
/// Shared, zero-secret provider inspection service reused by MCP read tools, MCP handoff staging,
/// and Umbraco.AI companion tools.
/// </summary>
public interface IMcpProviderInspectorService
{
    Task<object> ListAvailableProvidersAsync(string category, CancellationToken ct = default);

    Task<object> ListConfiguredProvidersAsync(string category, CancellationToken ct = default);

    Task<(bool Found, object? Details, IReadOnlyList<ProviderConfigurationField> Fields, string? ErrorMessage)> GetProviderFieldsAsync(
        string category,
        string alias,
        string baseUrl,
        CancellationToken ct = default);
}
