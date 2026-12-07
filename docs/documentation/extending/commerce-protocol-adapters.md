---
description: Build a custom ICommerceProtocolAdapter to connect external agent and marketplace protocols to Merchello checkout, cart, catalog, and order flows with RFC 9421 or RFC 7797 signing.
---

# Creating Commerce Protocol Adapters

Commerce protocol adapters bridge external agent/marketplace protocols (such as UCP, the Universal Commerce Protocol) and Merchello's checkout, cart, catalog, and order services. Implement `ICommerceProtocolAdapter` and `ExtensionManager` discovers it automatically (pass `pluginAssemblies` to `AddMerchello()` if your adapter lives in a separate class library; see [Extension Manager](extension-manager.md)).

## `ICommerceProtocolAdapter` Contract

```csharp
public interface ICommerceProtocolAdapter
{
    CommerceProtocolAdapterMetadata Metadata { get; }
    bool IsEnabled { get; }

    Task<object> GenerateManifestAsync(CancellationToken ct = default);

    // Checkout sessions
    Task<ProtocolResponse> CreateSessionAsync(object request, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> GetSessionAsync(string sessionId, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> UpdateSessionAsync(string sessionId, object request, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> CompleteSessionAsync(string sessionId, object paymentData, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> CancelSessionAsync(string sessionId, AgentIdentity? agentIdentity, CancellationToken ct = default);

    // Orders & payment handlers
    Task<ProtocolResponse> GetOrderAsync(string orderId, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<object> GetPaymentHandlersAsync(string? sessionId, CancellationToken ct = default);

    // Cart & catalog
    Task<ProtocolResponse> CreateCartAsync(object request, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> GetCartAsync(string cartId, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> UpdateCartAsync(string cartId, object request, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> CancelCartAsync(string cartId, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> SearchCatalogAsync(object request, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> LookupCatalogItemAsync(string itemId, AgentIdentity? agentIdentity, CancellationToken ct = default);

    // Optional catalog lookup methods (default implementations return 400 capability_unsupported)
    Task<ProtocolResponse> LookupCatalogAsync(object request, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> GetCatalogProductAsync(object request, AgentIdentity? agentIdentity, CancellationToken ct = default);

    // Server-selects capability negotiation
    Task<object?> NegotiateCapabilitiesAsync(object fullManifest, IReadOnlyList<string> agentCapabilities, CancellationToken ct = default);
}
```

- **`LookupCatalogAsync`**: Batch-looks up products or variants by identifier with input correlation (`dev.ucp.shopping.catalog.lookup`). Has a default interface implementation returning `400` (`capability_unsupported`) if not overridden.
- **`GetCatalogProductAsync`**: Retrieves single-product detail with interactive option narrowing (`dev.ucp.shopping.catalog.lookup`). Also defaults to `400` (`capability_unsupported`) if not overridden.

### Metadata & Responses

`CommerceProtocolAdapterMetadata` defines `Alias` (case-insensitive), `DisplayName`, `Version` (`YYYY-MM-DD`), optional `Icon`, `Description`, `SupportsIdentityLinking`, `SupportsOrderWebhooks`, and `SetupInstructions`.

Return standardized results using `ProtocolResponse` static factories:

| Factory | HTTP Status | Default Error Code |
| --- | ---: | --- |
| `ProtocolResponse.Ok(data)` | 200 | - |
| `ProtocolResponse.Created(data)` | 201 | - |
| `ProtocolResponse.BadRequest(message, code?, continueUrl?)` | 400 | `code ?? "bad_request"` |
| `ProtocolResponse.Unauthorized(message, code?)` | 401 | `code ?? "unauthorized"` |
| `ProtocolResponse.Forbidden(message, code?)` | 403 | `code ?? "profile_not_trusted"` |
| `ProtocolResponse.NotFound(message, code?)` | 404 | `code ?? "not_found"` |
| `ProtocolResponse.Conflict(message, code?)` | 409 | `code ?? "idempotency_conflict"` |
| `ProtocolResponse.UnprocessableEntity(message, code?, continueUrl?)` | 422 | `code ?? "profile_malformed"` |
| `ProtocolResponse.VersionUnsupported(requested, supported, continueUrl?)` | 422 | `"version_unsupported"` |
| `ProtocolResponse.FailedDependency(message, code?)` | 424 | `code ?? "profile_unreachable"` |
| `ProtocolResponse.InternalError(message)` | 500 | `"internal_error"` |
| `ProtocolResponse.ServiceUnavailable(message, code?)` | 503 | `code ?? "service_unavailable"` |

When completing checkout sessions, populate `Invoice.Source` using `Constants.InvoiceSources` (e.g., `ucp`, `api`, `other`) so reporting and downstream handlers can identify the order origin.

## Minimal Adapter Skeleton

Use your own options class (or return `true` as `UCPProtocolAdapter` does) to control `IsEnabled`. (`ProtocolSettings` covers shared protocol infrastructure: `ManifestCacheDurationMinutes`, `PublicBaseUrl`, `RequireHttps`, `MinimumTlsVersion`, and `Ucp`.)

```csharp
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Microsoft.Extensions.Options;

public class SimpleCommerceAdapter(
    ICheckoutService checkoutService,
    IProductService productService,
    IOptions<SimpleCommerceSettings> settings) : ICommerceProtocolAdapter
{
    public CommerceProtocolAdapterMetadata Metadata => new(
        Alias: "simple-commerce",
        DisplayName: "Simple Commerce Protocol",
        Version: "2026-08-25",
        Description: "Minimal commerce protocol adapter");

    public bool IsEnabled => settings.Value.Enabled;

    public Task<object> GenerateManifestAsync(CancellationToken ct = default) =>
        Task.FromResult<object>(new
        {
            protocol = Metadata.Alias,
            version = Metadata.Version,
            capabilities = new[] { "checkout", "catalog" },
            endpoints = new
            {
                sessions = "/api/simple-commerce/sessions",
                catalog = "/api/simple-commerce/catalog"
            }
        });

    public async Task<ProtocolResponse> CreateSessionAsync(
        object request, AgentIdentity? agentIdentity, CancellationToken ct = default)
    {
        // Translate protocol request -> Merchello checkout models -> create session
        return ProtocolResponse.Created(new { sessionId = "..." });
    }

    public Task<object?> NegotiateCapabilitiesAsync(
        object fullManifest, IReadOnlyList<string> agentCapabilities, CancellationToken ct = default)
    {
        var storeCapabilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "checkout", "catalog" };
        var common = agentCapabilities.Where(storeCapabilities.Contains).ToList();
        return Task.FromResult<object?>(common.Count == 0 ? null : new { capabilities = common });
    }

    // Implement remaining session, order, payment handler, cart, and catalog methods...
}
```

## Agent Identity

Authenticated requests pass an `AgentIdentity` for access control, capability negotiation, auditing, and per-agent throttling:

| Property | Type | Description |
| --- | --- | --- |
| `AgentId` | `string` *(required)* | Unique agent identifier |
| `Protocol` | `string` *(required)* | Protocol alias (e.g., `"ucp"`) |
| `ProfileUri` | `string?` | Agent profile URI (from `UCP-Agent` header) |
| `Capabilities` | `IReadOnlyList<string>` | Capabilities declared by the agent |
| `ExpiresAt` | `DateTimeOffset?` | Identity expiration timestamp, if applicable |
| `Claims` | `IReadOnlyDictionary<string, object>?` | Additional authentication claims |

## Request & Webhook Signing

Merchello provides two signing services backed by `ISigningKeyStore` (ES256 keys rotated by `UcpSigningKeyRotationJob`):

- **UCP `v2026-08-25` (RFC 9421 + `Content-Digest`):** Inject `IUcpHttpMessageSigner` (`UcpHttpMessageSigner`) to sign outbound HTTP requests/webhooks and responses using **RFC 9421 HTTP Message Signatures** (`Signature-Input` and `Signature` headers) paired with **RFC 9530 `Content-Digest`** (`sha-256=:...:`), and to verify inbound requests and AP2 mandates.
- **Legacy / simple detached JWS (RFC 7797):** Inject `IWebhookSigner` (`WebhookSigner`) to sign payloads with a detached ES256 JWS in `ProtocolHeaders.RequestSignature` (`"Request-Signature"`):

```csharp
// RFC 9421 + Content-Digest (UCP v2026-08-25)
var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
using var request = new HttpRequestMessage(HttpMethod.Post, url)
{
    Content = new ByteArrayContent(jsonBytes)
};
request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
await ucpHttpMessageSigner.SignRequestAsync(request, jsonBytes, keyId: null, ct);

// Legacy RFC 7797 detached JWT (when targeting older Request-Signature consumers)
var json = JsonSerializer.Serialize(payload);
var signature = await webhookSigner.SignAsync(json, signingKeyId, ct);
request.Headers.Add(ProtocolHeaders.RequestSignature, signature);
```

## Protocol Manager

`ICommerceProtocolManager` handles adapter discovery via `ExtensionManager`, manifest caching (`merchello:protocols:manifest:{alias}`), alias routing, and capability negotiation:

- `Task<IReadOnlyList<ICommerceProtocolAdapter>> GetAdaptersAsync(CancellationToken ct = default)`
- `IReadOnlyList<ICommerceProtocolAdapter> Adapters { get; }`
- `ICommerceProtocolAdapter? GetAdapter(string alias)`
- `bool IsProtocolSupported(string alias)` / `IReadOnlyList<string> GetEnabledProtocols()`
- `Task<object?> GetCachedManifestAsync(string alias, CancellationToken ct = default)`
- `Task<object?> GetNegotiatedManifestAsync(string alias, AgentIdentity? agent, CancellationToken ct = default)`

!!! warning "Initialize Before Calling Sync Lookups"
    Call `GetAdaptersAsync()` before accessing `Adapters`, `GetAdapter()`, `IsProtocolSupported()`, `GetEnabledProtocols()`, `GetCachedManifestAsync()`, or `GetNegotiatedManifestAsync()`. All of them require prior initialization and throw `InvalidOperationException` otherwise.

## Protocol Notifications

| Notification | Stage | Cancelable? |
| --- | --- | --- |
| `AgentAuthenticatingNotification` / `AgentAuthenticatedNotification` | Agent authentication | Before: Yes |
| `ProtocolSessionCreatingNotification` / `ProtocolSessionCreatedNotification` | Checkout session creation | Before: Yes |
| `ProtocolSessionUpdatingNotification` / `ProtocolSessionUpdatedNotification` | Checkout session update | Before: Yes |
| `ProtocolSessionCompletingNotification` / `ProtocolSessionCompletedNotification` | Session completion (payment) | Before: Yes |
| `ProtocolCartCreatingNotification` / `ProtocolCartCreatedNotification` | Cart creation | Before: Yes |
| `ProtocolCartUpdatingNotification` / `ProtocolCartUpdatedNotification` | Cart update | Before: Yes |
| `ProtocolCartCanceledNotification` | Cart cancellation | No |
| `ProtocolWebhookSendingNotification` / `ProtocolWebhookSentNotification` | Outbound protocol webhook | Before: Yes |

!!! warning "Constructor injection only"
    `ExtensionManager` activates protocol adapters via `ActivatorUtilities.CreateInstance`; setter injection and post-construction hooks are not supported. See [Extension Manager](extension-manager.md).

## Reference

- Built-in UCP adapter: [UCPProtocolAdapter.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/UCPProtocolAdapter.cs)
- Interface: [ICommerceProtocolAdapter.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolAdapter.cs)
- UCP guide: [Universal Commerce Protocol](../ucp/ucp-overview.md)
- [Rate Limiting](../advanced/rate-limiting.md) · [Background Jobs](../background-jobs/background-jobs.md)
