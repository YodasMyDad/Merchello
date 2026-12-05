# Creating Commerce Protocol Adapters

Commerce protocol adapters bridge external agent/marketplace protocols (such as UCP — Universal Commerce Protocol) and Merchello's checkout, cart, catalog, and order services. Implement `ICommerceProtocolAdapter` in a referenced assembly and `ExtensionManager` discovers it automatically.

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

    // Cart & catalog (draft specs)
    Task<ProtocolResponse> CreateCartAsync(object request, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> GetCartAsync(string cartId, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> UpdateCartAsync(string cartId, object request, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> CancelCartAsync(string cartId, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> SearchCatalogAsync(object request, AgentIdentity? agentIdentity, CancellationToken ct = default);
    Task<ProtocolResponse> LookupCatalogItemAsync(string itemId, AgentIdentity? agentIdentity, CancellationToken ct = default);

    // Server-selects capability negotiation
    Task<object?> NegotiateCapabilitiesAsync(object fullManifest, IReadOnlyList<string> agentCapabilities, CancellationToken ct = default);
}
```

### Metadata & Responses

`CommerceProtocolAdapterMetadata` defines `Alias` (case-insensitive), `DisplayName`, `Version` (`YYYY-MM-DD`), optional `Icon`, `Description`, `SupportsIdentityLinking`, `SupportsOrderWebhooks`, and `SetupInstructions`.

Return standardized results using `ProtocolResponse` static factories:

| Factory | HTTP Status | Error Code |
|---|---:|---|
| `ProtocolResponse.Ok(data)` | 200 | — |
| `ProtocolResponse.Created(data)` | 201 | — |
| `ProtocolResponse.BadRequest(message, code?)` | 400 | `code ?? "bad_request"` |
| `ProtocolResponse.VersionUnsupported(requested, supported)` | 400 | `"version_unsupported"` |
| `ProtocolResponse.Unauthorized(message)` | 401 | `"unauthorized"` |
| `ProtocolResponse.NotFound(message)` | 404 | `"not_found"` |
| `ProtocolResponse.Conflict(message)` | 409 | `"conflict"` |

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
        Version: "2025-01-01",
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
|---|---|---|
| `AgentId` | `string` *(required)* | Unique agent identifier |
| `Protocol` | `string` *(required)* | Protocol alias (e.g., `"ucp"`) |
| `ProfileUri` | `string?` | Agent profile URI (from `UCP-Agent` header) |
| `Capabilities` | `IReadOnlyList<string>` | Capabilities declared by the agent |
| `ExpiresAt` | `DateTimeOffset?` | Identity expiration timestamp, if applicable |
| `Claims` | `IReadOnlyDictionary<string, object>?` | Additional authentication claims |

## Webhook Signing

Use `IWebhookSigner` (RFC 7797 detached JWT signing) and `ProtocolHeaders.RequestSignature` (`"Request-Signature"`) to sign outbound webhooks:

```csharp
var json = JsonSerializer.Serialize(payload);
var signature = await webhookSigner.SignAsync(json, signingKeyId, ct);

using var request = new HttpRequestMessage(HttpMethod.Post, url)
{
    Content = new StringContent(json, Encoding.UTF8, "application/json")
};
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

> **Warning:** Call `GetAdaptersAsync()` before accessing `Adapters`, `GetAdapter()`, `IsProtocolSupported()`, `GetEnabledProtocols()`, `GetCachedManifestAsync()`, or `GetNegotiatedManifestAsync()`. All of them require prior initialization and throw `InvalidOperationException` otherwise.

## Protocol Notifications

| Notification | Stage | Cancelable? |
|---|---|---|
| `AgentAuthenticatingNotification` / `AgentAuthenticatedNotification` | Agent authentication | Before: Yes |
| `ProtocolSessionCreatingNotification` / `ProtocolSessionCreatedNotification` | Checkout session creation | Before: Yes |
| `ProtocolSessionUpdatingNotification` / `ProtocolSessionUpdatedNotification` | Checkout session update | Before: Yes |
| `ProtocolSessionCompletingNotification` / `ProtocolSessionCompletedNotification` | Session completion (payment) | Before: Yes |
| `ProtocolCartCreatingNotification` / `ProtocolCartCreatedNotification` | Cart creation | Before: Yes |
| `ProtocolCartUpdatingNotification` / `ProtocolCartUpdatedNotification` | Cart update | Before: Yes |
| `ProtocolCartCanceledNotification` | Cart cancellation | No |
| `ProtocolWebhookSendingNotification` / `ProtocolWebhookSentNotification` | Outbound protocol webhook | Before: Yes |

> **Warning:** Use **constructor injection only**. `ExtensionManager` activates protocol adapters via `ActivatorUtilities.CreateInstance`; setter injection and post-construction hooks are not supported. See [Extension Manager](extension-manager.md).

## Reference

- Built-in UCP adapter: [UCPProtocolAdapter.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/UCP/UCPProtocolAdapter.cs)
- Interface: [ICommerceProtocolAdapter.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Protocols/Interfaces/ICommerceProtocolAdapter.cs)
- UCP guide: [Universal Commerce Protocol](../ucp/ucp-overview.md)
