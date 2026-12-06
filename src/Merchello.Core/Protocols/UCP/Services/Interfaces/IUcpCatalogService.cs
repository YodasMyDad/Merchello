using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.UCP.Dtos.Catalog;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Settings.Models;

namespace Merchello.Core.Protocols.UCP.Services.Interfaces;

/// <summary>
/// Implements UCP v2026-08-25 Catalog Search and Catalog Lookup capabilities
/// (<c>dev.ucp.shopping.catalog.search</c> and <c>dev.ucp.shopping.catalog.lookup</c>).
/// </summary>
public interface IUcpCatalogService
{
    Task<ProtocolResponse> SearchAsync(
        UcpCatalogSearchRequestDto request,
        AgentIdentity? agentIdentity,
        string protocolVersion,
        string publicBaseUrl,
        IReadOnlyDictionary<string, List<UcpCapability>> businessCapabilities,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct = default);

    Task<ProtocolResponse> LookupAsync(
        UcpCatalogLookupRequestDto request,
        AgentIdentity? agentIdentity,
        string protocolVersion,
        string publicBaseUrl,
        IReadOnlyDictionary<string, List<UcpCapability>> businessCapabilities,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct = default);

    Task<ProtocolResponse> GetProductAsync(
        UcpCatalogGetProductRequestDto request,
        AgentIdentity? agentIdentity,
        string protocolVersion,
        string publicBaseUrl,
        IReadOnlyDictionary<string, List<UcpCapability>> businessCapabilities,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct = default);
}
