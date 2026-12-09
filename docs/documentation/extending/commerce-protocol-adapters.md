---
description: Build a custom ICommerceProtocolAdapter to connect external agent and marketplace protocols to Merchello checkout, cart, catalog, and order flows with RFC 9421 or RFC 7797 signing.
---

# Creating Commerce Protocol Adapters

Commerce protocol adapters bridge external agent/marketplace protocols (such as UCP) and Merchello's checkout, cart, catalog, and order services. Implement [`ICommerceProtocolAdapter`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolAdapter.cs) — auto-discovered via [Extension Manager](extension-manager.md) (pass `pluginAssemblies` to `AddMerchello([...])` if in a separate class library).

## `ICommerceProtocolAdapter` Contract

| Group | Members |
| --- | --- |
| **Metadata & Discovery** | `CommerceProtocolAdapterMetadata Metadata` (`Alias`, `DisplayName`, `Version` `YYYY-MM-DD`, `Icon?`, `Description?`, `SupportsIdentityLinking`, `SupportsOrderWebhooks`, `SetupInstructions?`), `bool IsEnabled`, `Task<object> GenerateManifestAsync(ct)`, `Task<object?> NegotiateCapabilitiesAsync(object fullManifest, IReadOnlyList<string> agentCapabilities, ct)` |
| **Checkout Sessions** | `CreateSessionAsync(request, agent, ct)`, `GetSessionAsync(sessionId, agent, ct)`, `UpdateSessionAsync(sessionId, request, agent, ct)`, `CompleteSessionAsync(sessionId, paymentData, agent, ct)`, `CancelSessionAsync(sessionId, agent, ct)` → `Task<ProtocolResponse>` |
| **Orders & Payments** | `GetOrderAsync(orderId, agent, ct)` → `Task<ProtocolResponse>`, `GetPaymentHandlersAsync(sessionId?, ct)` → `Task<object>` |
| **Cart & Catalog** | `CreateCartAsync`, `GetCartAsync`, `UpdateCartAsync`, `CancelCartAsync`, `SearchCatalogAsync`, `LookupCatalogItemAsync(itemId, agent, ct)` → `Task<ProtocolResponse>` |
| **Optional Catalog Lookup** *(DIMs)* | `LookupCatalogAsync(request, agent, ct)` (batch lookup with input correlation for `dev.ucp.shopping.catalog.lookup`) and `GetCatalogProductAsync(request, agent, ct)` (single-product detail + option narrowing) — default implementations return `400 capability_unsupported` |

Populate `Invoice.Source` using `Constants.InvoiceSources` (`ucp`, `api`, `other`) when completing sessions. Control `IsEnabled` via your own options (or `true` like `UCPProtocolAdapter`; `ProtocolSettings` covers shared `ManifestCacheDurationMinutes`, `PublicBaseUrl`, `RequireHttps`, `MinimumTlsVersion`, `Ucp`).

### `ProtocolResponse` Factories

| Factory | HTTP | Default Error Code |
| --- | ---: | --- |
| `Ok(data)` / `Created(data)` | `200` / `201` | — |
| `BadRequest(msg, code?, continueUrl?)` / `Unauthorized(msg, code?)` | `400` / `401` | `bad_request` / `unauthorized` |
| `Forbidden(msg, code?)` / `NotFound(msg, code?)` / `Conflict(msg, code?)` | `403` / `404` / `409` | `profile_not_trusted` / `not_found` / `idempotency_conflict` |
| `UnprocessableEntity(msg, code?, continueUrl?)` / `VersionUnsupported(req, sup, continueUrl?)` | `422` / `422` | `profile_malformed` / `version_unsupported` |
| `FailedDependency(msg, code?)` / `InternalError(msg)` / `ServiceUnavailable(msg, code?)` | `424` / `500` / `503` | `profile_unreachable` / `internal_error` / `service_unavailable` |

## Minimal Skeleton

```csharp
public class SimpleCommerceAdapter(IOptions<SimpleCommerceSettings> settings) : ICommerceProtocolAdapter
{
    public CommerceProtocolAdapterMetadata Metadata => new(
        Alias: "simple-commerce", DisplayName: "Simple Commerce Protocol", Version: "2026-08-25", Description: "Minimal adapter");
    public bool IsEnabled => settings.Value.Enabled;

    public Task<object> GenerateManifestAsync(CancellationToken ct = default) => Task.FromResult<object>(new
    {
        protocol = Metadata.Alias, version = Metadata.Version, capabilities = new[] { "checkout", "catalog" },
        endpoints = new { sessions = "/api/simple-commerce/sessions", catalog = "/api/simple-commerce/catalog" }
    });

    public Task<object?> NegotiateCapabilitiesAsync(object fullManifest, IReadOnlyList<string> agentCapabilities, CancellationToken ct = default)
    {
        var supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "checkout", "catalog" };
        var common = agentCapabilities.Where(supported.Contains).ToList();
        return Task.FromResult<object?>(common.Count == 0 ? null : new { capabilities = common });
    }

    public Task<ProtocolResponse> CreateSessionAsync(object request, AgentIdentity? agent, CancellationToken ct = default)
        => Task.FromResult(ProtocolResponse.Created(new { sessionId = "..." }));
    // Implement remaining session, order, payment handler, cart, and catalog methods...
}
```

## Agent Identity & Cryptographic Signing

- **`AgentIdentity`:** `AgentId` *(required)*, `Protocol` *(required, e.g. `"ucp"`)*, `ProfileUri?` (`UCP-Agent` header), `Capabilities` (`IReadOnlyList<string>`), `ExpiresAt?` (`DateTimeOffset?`), `Claims?` (`IReadOnlyDictionary<string, object>?`).
- **Signing (`ISigningKeyStore`, ES256 keys rotated by `UcpSigningKeyRotationJob`):**
  - **UCP `v2026-08-25` (RFC 9421 + RFC 9530 `Content-Digest`):** Inject `IUcpHttpMessageSigner` (`SignRequestAsync(req, jsonBytes, keyId: null, ct)`) to attach `Signature-Input`, `Signature`, and `Content-Digest: sha-256=:...:` headers and verify inbound requests / AP2 mandates.
  - **Legacy RFC 7797 detached JWS:** Inject `IWebhookSigner` (`SignAsync(json, signingKeyId, ct)`) and attach to `ProtocolHeaders.RequestSignature` (`"Request-Signature"`).

## `ICommerceProtocolManager` & Protocol Notifications

`ICommerceProtocolManager` manages discovery, manifest caching (`merchello:protocols:manifest:{alias}`), alias routing, and negotiation: `GetAdaptersAsync(ct)`, `Adapters`, `GetAdapter(alias)`, `IsProtocolSupported(alias)`, `GetEnabledProtocols()`, `GetCachedManifestAsync(alias, ct)`, `GetNegotiatedManifestAsync(alias, agent, ct)`.

!!! warning "Initialize before sync lookups"
    Call `GetAdaptersAsync()` before accessing `Adapters`, `GetAdapter()`, `IsProtocolSupported()`, `GetEnabledProtocols()`, `GetCachedManifestAsync()`, or `GetNegotiatedManifestAsync()`, or they throw `InvalidOperationException`.

**Protocol notifications** (*Before* = cancelable, *After* = read-only): `AgentAuthenticating`/`Authenticated`, `ProtocolSessionCreating`/`Created`/`Updating`/`Updated`/`Completing`/`Completed`, `ProtocolCartCreating`/`Created`/`Updating`/`Updated`/`Canceled` *(non-cancelable)*, `ProtocolWebhookSending`/`Sent`.

## Reference

- Built-in: [UCPProtocolAdapter.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/UCPProtocolAdapter.cs) · Interface: [ICommerceProtocolAdapter.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolAdapter.cs)
- Related: [Universal Commerce Protocol](../ucp/ucp-overview.md) · [Extension Manager](extension-manager.md) · [Rate Limiting](../advanced/rate-limiting.md) · [Background Jobs](../background-jobs/background-jobs.md)
