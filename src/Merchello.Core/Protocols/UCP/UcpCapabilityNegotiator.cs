using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.UCP.Models;

namespace Merchello.Core.Protocols.UCP;

/// <summary>
/// Implements the UCP v2026-08-25 Capability Intersection Algorithm, multi-parent transitive
/// orphan pruning, namespace authority binding validation, and operation-scoped response filtering.
/// </summary>
public static class UcpCapabilityNegotiator
{
    /// <summary>
    /// Validates UCP namespace authority binding: for any capability whose schema URL is provided,
    /// the reversed reverse-domain prefix of the capability name must match the host of the schema URL
    /// (e.g., <c>dev.ucp.*</c> -> <c>ucp.dev</c> or <c>*.ucp.dev</c>).
    /// </summary>
    public static bool ValidateNamespaceAuthorityBinding(string capabilityName, string? schemaUrl)
    {
        if (string.IsNullOrWhiteSpace(capabilityName) || string.IsNullOrWhiteSpace(schemaUrl))
        {
            return true;
        }

        if (!Uri.TryCreate(schemaUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = capabilityName.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        // Reverse-domain authority: first 2+ labels reversed must match host or a suffix of host
        // e.g. dev.ucp.shopping.checkout -> ucp.dev; com.example.shop.x -> example.com or shop.example.com
        var host = uri.Host.ToLowerInvariant();
        for (var prefixLen = 2; prefixLen <= parts.Length; prefixLen++)
        {
            var expectedDomain = string.Join('.', parts.Take(prefixLen).Reverse()).ToLowerInvariant();
            if (string.Equals(host, expectedDomain, StringComparison.Ordinal) ||
                host.EndsWith("." + expectedDomain, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the negotiated capability map for a manifest given an agent's capabilities (and optional versions).
    /// Performs exact version matching when versions are supplied, selects the latest mutual version,
    /// and iteratively prunes extensions whose parent capability is absent from the intersection.
    /// </summary>
    public static Dictionary<string, List<UcpCapability>> ComputeIntersection(
        IReadOnlyDictionary<string, List<UcpCapability>> businessCapabilities,
        IReadOnlyList<string> agentCapabilities,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? agentCapabilityVersions = null)
    {
        var agentSet = new HashSet<string>(agentCapabilities, StringComparer.OrdinalIgnoreCase);
        var negotiated = new Dictionary<string, List<UcpCapability>>(StringComparer.Ordinal);

        // Step 1: Match capability names + exact version pairs (latest mutual version wins)
        foreach (var (capName, businessEntries) in businessCapabilities)
        {
            if (!agentSet.Contains(capName) || businessEntries.Count == 0)
            {
                continue;
            }

            IReadOnlyList<string>? agentVersions = null;
            if (agentCapabilityVersions != null)
            {
                foreach (var (k, v) in agentCapabilityVersions)
                {
                    if (string.Equals(k, capName, StringComparison.OrdinalIgnoreCase))
                    {
                        agentVersions = v;
                        break;
                    }
                }
            }

            List<UcpCapability> matchedEntries;
            if (agentVersions is { Count: > 0 })
            {
                var agentVersionSet = new HashSet<string>(agentVersions, StringComparer.Ordinal);
                var mutual = businessEntries
                    .Where(e => agentVersionSet.Contains(e.Version))
                    .OrderByDescending(e => e.Version, StringComparer.Ordinal)
                    .ToList();

                if (mutual.Count == 0)
                {
                    continue;
                }

                // Select entries matching the latest mutual version
                var latestVersion = mutual[0].Version;
                matchedEntries = mutual.Where(e => string.Equals(e.Version, latestVersion, StringComparison.Ordinal)).ToList();
            }
            else
            {
                matchedEntries = businessEntries.ToList();
            }

            negotiated[capName] = matchedEntries;
        }

        // Step 2: Iteratively prune orphaned extensions (supports both single-parent and multi-parent extends)
        bool removedAny;
        do
        {
            removedAny = false;
            var activeNames = new HashSet<string>(negotiated.Keys, StringComparer.OrdinalIgnoreCase);
            var toRemove = new List<string>();

            foreach (var (capName, entries) in negotiated)
            {
                var parents = entries
                    .SelectMany(e => e.GetExtendedParents())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (parents.Count > 0 && !parents.Any(p => activeNames.Contains(p)))
                {
                    toRemove.Add(capName);
                }
            }

            foreach (var key in toRemove)
            {
                negotiated.Remove(key);
                removedAny = true;
            }
        }
        while (removedAny);

        return negotiated;
    }

    /// <summary>
    /// Builds the operation-scoped <c>ucp.capabilities</c> map for API responses per UCP v2026-08-25:
    /// - Checkout responses: checkout + checkout extensions only (NO cart/order/catalog)
    /// - Cart responses: cart + cart extensions only (NO checkout/fulfillment/order/ap2)
    /// - Order responses: order only
    /// - Catalog responses: catalog.search/lookup (+ fulfillment if negotiated)
    /// </summary>
    public static Dictionary<string, List<UcpResponseCapability>> BuildOperationResponseCapabilities(
        UcpOperationScope scope,
        IReadOnlyDictionary<string, List<UcpCapability>> businessCapabilities,
        AgentIdentity? agentIdentity)
    {
        var effective = agentIdentity?.Capabilities is { Count: > 0 }
            ? ComputeIntersection(businessCapabilities, agentIdentity.Capabilities, agentIdentity.CapabilityVersions)
            : businessCapabilities.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToList(), StringComparer.Ordinal);

        var allowedRoot = scope switch
        {
            UcpOperationScope.Checkout => UcpCapabilityNames.Checkout,
            UcpOperationScope.Cart => UcpCapabilityNames.Cart,
            UcpOperationScope.Order => UcpCapabilityNames.Order,
            UcpOperationScope.CatalogSearch => UcpCapabilityNames.CatalogSearch,
            UcpOperationScope.CatalogLookup => UcpCapabilityNames.CatalogLookup,
            _ => UcpCapabilityNames.Checkout
        };

        var result = new Dictionary<string, List<UcpResponseCapability>>(StringComparer.Ordinal);

        // Include the operation's root capability
        if (TryGetCapability(effective, allowedRoot, out var rootKey, out var rootEntries))
        {
            result[rootKey] = rootEntries.Select(e => new UcpResponseCapability { Version = e.Version, Id = e.Id }).ToList();
        }
        else if (TryGetCapability(businessCapabilities, allowedRoot, out var fallbackKey, out var fallbackEntries))
        {
            result[fallbackKey] = fallbackEntries.Select(e => new UcpResponseCapability { Version = e.Version, Id = e.Id }).ToList();
        }

        // Include only negotiated extensions whose declared parents include this operation's root capability
        foreach (var (capName, entries) in effective)
        {
            if (string.Equals(capName, allowedRoot, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parents = entries.SelectMany(e => e.GetExtendedParents()).ToList();
            if (parents.Any(p => string.Equals(p, allowedRoot, StringComparison.OrdinalIgnoreCase)))
            {
                result[capName] = entries.Select(e => new UcpResponseCapability { Version = e.Version, Id = e.Id }).ToList();
            }
        }

        return result;
    }

    private static bool TryGetCapability(
        IReadOnlyDictionary<string, List<UcpCapability>> map,
        string name,
        out string matchedKey,
        out List<UcpCapability> entries)
    {
        foreach (var (k, v) in map)
        {
            if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase) && v.Count > 0)
            {
                matchedKey = k;
                entries = v;
                return true;
            }
        }

        matchedKey = string.Empty;
        entries = [];
        return false;
    }
}
