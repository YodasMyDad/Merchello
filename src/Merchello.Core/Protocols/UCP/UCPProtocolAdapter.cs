using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Helpers;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.BuiltIn;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.Payments.Interfaces;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Protocols.UCP.Dtos.Catalog;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Protocols.UCP;

/// <summary>
/// Enterprise Universal Commerce Protocol (UCP v2026-08-25) adapter.
/// Translates between UCP v2026-08-25 REST contracts and Merchello's domain services,
/// backed by durable stateless <see cref="IProtocolSessionStore"/> persistence.
/// </summary>
public class UCPProtocolAdapter : ICommerceProtocolAdapter
{
    private const string UcpProtocolMetadataKey = AgentBasket.LineProtocolKey;
    private const string UcpAgentIdMetadataKey = AgentBasket.LineAgentKey;

    private static readonly JsonSerializerOptions UcpJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions RequestDeserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ICheckoutService _checkoutService;
    private readonly ICheckoutSessionService _checkoutSessionService;
    private readonly IInvoiceService _invoiceService;
    private readonly IPaymentService _paymentService;
    private readonly IProductService _productService;
    private readonly IPaymentHandlerExporter _paymentHandlerExporter;
    private readonly ISigningKeyStore _signingKeyStore;
    private readonly IUcpAgentProfileService _agentProfileService;
    private readonly IMerchelloNotificationPublisher _notificationPublisher;
    private readonly ProtocolSettings _protocolSettings;
    private readonly MerchelloSettings _merchelloSettings;
    private readonly ILogger<UCPProtocolAdapter> _logger;
    private readonly ICheckoutDiscountService? _checkoutDiscountService;
    private readonly IExchangeRateCache? _exchangeRateCache;
    private readonly ICurrencyService? _currencyService;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService;
    private readonly IProtocolSessionStore _protocolSessionStore;
    private readonly IUcpOrderMapper _orderMapper;
    private readonly IUcpCatalogService _catalogService;
    private readonly IUcpHttpMessageSigner _httpMessageSigner;
    private readonly IStoreContext? _storeContext;
    private readonly IMerchelloMultiStoreService? _multiStoreService;
    private readonly IRateLimiter? _rateLimiter;
    private readonly ISellingPlanService? _sellingPlanService;
    private readonly IDataProtectionProvider? _dataProtection;

    private const int MaxDiscountCodesPerRequest = 10;

    /// <summary>Each line reads the database, and every agent may send requests.</summary>
    private const int MaxLineItemsPerRequest = 50;

    /// <summary>For each part of a request that is stored as it was sent.</summary>
    private const int MaxFreeDataLength = 8 * 1024;
    private const int MaxShownSaves = 10;

    /// <summary>As long as a session lives. Each response has a new link.</summary>
    private static readonly TimeSpan ContinueUrlLifetime = TimeSpan.FromHours(6);
    private const int MaxUcpDiscountAttemptsPerMinute = 20;
    private static readonly TimeSpan UcpDiscountRateLimitWindow = TimeSpan.FromMinutes(1);
    private static readonly SemaphoreSlim[] CompletionSessionLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static SemaphoreSlim GetCompletionSessionLock(Guid sessionId) =>
        CompletionSessionLocks[(sessionId.GetHashCode() & int.MaxValue) % CompletionSessionLocks.Length];

    public UCPProtocolAdapter(
        ICheckoutService checkoutService,
        ICheckoutSessionService checkoutSessionService,
        IInvoiceService invoiceService,
        IPaymentService paymentService,
        IProductService productService,
        IPaymentHandlerExporter paymentHandlerExporter,
        ISigningKeyStore signingKeyStore,
        IUcpAgentProfileService agentProfileService,
        IMerchelloNotificationPublisher notificationPublisher,
        IProtocolSessionStore protocolSessionStore,
        IUcpOrderMapper orderMapper,
        IUcpCatalogService catalogService,
        IUcpHttpMessageSigner httpMessageSigner,
        IOptions<ProtocolSettings> protocolSettings,
        IOptions<MerchelloSettings> merchelloSettings,
        ILogger<UCPProtocolAdapter> logger,
        ICheckoutDiscountService? checkoutDiscountService = null,
        IExchangeRateCache? exchangeRateCache = null,
        ICurrencyService? currencyService = null,
        IMerchelloStoreSettingsService? storeSettingsService = null,
        IStoreContext? storeContext = null,
        IMerchelloMultiStoreService? multiStoreService = null,
        IRateLimiter? rateLimiter = null,
        ISellingPlanService? sellingPlanService = null,
        IDataProtectionProvider? dataProtection = null)
    {
        _checkoutService = checkoutService;
        _checkoutSessionService = checkoutSessionService;
        _invoiceService = invoiceService;
        _paymentService = paymentService;
        _productService = productService;
        _paymentHandlerExporter = paymentHandlerExporter;
        _signingKeyStore = signingKeyStore;
        _agentProfileService = agentProfileService;
        _notificationPublisher = notificationPublisher;
        _protocolSessionStore = protocolSessionStore;
        _orderMapper = orderMapper;
        _catalogService = catalogService;
        _httpMessageSigner = httpMessageSigner;
        _protocolSettings = protocolSettings.Value;
        _merchelloSettings = merchelloSettings.Value;
        _logger = logger;
        _checkoutDiscountService = checkoutDiscountService;
        _exchangeRateCache = exchangeRateCache;
        _currencyService = currencyService;
        _storeSettingsService = storeSettingsService;
        _storeContext = storeContext;
        _multiStoreService = multiStoreService;
        _rateLimiter = rateLimiter;
        _sellingPlanService = sellingPlanService;
        _dataProtection = dataProtection;
    }

    public CommerceProtocolAdapterMetadata Metadata
    {
        get
        {
            var effectiveUcp = GetEffectiveUcp(GetRuntimeSettingsSafeSync());
            return new CommerceProtocolAdapterMetadata(
                Alias: ProtocolAliases.Ucp,
                DisplayName: "Universal Commerce Protocol",
                Version: effectiveUcp.Version,
                Icon: "icon-globe",
                Description: "UCP v2026-08-25 standard for AI agent commerce interoperability",
                SupportsIdentityLinking: false,
                SupportsOrderWebhooks: effectiveUcp.Capabilities.Order,
                SetupInstructions: "Configure UCP settings in Backoffice under Merchello > Settings > UCP.");
        }
    }

    private MerchelloStoreRuntimeSettings? GetRuntimeSettingsSafeSync()
    {
        return _storeSettingsService?.GetCachedOrReadRuntimeSettings();
    }

    public bool IsEnabled => true;

    #region Discovery & Capability Negotiation

    public async Task<object> GenerateManifestAsync(CancellationToken ct = default)
    {
        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        var version = effectiveUcp.Version;
        var originBaseUrl = ResolveOriginBaseUrl(runtimeSettings);

        var (paymentHandlersMap, handlerOrder) = await BuildPaymentHandlerRegistryAsync(version, sessionId: null, ct);
        var publicKeys = await _signingKeyStore.GetPublicKeysAsync(ct);
        var capabilities = BuildCapabilitiesMap(effectiveUcp);

        var keys = publicKeys
            .Where(k => !string.IsNullOrWhiteSpace(k.Kid) && !string.IsNullOrWhiteSpace(k.Kty))
            .Select(k => new UcpSigningKey
            {
                Kid = k.Kid!,
                Kty = k.Kty!,
                Crv = k.Crv,
                X = k.X,
                Y = k.Y,
                Use = string.IsNullOrWhiteSpace(k.Use) ? "sig" : k.Use,
                Alg = string.IsNullOrWhiteSpace(k.Alg) ? "ES256" : k.Alg,
                KeyOps = ["verify"]
            })
            .ToList();

        var manifest = new UcpManifest
        {
            Ucp = new UcpManifestMetadata
            {
                Version = version,
                Services = new Dictionary<string, List<UcpServiceBinding>>(StringComparer.Ordinal)
                {
                    [UcpServiceNames.Shopping] =
                    [
                        new UcpServiceBinding
                        {
                            Version = version,
                            Spec = $"https://ucp.dev/{version}/specification/overview/",
                            Transport = "rest",
                            Endpoint = $"{originBaseUrl}/api/v1",
                            Schema = $"https://ucp.dev/{version}/services/shopping/rest.openapi.json"
                        }
                    ]
                },
                Capabilities = capabilities,
                PaymentHandlers = paymentHandlersMap,
                MapOrder = handlerOrder.Count > 0
                    ? new Dictionary<string, List<string>>(StringComparer.Ordinal)
                    {
                        ["payment_handlers"] = handlerOrder
                    }
                    : null
            },
            Keys = keys
        };

        return manifest;
    }

    public Task<object?> NegotiateCapabilitiesAsync(
        object fullManifest,
        IReadOnlyList<string> agentCapabilities,
        CancellationToken ct = default)
    {
        if (fullManifest is not UcpManifest manifest)
        {
            return Task.FromResult<object?>(fullManifest);
        }

        if (agentCapabilities.Count == 0)
        {
            return Task.FromResult<object?>(manifest);
        }

        var negotiated = UcpCapabilityNegotiator.ComputeIntersection(
            manifest.Ucp.Capabilities,
            agentCapabilities);

        if (negotiated.Count == 0)
        {
            _logger.LogInformation("No common capabilities found during UCP negotiation.");
            return Task.FromResult<object?>(null);
        }

        var filteredManifest = manifest with
        {
            Ucp = manifest.Ucp with
            {
                Capabilities = negotiated
            }
        };

        return Task.FromResult<object?>(filteredManifest);
    }

    public async Task<object> GetPaymentHandlersAsync(string? sessionId, CancellationToken ct = default)
    {
        var (map, _) = await BuildPaymentHandlerRegistryAsync(_protocolSettings.Ucp.Version, sessionId, ct);
        return map;
    }

    #endregion

    #region Checkout Session Operations

    public async Task<ProtocolResponse> CreateSessionAsync(
        object request,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        using var _ = ProtocolExecutionContext.BeginScope();

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.Checkout)
        {
            return ProtocolResponse.BadRequest("Checkout capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        var agentId = agentIdentity?.AgentId;
        if (string.IsNullOrWhiteSpace(agentId))
        {
            return ProtocolResponse.Unauthorized("Agent authentication is required to create a checkout session.");
        }

        var createRequest = ConvertRequest<UcpCreateSessionRequestDto>(request);
        if (createRequest == null)
        {
            return ProtocolResponse.BadRequest("Invalid checkout session creation payload.");
        }

        if (RefuseTooLarge(
                createRequest.LineItems,
                ("buyer", createRequest.Buyer),
                ("context", createRequest.Context),
                ("signals", createRequest.Signals),
                ("attribution", createRequest.Attribution)) is { } tooLarge)
        {
            return tooLarge;
        }

        var creatingNotification = new ProtocolSessionCreatingNotification(createRequest, ProtocolAliases.Ucp, agentIdentity);
        if (await _notificationPublisher.PublishCancelableAsync(creatingNotification, ct))
        {
            return ProtocolResponse.BadRequest(creatingNotification.CancelReason ?? "Session creation was cancelled.");
        }

        try
        {
            // Handle cart_id conversion per UCP v2026-08-25 checkout/index.md:
            // - Idempotent: return existing active checkout for this cart_id if already converted
            // - Uses cart contents and ignores overlapping checkout fields
            if (!string.IsNullOrWhiteSpace(createRequest.CartId))
            {
                return await CreateSessionFromCartAsync(createRequest.CartId, agentIdentity!, effectiveUcp, runtimeSettings, ct);
            }

            var transientMessages = new List<CheckoutMessageState>();
            var currency = await ResolveRequestedCurrencyAsync(createRequest.Currency, runtimeSettings, ct);
            var basket = _checkoutService.CreateBasket(
                currency,
                _currencyService?.GetCurrency(currency).Symbol ?? runtimeSettings?.Merchello.CurrencySymbol);
            AgentBasket.SetAgentBasket(basket);

            // Persist initial durable ProtocolSession immediately so CheckoutSessionService binds cleanly
            var businessCaps = BuildCapabilitiesMap(effectiveUcp);
            var negotiatedCaps = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
                UcpOperationScope.Checkout,
                businessCaps,
                agentIdentity);

            var sessionStateData = new ProtocolSessionStateData
            {
                NegotiatedCapabilities = negotiatedCaps.Keys.ToList(),
                SupportsMultiGroup = agentIdentity?.SupportsMultiGroupFulfillment,
                Ap2Required = effectiveUcp.Extensions.Ap2Mandates &&
                              negotiatedCaps.ContainsKey(UcpExtensionNames.Ap2Mandates),
                ContextJson = SerializeOptional(createRequest.Context),
                SignalsJson = SerializeOptional(createRequest.Signals),
                AttributionJson = createRequest.Attribution.HasValue ? createRequest.Attribution.Value.GetRawText() : null,
                SourceMetadata = await BuildSourceMetadataAsync(agentIdentity, effectiveUcp, ct)
            };

            var protocolSession = new ProtocolSession
            {
                Id = basket.Id,
                StoreId = ResolveCurrentStampStoreId(),
                Protocol = ProtocolAliases.Ucp,
                SessionType = "checkout",
                AgentId = agentId,
                ProfileUri = agentIdentity?.ProfileUri,
                Status = ProtocolSessionStatuses.Incomplete,
                StateJson = _protocolSessionStore.SerializeState(sessionStateData),
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(6)
            };
            await _protocolSessionStore.UpsertAsync(protocolSession, ct);

            // 1. Add line items and persist basket BEFORE calling address/shipping/discount services
            var defaultCountry = GetDefaultShippingCountry(runtimeSettings);
            var shippingDestination = ExtractPreferredDestinationAddress(createRequest.Fulfillment);
            var effectiveCountry = shippingDestination?.AddressCountry
                ?? createRequest.Context?.AddressCountry
                ?? defaultCountry;

            if (createRequest.LineItems is { Count: > 0 })
            {
                await AddRequestedLineItemsAsync(basket, createRequest.LineItems, effectiveCountry, agentId, transientMessages, ct);
            }

            await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);

            // 2. Apply buyer info, consent, shipping destination & payment billing address
            ApplyBuyerMetadataAndConsent(
                createRequest.Buyer,
                sessionStateData,
                effectiveUcp,
                negotiatedCaps,
                transientMessages);

            var billingFromPayment = ExtractPrimaryBillingAddress(createRequest.Payment);
            basket = await ApplyAddressesAndContextAsync(
                basket,
                createRequest.Buyer,
                shippingDestination,
                billingFromPayment,
                createRequest.Context,
                sessionStateData,
                transientMessages,
                ct);

            // 3. Apply fulfillment destination & option selections if provided on create
            if (createRequest.Fulfillment != null && effectiveUcp.Extensions.Fulfillment)
            {
                var selectedDestId = createRequest.Fulfillment.Methods?.FirstOrDefault()?.SelectedDestinationId;
                if (!string.IsNullOrWhiteSpace(selectedDestId))
                {
                    sessionStateData.SelectedDestinationId = selectedDestId;
                }

                basket = await ApplyFulfillmentGroupSelectionsAsync(
                    basket,
                    createRequest.Fulfillment,
                    transientMessages,
                    ct);
            }

            basket = await AutoSelectSingleOptionGroupsAsync(basket, ct);

            // 4. Apply promotional discounts / refresh automatic discounts
            if (effectiveUcp.Extensions.Discount)
            {
                if (createRequest.Discounts?.Codes != null)
                {
                    basket = await SyncPromotionalDiscountCodesAsync(
                        basket,
                        createRequest.Discounts.Codes,
                        sessionStateData,
                        runtimeSettings,
                        transientMessages,
                        agentIdentity?.AgentId,
                        ct);
                }
                else if (_checkoutDiscountService != null)
                {
                    basket = await RefreshAutomaticDiscountsAsync(basket, defaultCountry, ct);
                }
            }

            basket = await ApplyRequestedPaymentMethodAsync(basket, createRequest.Payment, defaultCountry, transientMessages, ct);

            // 5. Persist updated protocol session metadata (reload first so CheckoutSessionService writes are preserved)
            await MergeAndSaveProtocolSessionMetadataAsync(basket.Id, sessionStateData, status: null, invoiceId: null, ct);

            // 6. Build full v2026-08-25 Checkout response
            var sessionState = await GetCheckoutStateAsync(basket.Id, transientMessages, runtimeSettings, ct);

            if (sessionState == null)
            {
                return ProtocolResponse.InternalError("Failed to retrieve created checkout session.");
            }

            await UpdateProtocolSessionStatusAsync(basket.Id, sessionState.Status, ct);

            var responsePayload = await BuildCheckoutResponseAsync(
                sessionState,
                sessionStateData,
                agentIdentity,
                effectiveUcp,
                runtimeSettings,
                orderConfirmation: null,
                sanitizedPayment: SanitizePaymentForResponse(createRequest.Payment),
                ct);

            await _notificationPublisher.PublishAsync(
                new ProtocolSessionCreatedNotification(sessionState, ProtocolAliases.Ucp, agentIdentity),
                ct);

            return ProtocolResponse.Created(responsePayload);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create UCP checkout session for agent {AgentId}", agentId);
            return ProtocolResponse.InternalError("Failed to create checkout session.");
        }
    }

    public async Task<ProtocolResponse> GetSessionAsync(
        string sessionId,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        using var _ = ProtocolExecutionContext.BeginScope();

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.Checkout)
        {
            return ProtocolResponse.BadRequest("Checkout capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        if (!Guid.TryParse(sessionId, out var basketId))
        {
            return ProtocolResponse.BadRequest("Invalid session ID format.");
        }

        var (protocolSession, ownershipFailure) = await VerifySessionOwnershipAsync(basketId, "checkout", agentIdentity, ct);
        if (ownershipFailure != null)
        {
            return ownershipFailure;
        }

        protocolSession = await EndAbandonedPaymentAsync(protocolSession, ct);
        var stateData = _protocolSessionStore.DeserializeState(protocolSession);

        // Return immutable terminal snapshot for completed or canceled checkouts even after working basket deletion
        if (protocolSession != null &&
            protocolSession.Status is ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled &&
            !string.IsNullOrWhiteSpace(stateData.TerminalSnapshotJson))
        {
            var cachedNode = JsonNode.Parse(stateData.TerminalSnapshotJson);
            if (cachedNode != null)
            {
                return ProtocolResponse.Ok(cachedNode);
            }
        }

        if (protocolSession != null &&
            await FindOrderPaidLaterAsync(protocolSession, agentIdentity, ct) is { } invoice)
        {
            if (!string.IsNullOrWhiteSpace(stateData.TerminalSnapshotJson) && JsonNode.Parse(stateData.TerminalSnapshotJson) is { } answered)
            {
                return ProtocolResponse.Ok(answered);
            }

            var completed = await BuildCheckoutResponseAsync(
                UcpCompletedCheckout.MapState(protocolSession, invoice, GetStoreCurrency(runtimeSettings), _currencyService),
                stateData,
                agentIdentity,
                effectiveUcp,
                runtimeSettings,
                BuildOrderConfirmation(invoice, runtimeSettings),
                sanitizedPayment: null,
                ct);

            stateData.TerminalSnapshotJson = completed.ToJsonString(UcpJsonOptions);
            await MergeAndSaveProtocolSessionMetadataAsync(basketId, stateData, ProtocolSessionStatuses.Completed, invoice.Id, ct);
            return ProtocolResponse.Ok(completed);
        }

        return await AnswerWithCheckoutAsync(basketId, [], stateData, agentIdentity, effectiveUcp, runtimeSettings, ct);
    }

    /// <summary>
    /// Lets a session be paid again when the payment that was in progress charged nothing. A member who started to pay in
    /// their browser and did not go through with it is taken off the order, with their prices and tax.
    /// </summary>
    private async Task<ProtocolSession?> EndAbandonedPaymentAsync(ProtocolSession? session, CancellationToken ct)
    {
        if (session == null)
        {
            return null;
        }

        if (await PaymentClaims.TryReleaseAsync(_protocolSessionStore, _invoiceService, session, ct))
        {
            session = await _protocolSessionStore.GetByIdAsync(session.Id, ct);
        }

        if (session != null && session.Status is not (ProtocolSessionStatuses.CompleteInProgress or ProtocolSessionStatuses.BuyerIsPaying or
                ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled) &&
            _checkoutService is IAgentCheckoutBuyerService buyers)
        {
            var change = await buyers.UnlinkBuyerAsync(session.Id, ct);
            if (!change.IsChanged && change.Basket?.CustomerId != null)
            {
                // They pressed Pay after the session was read
                session = await _protocolSessionStore.GetByIdAsync(session.Id, ct);
            }
        }

        return session;
    }

    /// <summary>
    /// The order of a session that was paid without a request of the agent: by the buyer on the checkout page, or by a
    /// gateway that answered later. Null when nothing was paid yet.
    /// </summary>
    private async Task<Invoice?> FindOrderPaidLaterAsync(ProtocolSession session, AgentIdentity? agentIdentity, CancellationToken ct)
    {
        if (session.Status == ProtocolSessionStatuses.Completed)
        {
            return session.InvoiceId is { } invoiceId ? await _invoiceService.GetInvoiceAsync(invoiceId, ct) : null;
        }

        if (session.Status is not (ProtocolSessionStatuses.CompleteInProgress or ProtocolSessionStatuses.BuyerIsPaying) ||
            await UcpCompletedCheckout.FindPlacedOrderAsync(_invoiceService, _paymentService, session, ct) is not { } invoice)
        {
            return null;
        }

        await UcpCompletedCheckout.CompleteAsync(_protocolSessionStore, _notificationPublisher, _currencyService, session, invoice, agentIdentity, ct);
        return invoice;
    }

    private string GetStoreCurrency(MerchelloStoreRuntimeSettings? runtimeSettings) =>
        (runtimeSettings?.Merchello ?? _merchelloSettings).StoreCurrencyCode;

    private object BuildOrderConfirmation(Invoice invoice, MerchelloStoreRuntimeSettings? runtimeSettings) => new
    {
        id = invoice.Id.ToString(),
        label = string.IsNullOrWhiteSpace(invoice.InvoiceNumber) ? null : invoice.InvoiceNumber,
        permalink_url = BuildAbsoluteUrl(ResolvePublicBaseUrl(runtimeSettings), $"/order/{invoice.Id}")
    };

    /// <summary>
    /// Answers with the checkout as it is now. An outcome that is no error of the request is a message in it.
    /// </summary>
    private async Task<ProtocolResponse> AnswerWithCheckoutAsync(
        Guid basketId,
        IReadOnlyList<CheckoutMessageState> messages,
        ProtocolSessionStateData stateData,
        AgentIdentity? agentIdentity,
        UcpSettings effectiveUcp,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct)
    {
        var sessionState = await GetCheckoutStateAsync(basketId, messages, runtimeSettings, ct);
        return sessionState == null
            ? ProtocolResponse.NotFound($"Checkout session '{basketId}' not found.")
            : ProtocolResponse.Ok(await BuildCheckoutResponseAsync(
                sessionState,
                stateData,
                agentIdentity,
                effectiveUcp,
                runtimeSettings,
                orderConfirmation: null,
                sanitizedPayment: null,
                ct));
    }

    public async Task<ProtocolResponse> UpdateSessionAsync(
        string sessionId,
        object request,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        using var _ = ProtocolExecutionContext.BeginScope();

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.Checkout)
        {
            return ProtocolResponse.BadRequest("Checkout capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        if (!Guid.TryParse(sessionId, out var basketId))
        {
            return ProtocolResponse.BadRequest("Invalid session ID format.");
        }

        var updateRequest = ConvertRequest<UcpUpdateSessionRequestDto>(request);
        if (updateRequest == null)
        {
            return ProtocolResponse.BadRequest("Invalid checkout session update payload.");
        }

        if (RefuseTooLarge(
                updateRequest.LineItems,
                ("buyer", updateRequest.Buyer),
                ("context", updateRequest.Context),
                ("signals", updateRequest.Signals),
                ("attribution", updateRequest.Attribution)) is { } tooLarge)
        {
            return tooLarge;
        }

        var (protocolSession, ownershipFailure) = await VerifySessionOwnershipAsync(basketId, "checkout", agentIdentity, ct);
        if (ownershipFailure != null)
        {
            return ownershipFailure;
        }

        protocolSession = await EndAbandonedPaymentAsync(protocolSession, ct);
        var stateData = _protocolSessionStore.DeserializeState(protocolSession);

        // Per UCP v2026-08-25 checkout/index.md: terminal states (completed / canceled) are immutable
        if (protocolSession?.Status is ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled)
        {
            return ProtocolResponse.Conflict(
                $"Checkout session '{sessionId}' is in terminal status '{protocolSession.Status}' and cannot be updated.");
        }

        if (protocolSession?.Status == ProtocolSessionStatuses.BuyerIsPaying)
        {
            return await AnswerWithCheckoutAsync(basketId, [], stateData, agentIdentity, effectiveUcp, runtimeSettings, ct);
        }

        // Per UCP v2026-08-25 checkout/index.md: updates during complete_in_progress leave checkout unchanged
        // and return current checkout with a recoverable error message
        if (protocolSession?.Status == ProtocolSessionStatuses.CompleteInProgress)
        {
            return await AnswerWithCheckoutAsync(
                basketId, [CannotBeModifiedMessage], stateData, agentIdentity, effectiveUcp, runtimeSettings, ct);
        }

        var basket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, ct);
        if (basket == null)
        {
            return ProtocolResponse.NotFound($"Checkout session '{sessionId}' not found.");
        }

        var updatingNotification = new ProtocolSessionUpdatingNotification(sessionId, updateRequest, ProtocolAliases.Ucp, agentIdentity);
        if (await _notificationPublisher.PublishCancelableAsync(updatingNotification, ct))
        {
            return ProtocolResponse.BadRequest(updatingNotification.CancelReason ?? "Session update was cancelled.");
        }

        try
        {
            var transientMessages = new List<CheckoutMessageState>();
            var agentId = agentIdentity!.AgentId;
            var defaultCountry = GetDefaultShippingCountry(runtimeSettings);
            var businessCaps = BuildCapabilitiesMap(effectiveUcp);
            var negotiatedCaps = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
                UcpOperationScope.Checkout,
                businessCaps,
                agentIdentity);

            // Update currency if requested
            if (!string.IsNullOrWhiteSpace(updateRequest.Currency))
            {
                var resolvedCurrency = await ResolveRequestedCurrencyAsync(updateRequest.Currency, runtimeSettings, ct);
                basket.Currency = resolvedCurrency;
            }

            if (updateRequest.Context != null)
            {
                stateData.ContextJson = SerializeOptional(updateRequest.Context);
            }

            if (updateRequest.Signals != null)
            {
                stateData.SignalsJson = SerializeOptional(updateRequest.Signals);
            }

            if (updateRequest.Attribution.HasValue)
            {
                stateData.AttributionJson = updateRequest.Attribution.Value.GetRawText();
            }

            // 1. Full replacement semantics for line_items per UCP v2026-08-25 PUT /checkout-sessions/{id}
            var shippingDestination = ExtractPreferredDestinationAddress(updateRequest.Fulfillment);
            var effectiveCountry = shippingDestination?.AddressCountry
                ?? basket.ShippingAddress.CountryCode
                ?? updateRequest.Context?.AddressCountry
                ?? defaultCountry;

            if (updateRequest.LineItems != null)
            {
                await ReplaceLineItemsAsync(basket, updateRequest.LineItems, effectiveCountry, agentId, transientMessages, ct);
                await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
            }

            // 2. Apply buyer info, consent, shipping destination & payment billing address
            ApplyBuyerMetadataAndConsent(
                updateRequest.Buyer,
                stateData,
                effectiveUcp,
                negotiatedCaps,
                transientMessages);

            var billingFromPayment = ExtractPrimaryBillingAddress(updateRequest.Payment);
            if (updateRequest.Buyer != null || shippingDestination != null || billingFromPayment != null || updateRequest.Context != null)
            {
                basket = await ApplyAddressesAndContextAsync(
                    basket,
                    updateRequest.Buyer,
                    shippingDestination,
                    billingFromPayment,
                    updateRequest.Context,
                    stateData,
                    transientMessages,
                    ct);
            }

            // 3. Apply fulfillment group selections
            if (updateRequest.Fulfillment != null && effectiveUcp.Extensions.Fulfillment)
            {
                var selectedDestId = updateRequest.Fulfillment.Methods?.FirstOrDefault()?.SelectedDestinationId;
                if (!string.IsNullOrWhiteSpace(selectedDestId))
                {
                    stateData.SelectedDestinationId = selectedDestId;
                }

                basket = await ApplyFulfillmentGroupSelectionsAsync(
                    basket,
                    updateRequest.Fulfillment,
                    transientMessages,
                    ct);
            }

            basket = await AutoSelectSingleOptionGroupsAsync(basket, ct);

            // 4. Sync promotional discount codes or refresh automatic discounts
            if (effectiveUcp.Extensions.Discount)
            {
                if (updateRequest.Discounts?.Codes != null)
                {
                    basket = await SyncPromotionalDiscountCodesAsync(
                        basket,
                        updateRequest.Discounts.Codes,
                        stateData,
                        runtimeSettings,
                        transientMessages,
                        agentIdentity?.AgentId,
                        ct);
                }
                else if (updateRequest.LineItems != null && _checkoutDiscountService != null)
                {
                    basket = await RefreshAutomaticDiscountsAsync(basket, defaultCountry, ct);
                }
            }

            basket = await ApplyRequestedPaymentMethodAsync(basket, updateRequest.Payment, defaultCountry, transientMessages, ct);

            // Persist protocol session metadata cleanly without overwriting CheckoutSessionService fields
            await MergeAndSaveProtocolSessionMetadataAsync(basketId, stateData, status: null, invoiceId: null, ct);

            // Another request started to pay while this one was changing the checkout. It pays what the agent was shown before.
            if ((await _protocolSessionStore.GetByIdAsync(basketId, ct))?.Status is { } statusNow &&
                statusNow is ProtocolSessionStatuses.CompleteInProgress or ProtocolSessionStatuses.BuyerIsPaying or
                    ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled)
            {
                return statusNow is ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled
                    ? ProtocolResponse.Conflict(
                        $"Checkout session '{sessionId}' is in terminal status '{statusNow}' and cannot be updated.")
                    : await AnswerWithCheckoutAsync(
                        basketId, [CannotBeModifiedMessage], stateData, agentIdentity, effectiveUcp, runtimeSettings, ct);
            }

            // Reload final state from DB (never clobbering DB with a stale basket reference!)
            var sessionState = await GetCheckoutStateAsync(basketId, transientMessages, runtimeSettings, ct);

            if (sessionState == null)
            {
                return ProtocolResponse.NotFound($"Checkout session '{sessionId}' not found.");
            }

            await UpdateProtocolSessionStatusAsync(basketId, sessionState.Status, ct);

            var responsePayload = await BuildCheckoutResponseAsync(
                sessionState,
                stateData,
                agentIdentity,
                effectiveUcp,
                runtimeSettings,
                orderConfirmation: null,
                sanitizedPayment: SanitizePaymentForResponse(updateRequest.Payment),
                ct);

            await _notificationPublisher.PublishAsync(
                new ProtocolSessionUpdatedNotification(sessionState, ProtocolAliases.Ucp, agentIdentity),
                ct);

            return ProtocolResponse.Ok(responsePayload);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update UCP checkout session {SessionId}", sessionId);
            return ProtocolResponse.InternalError("Failed to update checkout session.");
        }
    }

    public async Task<ProtocolResponse> CompleteSessionAsync(
        string sessionId,
        object paymentData,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        using var _ = ProtocolExecutionContext.BeginScope();

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.Checkout)
        {
            return ProtocolResponse.BadRequest("Checkout capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        if (!Guid.TryParse(sessionId, out var basketId))
        {
            return ProtocolResponse.BadRequest("Invalid session ID format.");
        }

        var completeRequest = ConvertRequest<UcpCompleteSessionRequestDto>(paymentData);
        if (completeRequest == null)
        {
            return ProtocolResponse.BadRequest("Invalid complete checkout payload.");
        }

        if (RefuseTooLarge(null, ("buyer", completeRequest.Buyer), ("signals", completeRequest.Signals)) is { } tooLarge)
        {
            return tooLarge;
        }

        var (protocolSession, ownershipFailure) = await VerifySessionOwnershipAsync(basketId, "checkout", agentIdentity, ct);
        if (ownershipFailure != null)
        {
            return ownershipFailure;
        }

        protocolSession = await EndAbandonedPaymentAsync(protocolSession, ct);
        var stateData = _protocolSessionStore.DeserializeState(protocolSession);

        if (protocolSession?.Status == ProtocolSessionStatuses.Completed)
        {
            return ProtocolResponse.Conflict($"Checkout session '{sessionId}' has already been completed.");
        }

        if (protocolSession?.Status == ProtocolSessionStatuses.Canceled)
        {
            return ProtocolResponse.Conflict($"Checkout session '{sessionId}' has been canceled and cannot be completed.");
        }

        if (protocolSession?.Status == ProtocolSessionStatuses.CompleteInProgress)
        {
            return ProtocolResponse.Conflict(
                $"Checkout session '{sessionId}' is already completing or has already completed.");
        }

        if (protocolSession?.Status == ProtocolSessionStatuses.BuyerIsPaying)
        {
            return await AnswerWithCheckoutAsync(basketId, [], stateData, agentIdentity, effectiveUcp, runtimeSettings, ct);
        }

        var basket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, ct);
        if (basket == null)
        {
            return ProtocolResponse.NotFound($"Checkout session '{sessionId}' not found.");
        }

        var completingNotification = new ProtocolSessionCompletingNotification(sessionId, completeRequest, ProtocolAliases.Ucp, agentIdentity);
        if (await _notificationPublisher.PublishCancelableAsync(completingNotification, ct))
        {
            return ProtocolResponse.BadRequest(completingNotification.CancelReason ?? "Session completion was cancelled.");
        }

        try
        {
            var transientMessages = new List<CheckoutMessageState>();
            var businessCaps = BuildCapabilitiesMap(effectiveUcp);
            var negotiatedCaps = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
                UcpOperationScope.Checkout,
                businessCaps,
                agentIdentity);

            // The agent agreed to what it was shown last, before anything in this request can change the checkout.
            var shown = stateData.Shown;
            if (shown == null && await GetCheckoutStateAsync(basketId, [], runtimeSettings, ct) is { } before)
            {
                shown = ShownCheckout.From(before.Totals.Total, before.Currency, basket, _protocolSessionStore.DeserializeState(protocolSession).SelectedShippingOptions);
            }

            // Apply buyer/consent updates if supplied on complete_checkout (per buyer_consent.json complete=optional)
            if (completeRequest.Buyer != null)
            {
                ApplyBuyerMetadataAndConsent(
                    completeRequest.Buyer,
                    stateData,
                    effectiveUcp,
                    negotiatedCaps,
                    transientMessages);
            }

            if (completeRequest.Signals != null)
            {
                stateData.SignalsJson = SerializeOptional(completeRequest.Signals);
            }

            // Enforce UCP v2026-08-25 payment instrument cardinality (exactly 1 instrument unless split_payments negotiated)
            var (selectedInstrument, instrumentError) = ResolvePaymentInstrument(completeRequest.Payment);
            if (instrumentError != null || selectedInstrument == null)
            {
                return await BuildCompleteValidationFailureResponseAsync(
                    basketId,
                    stateData,
                    agentIdentity,
                    effectiveUcp,
                    runtimeSettings,
                    ProtocolMessageCodes.PaymentFailed,
                    instrumentError ?? "Exactly one payment instrument is required to complete checkout.",
                    "$.payment.instruments",
                    ct);
            }

            // The checkout page refuses these too, whatever else is still missing.
            if (selectedInstrument.HandlerId?.Trim().Split(':', 2) is [var refusedProvider, var refusedMethod] &&
                InternalPaymentMethod.GetRefusal(refusedProvider, refusedMethod, PaymentIntegrationType.DirectForm) is { } refusal)
            {
                return ProtocolResponse.BadRequest(refusal, ProtocolMessageCodes.PaymentFailed);
            }

            // Apply billing address from selected payment instrument or buyer update (with PreserveCurrency = true)
            if (selectedInstrument.BillingAddress != null || completeRequest.Buyer != null)
            {
                basket = await ApplyAddressesAndContextAsync(
                    basket,
                    completeRequest.Buyer,
                    shippingDestination: null,
                    billingAddressOverride: selectedInstrument.BillingAddress,
                    context: null,
                    stateData,
                    transientMessages,
                    ct);
            }

            // Persist any consent/buyer updates before reading final session state
            await MergeAndSaveProtocolSessionMetadataAsync(basketId, stateData, status: null, invoiceId: null, ct);

            // Auto-select any single-option fulfillment group cleanly before readiness validation
            basket = await AutoSelectSingleOptionGroupsAsync(basket, ct);

            var sessionState = await GetCheckoutStateAsync(basketId, transientMessages, runtimeSettings, ct);

            if (sessionState == null)
            {
                return ProtocolResponse.NotFound($"Checkout session '{sessionId}' not found.");
            }

            if (sessionState.Status != ProtocolSessionStatuses.ReadyForComplete &&
                sessionState.Status != ProtocolSessionStatuses.CompleteInProgress)
            {
                // Released answers stay a 400: a checkout without an email address, delivery or stock, and an unknown handler.
                var errors = sessionState.Messages.Where(m => m.Type == ProtocolMessageTypes.Error).ToList();
                var released = errors.FirstOrDefault(m => !IsForTheBuyer(m) && !IsMissingField(m));
                if (errors.Count == 0 || released != null)
                {
                    return ProtocolResponse.BadRequest(
                        $"Checkout session is not ready for completion (status: '{sessionState.Status}'). {released?.Content}".TrimEnd(),
                        continueUrl: BuildContinueUrl(sessionState, runtimeSettings));
                }

                if (errors.All(m => m.Code != ProtocolMessageCodes.PaymentMethodUnavailable) &&
                    await FindPaymentHandlerAsync(selectedInstrument.HandlerId?.Trim() ?? string.Empty, basketId, ct) == null)
                {
                    return RefuseUnknownHandler(selectedInstrument.HandlerId, sessionState, runtimeSettings);
                }

                return ProtocolResponse.Ok(await BuildCheckoutResponseAsync(
                    sessionState,
                    stateData,
                    agentIdentity,
                    effectiveUcp,
                    runtimeSettings,
                    orderConfirmation: null,
                    sanitizedPayment: null,
                    ct));
            }

            // Enforce AP2 Mandates cryptographic verification when dev.ucp.common.payment.ap2_mandate is active
            if (stateData.Ap2Required)
            {
                var ap2Validation = await ValidateAp2CheckoutMandateAsync(
                    completeRequest.Ap2?.CheckoutMandate,
                    agentIdentity,
                    sessionState.SessionId,
                    shown?.Currency ?? sessionState.Currency,
                    shown?.Total ?? sessionState.Totals.Total,
                    ct);
                if (!ap2Validation.IsValid)
                {
                    return await BuildCompleteValidationFailureResponseAsync(
                        basketId,
                        stateData,
                        agentIdentity,
                        effectiveUcp,
                        runtimeSettings,
                        ap2Validation.ErrorCode ?? ProtocolMessageCodes.MandateRequired,
                        ap2Validation.ErrorMessage ?? "AP2 checkout_mandate validation failed.",
                        "$.ap2.checkout_mandate",
                        ct);
                }
            }

            // Resolve payment handler & validate credentials
            var handlerId = selectedInstrument.HandlerId?.Trim();
            if (string.IsNullOrWhiteSpace(handlerId))
            {
                return ProtocolResponse.BadRequest("Payment instrument 'handler_id' is required.", ProtocolMessageCodes.PaymentFailed);
            }

            var matchedHandler = await FindPaymentHandlerAsync(handlerId, basketId, ct);
            if (matchedHandler == null)
            {
                return RefuseUnknownHandler(handlerId, sessionState, runtimeSettings);
            }

            var handlerParts = matchedHandler.HandlerId.Split(':', 2);
            if (handlerParts.Length != 2)
            {
                return ProtocolResponse.BadRequest($"Invalid payment handler format: '{matchedHandler.HandlerId}'.", ProtocolMessageCodes.PaymentFailed);
            }

            var providerAlias = handlerParts[0];
            var methodAlias = handlerParts[1];
            var (paymentToken, formData, credError) = ExtractPaymentCredentials(matchedHandler, selectedInstrument);
            if (credError != null)
            {
                return ProtocolResponse.BadRequest(credError, ProtocolMessageCodes.PaymentFailed);
            }

            // Before anything that depends on the buyer: the answer must not tell whose address the shop knows
            if (IsPurchaseOrder(providerAlias, methodAlias) && PurchaseOrderNumber.Read(formData).Error is { } numberError)
            {
                return ProtocolResponse.BadRequest(numberError, ProtocolMessageCodes.PaymentFailed);
            }

            // The fee of the payment method must be in the total before the payment.
            if (await SelectPaymentMethodAsync(basketId, providerAlias, methodAlias, GetDefaultShippingCountry(runtimeSettings), ct))
            {
                sessionState = await GetCheckoutStateAsync(basketId, [], runtimeSettings, ct) ?? sessionState;
            }

            // The fee, a delivery option or a price that changed may have made the total another one than the agent has seen.
            // Once the total came from an invoice, only the invoice below decides.
            if (shown is { InvoiceId: null } &&
                await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, ct) is { } changedBasket &&
                shown.FindChange(
                    sessionState.Totals.Total,
                    sessionState.Currency,
                    changedBasket,
                    await ReadSelectedDeliveryAsync(basketId, ct)) is { } change)
            {
                return await AnswerWithCheckoutAsync(basketId, [change], stateData, agentIdentity, effectiveUcp, runtimeSettings, ct);
            }

            // Serialize concurrent completions on the same session and atomically claim it in SQL
            // before creating an invoice or charging payment so distinct Idempotency-Keys cannot double-charge.
            var sessionLock = GetCompletionSessionLock(basketId);
            await sessionLock.WaitAsync(ct);
            var claimedForCompletion = false;
            var paymentAttemptedOrSucceeded = false;
            Guid? unansweredInvoiceId = null;
            var statusToRestore = sessionState.Status;
            ProtocolSession? claim = null;
            try
            {
                var claimTask = _protocolSessionStore.TryClaimForCompletionAsync(basketId, ct);
                claimedForCompletion = claimTask == null || await claimTask;
                if (!claimedForCompletion)
                {
                    var claimedSession = await _protocolSessionStore.GetByIdAsync(basketId, ct);
                    if (claimedSession?.Status == ProtocolSessionStatuses.BuyerIsPaying)
                    {
                        return await AnswerWithCheckoutAsync(basketId, [], stateData, agentIdentity, effectiveUcp, runtimeSettings, ct);
                    }

                    return ProtocolResponse.Conflict(
                        $"Checkout session '{sessionId}' is already completing or has already completed.");
                }

                claim = await _protocolSessionStore.GetByIdAsync(basketId, ct);

                // Reload fresh basket & checkout session right before invoice creation (prevents stale totals/discounts!)
                basket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, ct) ?? basket;
                var checkoutSession = await _checkoutSessionService.GetSessionAsync(basketId, ct);
                checkoutSession.SelectedPaymentProviderAlias = providerAlias;
                checkoutSession.SelectedPaymentMethodAlias = methodAlias;

                if (IsPurchaseOrder(providerAlias, methodAlias) &&
                    (_invoiceService is not ICheckoutInvoiceService accounts ||
                     await accounts.NeedsSignInForPurchaseOrderAsync(checkoutSession.BillingAddress.Email ?? basket.BillingAddress.Email, ct)))
                {
                    await ReleaseOwnClaimAsync(basketId, claim, statusToRestore);
                    claimedForCompletion = false;
                    return await AnswerWithCheckoutAsync(
                        basketId, [SignInForPurchaseOrderMessage], stateData, agentIdentity, effectiveUcp, runtimeSettings, ct);
                }

                // Reuse existing unpaid invoice on retry or create new invoice with UCP source metadata
                var invoice = await _invoiceService.GetUnpaidInvoiceForBasketAsync(basketId, ct);
                if (invoice == null)
                {
                    var sourceMetadata = await BuildSourceMetadataAsync(agentIdentity, effectiveUcp, ct);
                    var invoiceSource = new InvoiceSource
                    {
                        Type = Constants.InvoiceSources.Ucp,
                        SourceId = agentIdentity?.AgentId,
                        DisplayName = sourceMetadata?.GetValueOrDefault(Constants.UcpMetadataKeys.AgentName)?.ToString()
                            ?? agentIdentity?.AgentId
                            ?? "UCP Agent",
                        ProtocolVersion = effectiveUcp.Version,
                        SessionId = sessionId,
                        ProfileUri = agentIdentity?.ProfileUri,
                        Metadata = sourceMetadata
                    };

                    // The shop hears of the order once it is paid
                    var orderResult = await _invoiceService.CreateOrderFromBasketAsync(
                        basket, checkoutSession, invoiceSource, ct, suppressNotifications: true);
                    if (!orderResult.Success || orderResult.ResultObject == null)
                    {
                        var errors = string.Join("; ", orderResult.Messages.Select(m => m.Message));
                        return ProtocolResponse.BadRequest($"Failed to create order: {errors}");
                    }

                    invoice = orderResult.ResultObject;
                }

                // The invoice is what gets charged, so it is what the agent must have seen and signed.
                var invoiceTotals = UcpCompletedCheckout.MapTotals(invoice, sessionState.Totals.Currency, _currencyService);
                if (shown?.FindChange(invoiceTotals.Total, invoiceTotals.Currency, basket, checkoutSession.SelectedShippingOptions) is { } invoiceChange)
                {
                    await ReleaseOwnClaimAsync(basketId, claim, statusToRestore);
                    claimedForCompletion = false;
                    await SaveShownAsync(
                        basketId,
                        stateData,
                        ShownCheckout.From(invoiceTotals.Total, invoiceTotals.Currency, basket, checkoutSession.SelectedShippingOptions, invoice.Id),
                        ct);
                    return await AnswerWithCheckoutAsync(basketId, [invoiceChange], stateData, agentIdentity, effectiveUcp, runtimeSettings, ct);
                }

                var rawPaymentIdempotencyKey = !string.IsNullOrWhiteSpace(completeRequest.IdempotencyKey)
                    ? $"ucp:{sessionId}:{agentIdentity?.AgentId ?? "anonymous"}:{completeRequest.IdempotencyKey.Trim()}"
                    : $"ucp:{sessionId}:{agentIdentity?.AgentId ?? "anonymous"}:inv:{invoice.Id:N}";
                var paymentIdempotencyKey = PaymentIdempotencyKeyHelper.Normalize(rawPaymentIdempotencyKey);

                string? methodToken = null;
                string? authToken = null;
                Dictionary<string, string>? redirectParams = null;
                Dictionary<string, string>? requestFormData = null;

                switch (matchedHandler.Type)
                {
                    case ProtocolPaymentHandlerTypes.Tokenized:
                        methodToken = paymentToken;
                        break;
                    case ProtocolPaymentHandlerTypes.Wallet:
                        authToken = paymentToken;
                        break;
                    case ProtocolPaymentHandlerTypes.Redirect:
                        redirectParams = formData != null
                            ? new Dictionary<string, string>(formData, StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (!string.IsNullOrWhiteSpace(paymentToken) && !redirectParams.ContainsKey("token"))
                        {
                            redirectParams["token"] = paymentToken;
                        }
                        if (redirectParams.Count == 0)
                        {
                            redirectParams = null;
                        }
                        break;
                    default:
                        requestFormData = formData;
                        break;
                }

                var processRequest = new ProcessPaymentRequest
                {
                    InvoiceId = invoice.Id,
                    ProviderAlias = providerAlias,
                    MethodAlias = methodAlias,
                    Amount = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    PaymentMethodToken = methodToken,
                    AuthorizationToken = authToken,
                    RedirectParams = redirectParams,
                    FormData = requestFormData,
                    IdempotencyKey = paymentIdempotencyKey
                };

                if (claim != null && !await _protocolSessionStore.TryRenewCompletionClaimAsync(claim, ct))
                {
                    claimedForCompletion = false;
                    return ProtocolResponse.Conflict(
                        $"Completing checkout session '{sessionId}' took too long, so nothing was charged. Get the checkout again.");
                }

                // From here on the buyer may be charged. Without a clear answer nobody may pay this session again.
                paymentAttemptedOrSucceeded = true;
                unansweredInvoiceId = invoice.Id;
                var paymentResult = await _paymentService.ProcessPaymentAsync(processRequest, ct);
                unansweredInvoiceId = null;

                var isUnanswered = !paymentResult.Success && paymentResult.ResultObject?.PaymentResult?.IsTransientFailure == true;
                if (!paymentResult.Success && !isUnanswered)
                {
                    paymentAttemptedOrSucceeded = false;
                    if (paymentResult.ResultObject?.PaymentResult?.Status == PaymentResultStatus.RequiresAction)
                    {
                        // A new payment of the buyer or the agent ends this one at the gateway first
                        await ReleaseOwnClaimAsync(basketId, claim, statusToRestore);
                        claimedForCompletion = false;
                        return await AnswerWithCheckoutAsync(
                            basketId, [BuyerMustConfirmMessage], stateData, agentIdentity, effectiveUcp, runtimeSettings, ct);
                    }

                    var paymentErrors = string.Join("; ", paymentResult.Messages.Select(m => m.Message));
                    return ProtocolResponse.BadRequest(
                        $"Payment failed: {paymentErrors}",
                        ProtocolMessageCodes.PaymentFailed);
                }

                // Payment succeeded (or entered Pending settlement): never revert completion claim and isolate all
                // post-charge persistence, cleanup, and notifications with CancellationToken.None (AGENTS.md Invariant #11).
                // Treat Completed, Authorized, AND SkipPaymentRecording (e.g., PO/manual where PaymentResult/ResultObject is null) as completed
                // Only Pending and a payment without a clear answer keep checkout in complete_in_progress
                // The invoice decides whether everything is paid: a gift card or a gateway can take a part of the total.
                var paymentStatus = paymentResult.ResultObject?.PaymentResult?.Status;
                var isAccepted = !isUnanswered &&
                                 paymentStatus is null or PaymentResultStatus.Completed or PaymentResultStatus.Authorized;
                var isPartlyPaid = isAccepted &&
                                   paymentResult.ResultObject != null &&
                                   await _invoiceService.GetInvoiceAsync(invoice.Id, CancellationToken.None) is { } paidInvoice &&
                                   !UcpCompletedCheckout.IsPaid(paidInvoice, _paymentService);
                var isCompleted = isAccepted && !isPartlyPaid;
                var finalStatus = isCompleted
                    ? ProtocolSessionStatuses.Completed
                    : ProtocolSessionStatuses.CompleteInProgress;

                var orderConfirmation = isCompleted ? BuildOrderConfirmation(invoice, runtimeSettings) : null;

                // Update status on sessionState snapshot for canonical full Checkout response
                var finalSessionState = new CheckoutSessionState
                {
                    SessionId = sessionState.SessionId,
                    Status = finalStatus,
                    CreatedAt = sessionState.CreatedAt,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = sessionState.ExpiresAt,
                    Currency = invoice.CurrencyCode ?? sessionState.Currency,
                    LineItems = sessionState.LineItems,
                    BillingAddress = sessionState.BillingAddress,
                    ShippingAddress = sessionState.ShippingAddress,
                    ShippingSameAsBilling = sessionState.ShippingSameAsBilling,
                    Discounts = sessionState.Discounts,
                    Fulfillment = sessionState.Fulfillment,
                    Totals = UcpCompletedCheckout.MapTotals(invoice, sessionState.Totals.Currency, _currencyService),
                    Messages = isCompleted ? [] : [isPartlyPaid ? PartlyPaidMessage : PaymentProcessingMessage],
                    ContinueUrl = isCompleted ? null : sessionState.ContinueUrl,
                    BuyerEmail = sessionState.BuyerEmail
                };

                // Never echo payment credentials back in response (PCI-DSS unidirectional rule)
                var sanitizedPayment = SanitizePaymentForResponse(completeRequest.Payment);

                var responsePayload = await BuildCheckoutResponseAsync(
                    finalSessionState,
                    stateData,
                    agentIdentity,
                    effectiveUcp,
                    runtimeSettings,
                    orderConfirmation,
                    sanitizedPayment,
                    CancellationToken.None);

                if (isCompleted)
                {
                    // While the session waits for its order to be announced, the delivery job does that too. So nothing is lost
                    // when the process stops here.
                    stateData.TerminalSnapshotJson = responsePayload.ToJsonString(UcpJsonOptions);
                    await MergeAndSaveProtocolSessionMetadataAsync(
                        basketId,
                        stateData,
                        ProtocolSessionStatuses.CompleteInProgress,
                        invoice.Id,
                        CancellationToken.None);

                    await _invoiceService.PublishDeferredInvoiceNotificationsAsync(invoice.Id, CancellationToken.None);
                    if (await _invoiceService.GetInvoiceAsync(invoice.Id, CancellationToken.None) is { } announced &&
                        !UcpCompletedCheckout.IsPlaced(announced))
                    {
                        _logger.LogWarning("UCP order {InvoiceId} is paid but was not announced yet. The delivery job tries again.", invoice.Id);
                        return ProtocolResponse.Ok(responsePayload);
                    }

                    var isFirst = await _protocolSessionStore.TryCompleteAsync(basketId, invoice.Id, CancellationToken.None);
                    await RemoveBasketOfEndedSessionAsync(basketId);
                    if (isFirst)
                    {
                        await _notificationPublisher.PublishAsync(
                            new ProtocolSessionCompletedNotification(
                                finalSessionState,
                                invoice.Id.ToString(),
                                ProtocolAliases.Ucp,
                                agentIdentity),
                            CancellationToken.None);
                    }
                }
                else
                {
                    if (isPartlyPaid)
                    {
                        await TellStaffAboutPartPaymentAsync(invoice.Id);
                    }

                    await _checkoutSessionService.SetInvoiceIdAsync(basketId, invoice.Id, CancellationToken.None);
                    await MergeAndSaveProtocolSessionMetadataAsync(
                        basketId,
                        stateData,
                        ProtocolSessionStatuses.CompleteInProgress,
                        invoice.Id,
                        CancellationToken.None);
                }

                return ProtocolResponse.Ok(responsePayload);
            }
            finally
            {
                if (unansweredInvoiceId is { } pendingInvoiceId)
                {
                    await KeepUnansweredPaymentAsync(basketId, stateData, pendingInvoiceId);
                }

                if (claimedForCompletion && !paymentAttemptedOrSucceeded)
                {
                    try
                    {
                        await ReleaseOwnClaimAsync(basketId, claim, statusToRestore);
                    }
                    catch (Exception releaseEx)
                    {
                        _logger.LogWarning(releaseEx, "Failed to release completion claim for UCP session {SessionId}.", sessionId);
                    }
                }

                sessionLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to complete UCP checkout session {SessionId}", sessionId);
            return ProtocolResponse.InternalError("Failed to complete checkout session.");
        }
    }

    private static readonly CheckoutMessageState CannotBeModifiedMessage = new()
    {
        Type = ProtocolMessageTypes.Error,
        Code = ProtocolMessageCodes.Invalid,
        Content = "Checkout cannot be modified while payment completion is in progress.",
        Severity = ProtocolMessageSeverities.Recoverable
    };

    private static readonly CheckoutMessageState PaymentProcessingMessage = new()
    {
        Type = ProtocolMessageTypes.Info,
        Code = ProtocolMessageCodes.PaymentProcessing,
        Content = "The payment is being processed. Do not pay again. Get the checkout again to see the result."
    };

    private static readonly CheckoutMessageState PartlyPaidMessage = new()
    {
        Type = ProtocolMessageTypes.Info,
        Code = ProtocolMessageCodes.PaymentIncomplete,
        Content = "Only a part of the total was paid. The shop contacts the buyer about the rest. Do not pay again."
    };

    private static readonly CheckoutMessageState BuyerMustConfirmMessage = new()
    {
        Type = ProtocolMessageTypes.Error,
        Code = ProtocolMessageCodes.PaymentRequiresBuyer,
        Path = "$.payment",
        Content = "The bank wants the buyer to confirm this payment, so nothing was charged. The buyer can pay on the shop's checkout page.",
        Severity = ProtocolMessageSeverities.RequiresBuyerInput
    };

    private static readonly CheckoutMessageState SignInForPurchaseOrderMessage = new()
    {
        Type = ProtocolMessageTypes.Error,
        Code = ProtocolMessageCodes.AccountRequired,
        Path = "$.buyer.email",
        Content = "The buyer must place this purchase order on the shop's checkout page and may have to sign in there.",
        Severity = ProtocolMessageSeverities.RequiresBuyerInput
    };

    private static bool IsPurchaseOrder(string providerAlias, string methodAlias) =>
        string.Equals(providerAlias, Constants.PaymentProviders.Aliases.Manual, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(methodAlias, Constants.PaymentProviders.Aliases.PurchaseOrder, StringComparison.OrdinalIgnoreCase);

    private async Task TellStaffAboutPartPaymentAsync(Guid invoiceId)
    {
        try
        {
            await _invoiceService.AddNoteAsync(
                new AddInvoiceNoteParameters
                {
                    InvoiceId = invoiceId,
                    Text = "An agent's payment covered only a part of the total. The order is confirmed once the rest is paid.",
                    AuthorName = "System"
                },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add a note about the part payment of invoice {InvoiceId}.", invoiceId);
        }
    }

    private async Task<Dictionary<Guid, string>> ReadSelectedDeliveryAsync(Guid sessionId, CancellationToken ct) =>
        _protocolSessionStore.DeserializeState(await _protocolSessionStore.GetByIdAsync(sessionId, ct)).SelectedShippingOptions;

    /// <summary>
    /// Remembers what the agent sees in this answer. It can only pay that, see <see cref="CompleteSessionAsync"/>.
    /// </summary>
    private async Task RememberShownAsync(CheckoutSessionState sessionState, ProtocolSessionStateData stateData, CancellationToken ct)
    {
        if (sessionState.Status is ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled or ProtocolSessionStatuses.CompleteInProgress ||
            !Guid.TryParse(sessionState.SessionId, out var sessionId) ||
            await _protocolSessionStore.GetByIdAsync(sessionId, ct) is not { } session ||
            await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = sessionId }, ct) is not { } basket)
        {
            return;
        }

        var current = _protocolSessionStore.DeserializeState(session);
        var shown = ShownCheckout.From(sessionState.Totals.Total, sessionState.Currency, basket, current.SelectedShippingOptions);
        if (current.Shown is { } known && known with { InvoiceId = null } == shown)
        {
            stateData.Shown = known;
            return;
        }

        await SaveShownAsync(sessionId, stateData, shown, ct);
    }

    private async Task SaveShownAsync(Guid sessionId, ProtocolSessionStateData stateData, ShownCheckout shown, CancellationToken ct)
    {
        stateData.Shown = shown;
        for (var attempt = 0; attempt < MaxShownSaves; attempt++)
        {
            if (await _protocolSessionStore.GetByIdAsync(sessionId, ct) is not { } session)
            {
                return;
            }

            var current = _protocolSessionStore.DeserializeState(session);
            current.Shown = shown;
            if (await _protocolSessionStore.TryUpdateStateAsync(session, _protocolSessionStore.SerializeState(current), ct))
            {
                return;
            }
        }

        // The agent is then shown the total once more before it can pay
        _logger.LogWarning("Could not save what the agent saw of UCP session {SessionId}, because it kept changing.", sessionId);
    }

    private static bool HasSameProducts(CheckoutSessionState first, CheckoutSessionState second)
    {
        return Count(first).SequenceEqual(Count(second));

        static IEnumerable<(string Product, int Quantity)> Count(CheckoutSessionState state) => state.LineItems
            .GroupBy(line => line.ProductId ?? line.Sku, StringComparer.OrdinalIgnoreCase)
            .Select(lines => (Product: lines.Key.ToUpperInvariant(), Quantity: lines.Sum(line => line.Quantity)))
            .OrderBy(line => line.Product, StringComparer.Ordinal);
    }

    /// <summary>Other lines have no discounts and delivery of their own here; those of the basket would be wrong.</summary>
    private static CheckoutSessionState With(
        CheckoutSessionState state,
        string status,
        CheckoutTotalsState totals,
        IReadOnlyList<CheckoutLineItemState>? otherLines = null) => new()
    {
        SessionId = state.SessionId,
        Status = status,
        CreatedAt = state.CreatedAt,
        UpdatedAt = state.UpdatedAt,
        ExpiresAt = state.ExpiresAt,
        Currency = totals.Currency,
        LineItems = otherLines ?? state.LineItems,
        BillingAddress = state.BillingAddress,
        ShippingAddress = state.ShippingAddress,
        ShippingSameAsBilling = state.ShippingSameAsBilling,
        Discounts = otherLines == null ? state.Discounts : [],
        Fulfillment = otherLines == null ? state.Fulfillment : null,
        Totals = totals,
        Messages = state.Messages,
        ContinueUrl = state.ContinueUrl,
        BuyerEmail = state.BuyerEmail
    };

    private ProtocolResponse RefuseUnknownHandler(string? handlerId, CheckoutSessionState sessionState, MerchelloStoreRuntimeSettings? runtimeSettings) =>
        ProtocolResponse.BadRequest(
            $"Payment handler '{handlerId}' is not enabled or available.",
            ProtocolMessageCodes.PaymentFailed,
            BuildContinueUrl(sessionState, runtimeSettings));

    /// <summary>
    /// Another request may save the basket at the same moment, so removing it can fail. The session has ended by then, and
    /// the agent must get that answer and its events.
    /// </summary>
    private async Task RemoveBasketOfEndedSessionAsync(Guid sessionId)
    {
        try
        {
            await _checkoutSessionService.ClearSessionAsync(sessionId, CancellationToken.None);
            await _checkoutService.DeleteBasket(sessionId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove the basket of UCP session {SessionId}, which has ended.", sessionId);
        }
    }

    /// <summary>
    /// Gives up a claim before anything was charged. A claim that somebody else took over meanwhile stays theirs.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="claim">The session as it was read after it was claimed, or null when that failed.</param>
    /// <param name="statusToRestore">The status from before the claim.</param>
    private async Task ReleaseOwnClaimAsync(Guid sessionId, ProtocolSession? claim, string statusToRestore)
    {
        // Renewing starts the time of the claim again, so nobody can take it over between these two steps
        if (claim == null || await _protocolSessionStore.TryRenewCompletionClaimAsync(claim, CancellationToken.None))
        {
            await _protocolSessionStore.ReleaseCompletionClaimAsync(sessionId, statusToRestore, CancellationToken.None);
        }
    }

    /// <summary>
    /// The payment broke off without an answer. The session keeps waiting for this invoice.
    /// </summary>
    private async Task KeepUnansweredPaymentAsync(Guid sessionId, ProtocolSessionStateData stateData, Guid invoiceId)
    {
        try
        {
            await MergeAndSaveProtocolSessionMetadataAsync(
                sessionId,
                stateData,
                ProtocolSessionStatuses.CompleteInProgress,
                invoiceId,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to store the invoice {InvoiceId} that UCP session {SessionId} waits for.", invoiceId, sessionId);
        }
    }

    public async Task<ProtocolResponse> CancelSessionAsync(
        string sessionId,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        using var _ = ProtocolExecutionContext.BeginScope();

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.Checkout)
        {
            return ProtocolResponse.BadRequest("Checkout capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        if (!Guid.TryParse(sessionId, out var basketId))
        {
            return ProtocolResponse.BadRequest("Invalid session ID format.");
        }

        var (protocolSession, ownershipFailure) = await VerifySessionOwnershipAsync(basketId, "checkout", agentIdentity, ct);
        if (ownershipFailure != null)
        {
            return ownershipFailure;
        }

        protocolSession = await EndAbandonedPaymentAsync(protocolSession, ct);
        if (protocolSession?.Status is ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled)
        {
            return ProtocolResponse.Conflict(
                $"Checkout session '{sessionId}' is already in terminal status '{protocolSession.Status}' and cannot be canceled.");
        }

        var sessionState = await _checkoutService.GetSessionStateAsync(
            new GetSessionStateParameters { BasketId = basketId },
            ct);
        if (sessionState == null)
        {
            return ProtocolResponse.NotFound($"Checkout session '{sessionId}' not found.");
        }

        // Nobody can start to pay while the session is being canceled, and it is not canceled while somebody pays.
        if (protocolSession != null && !await _protocolSessionStore.TryClaimForCompletionAsync(basketId, ct))
        {
            var current = await _protocolSessionStore.GetByIdAsync(basketId, ct);
            return ProtocolResponse.Conflict(current?.Status == ProtocolSessionStatuses.BuyerIsPaying
                ? BuyerIsPayingMessage
                : $"A payment for checkout session '{sessionId}' is in progress, so it cannot be canceled. Get the checkout again to see its result.");
        }

        var claim = await _protocolSessionStore.GetByIdAsync(basketId, ct);
        var isCanceled = false;
        var isClaimLost = false;
        try
        {
            var stateData = _protocolSessionStore.DeserializeState(protocolSession);

            // Build full Checkout object with status="canceled" (no continue_url, no order) per UCP v2026-08-25
            var canceledState = new CheckoutSessionState
            {
                SessionId = sessionState.SessionId,
                Status = ProtocolSessionStatuses.Canceled,
                CreatedAt = sessionState.CreatedAt,
                UpdatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = sessionState.ExpiresAt,
                Currency = sessionState.Currency,
                LineItems = sessionState.LineItems,
                BillingAddress = sessionState.BillingAddress,
                ShippingAddress = sessionState.ShippingAddress,
                ShippingSameAsBilling = sessionState.ShippingSameAsBilling,
                Discounts = sessionState.Discounts,
                Fulfillment = sessionState.Fulfillment,
                Totals = sessionState.Totals,
                Messages = [],
                ContinueUrl = null,
                BuyerEmail = sessionState.BuyerEmail
            };

            var responsePayload = await BuildCheckoutResponseAsync(
                canceledState,
                stateData,
                agentIdentity,
                effectiveUcp,
                runtimeSettings,
                orderConfirmation: null,
                sanitizedPayment: null,
                ct);

            stateData.TerminalSnapshotJson = responsePayload.ToJsonString(UcpJsonOptions);
            if (claim != null &&
                await ReadMergedMetadataAsync(basketId, stateData, ct) is { } merged &&
                !await _protocolSessionStore.TryCancelAsync(claim, merged.StateJson, ct))
            {
                isClaimLost = true;
                return ProtocolResponse.Conflict(
                    $"Canceling checkout session '{sessionId}' took too long, so it was not canceled. Get the checkout again.");
            }

            isCanceled = true;
            await RemoveBasketOfEndedSessionAsync(basketId);

            return ProtocolResponse.Ok(responsePayload);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to cancel UCP checkout session {SessionId}", sessionId);
            return ProtocolResponse.InternalError("Failed to cancel checkout session.");
        }
        finally
        {
            if (protocolSession != null && !isCanceled && !isClaimLost)
            {
                await ReleaseOwnClaimAsync(basketId, claim, protocolSession.Status);
            }
        }
    }

    #endregion

    #region Cart Operations

    public async Task<ProtocolResponse> CreateCartAsync(
        object request,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        using var _ = ProtocolExecutionContext.BeginScope();

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.Cart)
        {
            return ProtocolResponse.BadRequest("Cart capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        var agentId = agentIdentity?.AgentId;
        if (string.IsNullOrWhiteSpace(agentId))
        {
            return ProtocolResponse.Unauthorized("Agent authentication is required to create a cart.");
        }

        var createRequest = ConvertRequest<UcpCreateCartRequestDto>(request);
        if (createRequest == null)
        {
            return ProtocolResponse.BadRequest("Invalid cart creation payload.");
        }

        if (RefuseTooLarge(
                createRequest.LineItems,
                ("buyer", createRequest.Buyer),
                ("context", createRequest.Context),
                ("signals", createRequest.Signals),
                ("attribution", createRequest.Attribution)) is { } tooLarge)
        {
            return tooLarge;
        }

        var creatingNotification = new ProtocolCartCreatingNotification(createRequest, ProtocolAliases.Ucp, agentIdentity);
        if (await _notificationPublisher.PublishCancelableAsync(creatingNotification, ct))
        {
            return ProtocolResponse.BadRequest(creatingNotification.CancelReason ?? "Cart creation was cancelled.");
        }

        try
        {
            var transientMessages = new List<CheckoutMessageState>();
            var requestedCurrency = createRequest.Currency ?? createRequest.Context?.Currency;
            var currency = await ResolveRequestedCurrencyAsync(requestedCurrency, runtimeSettings, ct);
            var basket = _checkoutService.CreateBasket(
                currency,
                _currencyService?.GetCurrency(currency).Symbol ?? runtimeSettings?.Merchello.CurrencySymbol);
            AgentBasket.SetAgentBasket(basket);

            var businessCaps = BuildCapabilitiesMap(effectiveUcp);
            var negotiatedCaps = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
                UcpOperationScope.Cart,
                businessCaps,
                agentIdentity);

            var stateData = new ProtocolSessionStateData
            {
                NegotiatedCapabilities = negotiatedCaps.Keys.ToList(),
                ContextJson = SerializeOptional(createRequest.Context),
                SignalsJson = SerializeOptional(createRequest.Signals),
                AttributionJson = createRequest.Attribution.HasValue ? createRequest.Attribution.Value.GetRawText() : null
            };

            var protocolSession = new ProtocolSession
            {
                Id = basket.Id,
                StoreId = ResolveCurrentStampStoreId(),
                Protocol = ProtocolAliases.Ucp,
                SessionType = "cart",
                AgentId = agentId,
                ProfileUri = agentIdentity?.ProfileUri,
                Status = "active",
                StateJson = _protocolSessionStore.SerializeState(stateData),
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(24)
            };
            await _protocolSessionStore.UpsertAsync(protocolSession, ct);

            var defaultCountry = GetDefaultShippingCountry(runtimeSettings);
            var effectiveCountry = createRequest.Context?.AddressCountry ?? defaultCountry;

            if (createRequest.LineItems is { Count: > 0 })
            {
                await AddRequestedLineItemsAsync(basket, createRequest.LineItems, effectiveCountry, agentId, transientMessages, ct);
            }

            await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);

            ApplyBuyerMetadataAndConsent(
                createRequest.Buyer,
                stateData,
                effectiveUcp,
                negotiatedCaps,
                transientMessages);

            if (createRequest.Buyer != null || createRequest.Context != null)
            {
                basket = await ApplyAddressesAndContextAsync(
                    basket,
                    createRequest.Buyer,
                    shippingDestination: null,
                    billingAddressOverride: null,
                    createRequest.Context,
                    stateData,
                    transientMessages,
                    ct);
            }

            if (effectiveUcp.Extensions.Discount)
            {
                if (createRequest.Discounts?.Codes != null)
                {
                    basket = await SyncPromotionalDiscountCodesAsync(
                        basket,
                        createRequest.Discounts.Codes,
                        stateData,
                        runtimeSettings,
                        transientMessages,
                        agentIdentity?.AgentId,
                        ct);
                }
                else if (_checkoutDiscountService != null)
                {
                    basket = await RefreshAutomaticDiscountsAsync(basket, defaultCountry, ct);
                }
            }

            await MergeAndSaveProtocolSessionMetadataAsync(basket.Id, stateData, "active", invoiceId: null, ct);

            var sessionState = await _checkoutService.GetSessionStateAsync(
                new GetSessionStateParameters
                {
                    BasketId = basket.Id,
                    AdditionalMessages = transientMessages
                },
                ct);

            if (sessionState == null)
            {
                return ProtocolResponse.InternalError("Failed to retrieve created cart.");
            }

            await _notificationPublisher.PublishAsync(
                new ProtocolCartCreatedNotification(sessionState, ProtocolAliases.Ucp, agentIdentity),
                ct);

            var cartPayload = BuildCartResponse(sessionState, stateData, agentIdentity, effectiveUcp, runtimeSettings);
            return ProtocolResponse.Created(cartPayload);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create UCP cart for agent {AgentId}", agentId);
            return ProtocolResponse.InternalError("Failed to create cart.");
        }
    }

    public async Task<ProtocolResponse> GetCartAsync(
        string cartId,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        using var _ = ProtocolExecutionContext.BeginScope();

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.Cart)
        {
            return ProtocolResponse.BadRequest("Cart capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        if (!Guid.TryParse(cartId, out var basketId))
        {
            return ProtocolResponse.BadRequest("Invalid cart ID format.");
        }

        var (protocolSession, ownershipFailure) = await VerifySessionOwnershipAsync(basketId, "cart", agentIdentity, ct);
        if (ownershipFailure != null)
        {
            return ownershipFailure;
        }

        var sessionState = await _checkoutService.GetSessionStateAsync(
            new GetSessionStateParameters { BasketId = basketId },
            ct);

        if (sessionState == null)
        {
            return ProtocolResponse.NotFound($"Cart '{cartId}' not found.");
        }

        var stateData = _protocolSessionStore.DeserializeState(protocolSession);
        var cartPayload = BuildCartResponse(sessionState, stateData, agentIdentity, effectiveUcp, runtimeSettings);
        return ProtocolResponse.Ok(cartPayload);
    }

    public async Task<ProtocolResponse> UpdateCartAsync(
        string cartId,
        object request,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        using var _ = ProtocolExecutionContext.BeginScope();

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.Cart)
        {
            return ProtocolResponse.BadRequest("Cart capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        if (!Guid.TryParse(cartId, out var basketId))
        {
            return ProtocolResponse.BadRequest("Invalid cart ID format.");
        }

        var updateRequest = ConvertRequest<UcpUpdateCartRequestDto>(request);
        if (updateRequest == null)
        {
            return ProtocolResponse.BadRequest("Invalid cart update payload.");
        }

        if (RefuseTooLarge(
                updateRequest.LineItems,
                ("buyer", updateRequest.Buyer),
                ("context", updateRequest.Context),
                ("signals", updateRequest.Signals),
                ("attribution", updateRequest.Attribution)) is { } tooLarge)
        {
            return tooLarge;
        }

        var (protocolSession, ownershipFailure) = await VerifySessionOwnershipAsync(basketId, "cart", agentIdentity, ct);
        if (ownershipFailure != null)
        {
            return ownershipFailure;
        }

        var basket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, ct);
        if (basket == null)
        {
            return ProtocolResponse.NotFound($"Cart '{cartId}' not found.");
        }

        var updatingNotification = new ProtocolCartUpdatingNotification(cartId, updateRequest, ProtocolAliases.Ucp, agentIdentity);
        if (await _notificationPublisher.PublishCancelableAsync(updatingNotification, ct))
        {
            return ProtocolResponse.BadRequest(updatingNotification.CancelReason ?? "Cart update was cancelled.");
        }

        try
        {
            var transientMessages = new List<CheckoutMessageState>();
            var stateData = _protocolSessionStore.DeserializeState(protocolSession);
            var agentId = agentIdentity!.AgentId;
            var defaultCountry = GetDefaultShippingCountry(runtimeSettings);
            var businessCaps = BuildCapabilitiesMap(effectiveUcp);
            var negotiatedCaps = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
                UcpOperationScope.Cart,
                businessCaps,
                agentIdentity);

            if (!string.IsNullOrWhiteSpace(updateRequest.Currency) || !string.IsNullOrWhiteSpace(updateRequest.Context?.Currency))
            {
                basket.Currency = await ResolveRequestedCurrencyAsync(
                    updateRequest.Currency ?? updateRequest.Context?.Currency,
                    runtimeSettings,
                    ct);
            }

            if (updateRequest.Context != null)
            {
                stateData.ContextJson = SerializeOptional(updateRequest.Context);
            }

            if (updateRequest.Signals != null)
            {
                stateData.SignalsJson = SerializeOptional(updateRequest.Signals);
            }

            if (updateRequest.Attribution.HasValue)
            {
                stateData.AttributionJson = updateRequest.Attribution.Value.GetRawText();
            }

            var effectiveCountry = updateRequest.Context?.AddressCountry
                ?? basket.ShippingAddress.CountryCode
                ?? defaultCountry;

            if (updateRequest.LineItems != null)
            {
                await ReplaceLineItemsAsync(basket, updateRequest.LineItems, effectiveCountry, agentId, transientMessages, ct);
                await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
            }

            ApplyBuyerMetadataAndConsent(
                updateRequest.Buyer,
                stateData,
                effectiveUcp,
                negotiatedCaps,
                transientMessages);

            if (updateRequest.Buyer != null || updateRequest.Context != null)
            {
                basket = await ApplyAddressesAndContextAsync(
                    basket,
                    updateRequest.Buyer,
                    shippingDestination: null,
                    billingAddressOverride: null,
                    updateRequest.Context,
                    stateData,
                    transientMessages,
                    ct);
            }

            if (effectiveUcp.Extensions.Discount)
            {
                if (updateRequest.Discounts?.Codes != null)
                {
                    basket = await SyncPromotionalDiscountCodesAsync(
                        basket,
                        updateRequest.Discounts.Codes,
                        stateData,
                        runtimeSettings,
                        transientMessages,
                        agentIdentity?.AgentId,
                        ct);
                }
                else if (updateRequest.LineItems != null && _checkoutDiscountService != null)
                {
                    basket = await RefreshAutomaticDiscountsAsync(basket, defaultCountry, ct);
                }
            }

            await MergeAndSaveProtocolSessionMetadataAsync(basketId, stateData, "active", invoiceId: null, ct);

            var sessionState = await _checkoutService.GetSessionStateAsync(
                new GetSessionStateParameters
                {
                    BasketId = basketId,
                    AdditionalMessages = transientMessages
                },
                ct);

            if (sessionState == null)
            {
                return ProtocolResponse.NotFound($"Cart '{cartId}' not found.");
            }

            await _notificationPublisher.PublishAsync(
                new ProtocolCartUpdatedNotification(sessionState, ProtocolAliases.Ucp, agentIdentity),
                ct);

            var cartPayload = BuildCartResponse(sessionState, stateData, agentIdentity, effectiveUcp, runtimeSettings);
            return ProtocolResponse.Ok(cartPayload);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update UCP cart {CartId}", cartId);
            return ProtocolResponse.InternalError("Failed to update cart.");
        }
    }

    public async Task<ProtocolResponse> CancelCartAsync(
        string cartId,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        using var _ = ProtocolExecutionContext.BeginScope();

        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.Cart)
        {
            return ProtocolResponse.BadRequest("Cart capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        if (!Guid.TryParse(cartId, out var basketId))
        {
            return ProtocolResponse.BadRequest("Invalid cart ID format.");
        }

        var (protocolSession, ownershipFailure) = await VerifySessionOwnershipAsync(basketId, "cart", agentIdentity, ct);
        if (ownershipFailure != null)
        {
            return ownershipFailure;
        }

        var sessionState = await _checkoutService.GetSessionStateAsync(
            new GetSessionStateParameters { BasketId = basketId },
            ct);
        if (sessionState == null)
        {
            return ProtocolResponse.NotFound($"Cart '{cartId}' not found.");
        }

        try
        {
            var stateData = _protocolSessionStore.DeserializeState(protocolSession);

            // Per UCP v2026-08-25 cart/index.md: Business MUST return the cart state before deletion (no status field)
            var cartSnapshotBeforeDelete = BuildCartResponse(sessionState, stateData, agentIdentity, effectiveUcp, runtimeSettings);

            await _checkoutSessionService.ClearSessionAsync(basketId, ct);
            await _checkoutService.DeleteBasket(basketId, ct);
            await _protocolSessionStore.DeleteAsync(basketId, ct);

            await _notificationPublisher.PublishAsync(
                new ProtocolCartCanceledNotification(cartId, ProtocolAliases.Ucp, agentIdentity),
                ct);

            return ProtocolResponse.Ok(cartSnapshotBeforeDelete);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to cancel UCP cart {CartId}", cartId);
            return ProtocolResponse.InternalError("Failed to cancel cart.");
        }
    }

    #endregion

    #region Order & Catalog Operations

    public async Task<ProtocolResponse> GetOrderAsync(
        string orderId,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.Order)
        {
            return ProtocolResponse.BadRequest("Order capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        if (!Guid.TryParse(orderId, out var invoiceId))
        {
            return ProtocolResponse.BadRequest("Invalid order ID format.");
        }

        if (string.IsNullOrWhiteSpace(agentIdentity?.AgentId))
        {
            return ProtocolResponse.Unauthorized("Agent authentication is required.");
        }

        var invoice = await _invoiceService.GetInvoiceAsync(invoiceId, ct);
        var activeScope = ResolveActiveScopeFilter();
        if (invoice == null ||
            (activeScope != null && !invoice.StoreId.MatchesStoreScope(activeScope)) ||
            !string.Equals(invoice.Source?.Type, Constants.InvoiceSources.Ucp, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(invoice.Source?.SourceId) ||
            !string.Equals(invoice.Source.SourceId, agentIdentity.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            return ProtocolResponse.NotFound($"Order '{orderId}' not found.");
        }

        var publicBaseUrl = ResolvePublicBaseUrl(runtimeSettings);
        var orderJson = _orderMapper.MapInvoiceToUcpOrder(invoice, effectiveUcp.Version, publicBaseUrl, runtimeSettings);
        return ProtocolResponse.Ok(orderJson);
    }

    public async Task<ProtocolResponse> SearchCatalogAsync(
        object request,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.CatalogSearch)
        {
            return ProtocolResponse.BadRequest("Catalog search capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        var searchRequest = ConvertRequest<UcpCatalogSearchRequestDto>(request) ?? new UcpCatalogSearchRequestDto();
        var businessCaps = BuildCapabilitiesMap(effectiveUcp);
        return await _catalogService.SearchAsync(
            searchRequest,
            agentIdentity,
            effectiveUcp.Version,
            ResolvePublicBaseUrl(runtimeSettings),
            businessCaps,
            runtimeSettings,
            ct);
    }

    public async Task<ProtocolResponse> LookupCatalogItemAsync(
        string itemId,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        return await GetCatalogProductAsync(new UcpCatalogGetProductRequestDto { Id = itemId }, agentIdentity, ct);
    }

    public async Task<ProtocolResponse> LookupCatalogAsync(
        object request,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.CatalogLookup)
        {
            return ProtocolResponse.BadRequest("Catalog lookup capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        var lookupRequest = ConvertRequest<UcpCatalogLookupRequestDto>(request);
        if (lookupRequest == null)
        {
            return ProtocolResponse.BadRequest("Invalid catalog lookup request.");
        }

        var businessCaps = BuildCapabilitiesMap(effectiveUcp);
        return await _catalogService.LookupAsync(
            lookupRequest,
            agentIdentity,
            effectiveUcp.Version,
            ResolvePublicBaseUrl(runtimeSettings),
            businessCaps,
            runtimeSettings,
            ct);
    }

    public async Task<ProtocolResponse> GetCatalogProductAsync(
        object request,
        AgentIdentity? agentIdentity,
        CancellationToken ct = default)
    {
        var runtimeSettings = await GetRuntimeSettingsSafeAsync(ct);
        var effectiveUcp = GetEffectiveUcp(runtimeSettings);
        if (!effectiveUcp.Capabilities.CatalogLookup)
        {
            return ProtocolResponse.BadRequest("Catalog lookup capability is not enabled.", ProtocolErrorCodes.CapabilityUnsupported);
        }

        var productRequest = ConvertRequest<UcpCatalogGetProductRequestDto>(request);
        if (productRequest == null)
        {
            return ProtocolResponse.BadRequest("Invalid get_product request.");
        }

        var businessCaps = BuildCapabilitiesMap(effectiveUcp);
        return await _catalogService.GetProductAsync(
            productRequest,
            agentIdentity,
            effectiveUcp.Version,
            ResolvePublicBaseUrl(runtimeSettings),
            businessCaps,
            runtimeSettings,
            ct);
    }

    #endregion

    #region Cart-to-Checkout Conversion

    private async Task<ProtocolResponse> CreateSessionFromCartAsync(
        string cartIdStr,
        AgentIdentity agentIdentity,
        UcpSettings effectiveUcp,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct)
    {
        if (!Guid.TryParse(cartIdStr, out var cartBasketId))
        {
            return ProtocolResponse.BadRequest("Invalid cart_id format.");
        }

        // Idempotent conversion check: if an active checkout already exists for this cart_id, return it
        var activeScope = ResolveActiveScopeFilter();
        var existingCheckout = await _protocolSessionStore.FindActiveCheckoutByCartIdAsync(cartBasketId, agentIdentity.AgentId, ct);
        if (existingCheckout != null &&
            (!activeScope.HasValue || existingCheckout.StoreId.MatchesStoreScope(activeScope.Value)))
        {
            var existingStateData = _protocolSessionStore.DeserializeState(existingCheckout);
            if (existingCheckout.Status is ProtocolSessionStatuses.Completed &&
                !string.IsNullOrWhiteSpace(existingStateData.TerminalSnapshotJson))
            {
                return ProtocolResponse.Ok(JsonNode.Parse(existingStateData.TerminalSnapshotJson)!);
            }

            var existingSessionState = await GetCheckoutStateAsync(existingCheckout.Id, [], runtimeSettings, ct);
            if (existingSessionState != null)
            {
                var existingPayload = await BuildCheckoutResponseAsync(
                    existingSessionState,
                    existingStateData,
                    agentIdentity,
                    effectiveUcp,
                    runtimeSettings,
                    orderConfirmation: null,
                    sanitizedPayment: null,
                    ct);
                return ProtocolResponse.Created(existingPayload);
            }
        }

        var (cartSession, ownershipFailure) = await VerifySessionOwnershipAsync(cartBasketId, "cart", agentIdentity, ct);
        if (ownershipFailure != null)
        {
            return ownershipFailure;
        }

        var basket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = cartBasketId }, ct);
        if (basket == null)
        {
            return ProtocolResponse.NotFound($"Cart '{cartIdStr}' not found.");
        }

        // Convert cart ProtocolSession into a checkout ProtocolSession (preserving cart contents, ignoring overlapping fields)
        var stateData = _protocolSessionStore.DeserializeState(cartSession);
        var businessCaps = BuildCapabilitiesMap(effectiveUcp);
        var negotiatedCaps = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
            UcpOperationScope.Checkout,
            businessCaps,
            agentIdentity);

        stateData.NegotiatedCapabilities = negotiatedCaps.Keys.ToList();
        stateData.SourceMetadata = await BuildSourceMetadataAsync(agentIdentity, effectiveUcp, ct);
        stateData.SupportsMultiGroup = agentIdentity.SupportsMultiGroupFulfillment;
        stateData.Ap2Required = effectiveUcp.Extensions.Ap2Mandates &&
                                negotiatedCaps.ContainsKey(UcpExtensionNames.Ap2Mandates);

        var sessionState = await GetCheckoutStateAsync(cartBasketId, [], runtimeSettings, ct);
        if (sessionState == null)
        {
            return ProtocolResponse.NotFound($"Cart '{cartIdStr}' not found.");
        }

        var convertedSession = new ProtocolSession
        {
            Id = cartBasketId,
            StoreId = cartSession?.StoreId ?? ResolveCurrentStampStoreId(),
            Protocol = ProtocolAliases.Ucp,
            SessionType = "checkout",
            AgentId = agentIdentity.AgentId,
            ProfileUri = agentIdentity.ProfileUri,
            Status = sessionState.Status,
            LinkedCartId = cartBasketId,
            StateJson = _protocolSessionStore.SerializeState(stateData),
            CreatedAtUtc = cartSession?.CreatedAtUtc ?? DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(6)
        };
        await _protocolSessionStore.UpsertAsync(convertedSession, ct);

        var responsePayload = await BuildCheckoutResponseAsync(
            sessionState,
            stateData,
            agentIdentity,
            effectiveUcp,
            runtimeSettings,
            orderConfirmation: null,
            sanitizedPayment: null,
            ct);

        await _notificationPublisher.PublishAsync(
            new ProtocolSessionCreatedNotification(sessionState, ProtocolAliases.Ucp, agentIdentity),
            ct);

        return ProtocolResponse.Created(responsePayload);
    }

    #endregion

    #region Response Builders (UCP v2026-08-25 Schemas)

    /// <summary>
    /// The state of a checkout, with what the buyer must still do on the shop's own checkout page. An agent cannot do that
    /// for the buyer: UCP gives no proof of who the buyer is, and the terms are the buyer's to accept.
    /// </summary>
    private async Task<CheckoutSessionState?> GetCheckoutStateAsync(
        Guid basketId,
        IReadOnlyList<CheckoutMessageState> messages,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct)
    {
        var basket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, ct);
        var session = await _checkoutSessionService.GetSessionAsync(basketId, ct);
        var protocolSession = await _protocolSessionStore.GetByIdAsync(basketId, ct);
        var isBuyerPaying = protocolSession?.Status == ProtocolSessionStatuses.BuyerIsPaying;
        var isAgentPaying = protocolSession?.Status == ProtocolSessionStatuses.CompleteInProgress;
        List<CheckoutMessageState> allMessages = [.. messages];
        if (isAgentPaying)
        {
            allMessages.Add(PaymentProcessingMessage);
        }

        if (isBuyerPaying)
        {
            allMessages.Add(new CheckoutMessageState
            {
                Type = ProtocolMessageTypes.Error,
                Code = ProtocolMessageCodes.BuyerIsPaying,
                Content = BuyerIsPayingMessage,
                Severity = ProtocolMessageSeverities.RequiresBuyerInput
            });
        }

        // Once the agent pays an invoice there is nothing left to do.
        if (basket != null && !isAgentPaying && (isBuyerPaying || session?.InvoiceId.HasValue != true))
        {
            var hasDigitalProducts = await _checkoutService.BasketHasDigitalProductsAsync(
                new BasketHasDigitalProductsParameters { Basket = basket }, ct);
            var unmet = CheckoutBuyerRequirement.FindUnmet(
                runtimeSettings?.Checkout,
                basket.LineItems.Any(li => li.IsSubscriptionLine()),
                hasDigitalProducts);
            allMessages.AddRange(FindMissingFields(basket, runtimeSettings?.Checkout));
            allMessages.AddRange(unmet.Select(requirement => new CheckoutMessageState
            {
                Type = ProtocolMessageTypes.Error,
                Code = requirement.NeedsAccount
                    ? ProtocolMessageCodes.AccountRequired
                    : requirement == CheckoutBuyerRequirement.OrderTerms
                        ? ProtocolMessageCodes.TermsRequired
                        : ProtocolMessageCodes.RecurringBillingConsentRequired,
                Content = requirement.Message,
                Severity = requirement.NeedsAccount
                    ? ProtocolMessageSeverities.RequiresBuyerInput
                    : ProtocolMessageSeverities.RequiresBuyerReview
            }));

            var handlers = await _paymentHandlerExporter.ExportHandlersAsync(ProtocolAliases.Ucp, basketId.ToString(), ct);
            if (handlers.Count == 0)
            {
                allMessages.Add(new CheckoutMessageState
                {
                    Type = ProtocolMessageTypes.Error,
                    Code = ProtocolMessageCodes.PaymentMethodUnavailable,
                    Content = "This shop has no payment method that an agent can use. The buyer can pay on the shop's checkout page.",
                    Severity = ProtocolMessageSeverities.RequiresBuyerInput
                });
            }
        }

        var state = await _checkoutService.GetSessionStateAsync(
            new GetSessionStateParameters { BasketId = basketId, AdditionalMessages = allMessages },
            ct);
        if (state == null)
        {
            return null;
        }

        // What is being paid is the order. A change that was on its way when the payment started is only in the basket.
        if (isAgentPaying &&
            protocolSession!.InvoiceId is { } payingInvoiceId &&
            await _invoiceService.GetInvoiceAsync(payingInvoiceId, ct) is { } paying)
        {
            var order = UcpCompletedCheckout.MapState(protocolSession, paying, state.Totals.Currency, _currencyService);
            return With(state, ProtocolSessionStatuses.CompleteInProgress, order.Totals, HasSameProducts(order, state) ? null : order.LineItems);
        }

        // The agent must see what it is going to pay: the invoice, once there is one with another total than the basket.
        var totals = basket != null &&
                     protocolSession != null &&
                     _protocolSessionStore.DeserializeState(protocolSession) is { Shown: { InvoiceId: { } invoiceId } shown } current &&
                     shown.HasSameContents(basket, current.SelectedShippingOptions) &&
                     await _invoiceService.GetInvoiceAsync(invoiceId, ct) is { IsDeleted: false, IsCancelled: false } invoice &&
                     basket.DateUpdated <= invoice.DateCreated
            ? UcpCompletedCheckout.MapTotals(invoice, state.Totals.Currency, _currencyService)
            : state.Totals;
        return isAgentPaying || totals != state.Totals
            ? With(state, isAgentPaying ? ProtocolSessionStatuses.CompleteInProgress : state.Status, totals)
            : state;
    }

    private const string BuyerIsPayingMessage =
        "The buyer has started to pay on the shop's checkout page, so the agent cannot pay or change this checkout. " +
        "Get the checkout again to see when it is completed.";

    /// <summary>
    /// What the checkout page would also ask before it takes an order. The state service itself asks for an email address
    /// and a delivery country.
    /// </summary>
    private static IEnumerable<CheckoutMessageState> FindMissingFields(Basket basket, CheckoutSettings? settings)
    {
        var products = basket.LineItems.Where(li => li.LineItemType == LineItemType.Product).ToList();
        if (products.Count == 0)
        {
            return [];
        }

        var needsDelivery = products.Any(li => !UcpOrderMapper.IsDigitalLineItem(li));
        var hasDestination = !needsDelivery || !string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode);

        // Without a billing address of its own the order has the delivery address, so one message per field is enough.
        return CheckoutRequiredField
            .FindMissing(basket.BillingAddress, needsDelivery ? basket.ShippingAddress : null, settings)
            .Where(missing => missing.Field != CheckoutAddressField.Email &&
                              (hasDestination || missing.Field is CheckoutAddressField.Company or CheckoutAddressField.Phone))
            .GroupBy(missing => missing.Field)
            .Select(field => DescribeMissingField(field.Last()));
    }

    private static CheckoutMessageState DescribeMissingField(CheckoutRequiredField missing)
    {
        var address = missing.IsShipping
            ? "$.fulfillment.methods[0].destinations[0]"
            : "$.payment.instruments[0].billing_address";

        return new CheckoutMessageState
        {
            Type = ProtocolMessageTypes.Error,
            Code = ProtocolMessageCodes.Missing,
            Path = missing.Field switch
            {
                CheckoutAddressField.Name => "$.buyer.first_name",
                CheckoutAddressField.Phone => "$.buyer.phone_number",
                CheckoutAddressField.Address => $"{address}.street_address",
                CheckoutAddressField.City => $"{address}.address_locality",
                CheckoutAddressField.Country => $"{address}.address_country",
                CheckoutAddressField.PostalCode => $"{address}.postal_code",
                _ => null
            },
            Content = missing.Message,
            // UCP has no field for a company name, so only the buyer can enter it, on the shop's checkout page.
            Severity = missing.Field == CheckoutAddressField.Company
                ? ProtocolMessageSeverities.RequiresBuyerInput
                : ProtocolMessageSeverities.Recoverable
        };
    }

    private static readonly HashSet<string> RequiredFieldMessages = Enum.GetValues<CheckoutAddressField>()
        .SelectMany(field => new[] { new CheckoutRequiredField(field, false).Message, new CheckoutRequiredField(field, true).Message })
        .ToHashSet(StringComparer.Ordinal);

    private static bool IsMissingField(CheckoutMessageState message) =>
        message.Code == ProtocolMessageCodes.Missing && RequiredFieldMessages.Contains(message.Content);

    private static bool IsForTheBuyer(CheckoutMessageState message) =>
        message.Type == ProtocolMessageTypes.Error &&
        message.Severity is ProtocolMessageSeverities.RequiresBuyerInput or ProtocolMessageSeverities.RequiresBuyerReview;

    /// <summary>
    /// The link with which the buyer goes on with this basket on the shop's checkout page.
    /// </summary>
    private string? BuildContinueUrl(CheckoutSessionState sessionState, MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        if (string.IsNullOrWhiteSpace(sessionState.ContinueUrl))
        {
            return null;
        }

        // The buyer opens the store of the session, which can have a domain of its own.
        var baseUrl = (_storeContext is { IsDefaultStore: false }
                          ? StoreUrlHelper.NormalizeStoreBaseUrl(runtimeSettings?.Merchello.Store.WebsiteUrl, _protocolSettings.RequireHttps)
                          : null)
                      ?? ResolvePublicBaseUrl(runtimeSettings);
        var ownPath = $"/checkout/{sessionState.SessionId}";

        // A shop with its own checkout page reads the session ID from the path itself.
        if (_dataProtection == null ||
            !(runtimeSettings?.Merchello ?? _merchelloSettings).EnableCheckout ||
            sessionState.Status == ProtocolSessionStatuses.CompleteInProgress ||
            !sessionState.ContinueUrl.EndsWith(ownPath, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(sessionState.SessionId, out var sessionId))
        {
            return BuildAbsoluteUrl(baseUrl, sessionState.ContinueUrl);
        }

        var storePath = sessionState.ContinueUrl[..^ownPath.Length];
        return BuildAbsoluteUrl(
            baseUrl,
            storePath + UcpCheckoutLink.CreatePath(_dataProtection, sessionId, DateTimeOffset.UtcNow.Add(ContinueUrlLifetime)));
    }

    private async Task<JsonObject> BuildCheckoutResponseAsync(
        CheckoutSessionState sessionState,
        ProtocolSessionStateData stateData,
        AgentIdentity? agentIdentity,
        UcpSettings effectiveUcp,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        object? orderConfirmation,
        object? sanitizedPayment,
        CancellationToken ct)
    {
        var businessCaps = BuildCapabilitiesMap(effectiveUcp);
        var responseCaps = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
            UcpOperationScope.Checkout,
            businessCaps,
            agentIdentity);

        var (paymentHandlersMap, handlerOrder) = await BuildPaymentHandlerRegistryAsync(
            effectiveUcp.Version,
            sessionState.SessionId,
            ct);

        var includeDiscounts = effectiveUcp.Extensions.Discount &&
                               responseCaps.ContainsKey(UcpExtensionNames.Discount);
        var includeFulfillment = effectiveUcp.Extensions.Fulfillment &&
                                 responseCaps.ContainsKey(UcpExtensionNames.Fulfillment);
        var includeBuyerConsent = effectiveUcp.Extensions.BuyerConsent &&
                                  responseCaps.ContainsKey(UcpExtensionNames.BuyerConsent);

        var ucpMetadata = new UcpMetadata
        {
            Version = effectiveUcp.Version,
            Status = "success",
            Capabilities = responseCaps,
            PaymentHandlers = paymentHandlersMap,
            MapOrder = handlerOrder.Count > 0
                ? new Dictionary<string, List<string>>(StringComparer.Ordinal)
                {
                    ["payment_handlers"] = handlerOrder
                }
                : null
        };

        var payload = new
        {
            ucp = ucpMetadata,
            id = sessionState.SessionId,
            status = sessionState.Status,
            currency = sessionState.Currency,
            line_items = sessionState.LineItems.Select(MapLineItemResponse).ToList(),
            buyer = MapBuyerResponse(sessionState, stateData, includeBuyerConsent, runtimeSettings),
            context = DeserializeOptionalNode(stateData.ContextJson),
            signals = DeserializeOptionalNode(stateData.SignalsJson),
            attribution = DeserializeOptionalNode(stateData.AttributionJson),
            discounts = includeDiscounts ? MapDiscountsResponse(sessionState.Discounts, stateData.RequestedDiscountCodes) : null,
            fulfillment = includeFulfillment ? MapFulfillmentResponse(sessionState.Fulfillment, stateData) : null,
            payment = sanitizedPayment,
            totals = MapTotalsResponse(sessionState.Totals),
            messages = sessionState.Messages.Count > 0 ? sessionState.Messages.Select(MapMessageResponse).ToList() : null,
            links = BuildLegalLinks(runtimeSettings),
            continue_url = BuildContinueUrl(sessionState, runtimeSettings),
            expires_at = sessionState.ExpiresAt?.ToUniversalTime().ToString("O"),
            order = orderConfirmation
        };

        var node = JsonSerializer.SerializeToNode(payload, UcpJsonOptions) as JsonObject ?? new JsonObject();

        // Embed ap2.merchant_authorization (RFC 7515 Appendix F detached JWS over JCS payload minus ap2)
        // when dev.ucp.common.payment.ap2_mandate is negotiated and checkout is active
        if (stateData.Ap2Required &&
            sessionState.Status is not (ProtocolSessionStatuses.Completed or ProtocolSessionStatuses.Canceled))
        {
            var merchantAuth = await _httpMessageSigner.SignAp2MerchantAuthorizationAsync(node, keyId: null, ct);
            node["ap2"] = new JsonObject
            {
                ["merchant_authorization"] = merchantAuth
            };
        }

        await RememberShownAsync(sessionState, stateData, ct);
        return node;
    }

    private JsonObject BuildCartResponse(
        CheckoutSessionState sessionState,
        ProtocolSessionStateData stateData,
        AgentIdentity? agentIdentity,
        UcpSettings effectiveUcp,
        MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var businessCaps = BuildCapabilitiesMap(effectiveUcp);
        var responseCaps = UcpCapabilityNegotiator.BuildOperationResponseCapabilities(
            UcpOperationScope.Cart,
            businessCaps,
            agentIdentity);

        var includeDiscounts = effectiveUcp.Extensions.Discount &&
                               responseCaps.ContainsKey(UcpExtensionNames.Discount);
        var includeBuyerConsent = effectiveUcp.Extensions.BuyerConsent &&
                                  responseCaps.ContainsKey(UcpExtensionNames.BuyerConsent);

        // Filter out checkout-only readiness messages (buyer.email, fulfillment) from pre-checkout Cart responses
        var cartMessages = sessionState.Messages
            .Where(m => m.Path is null || (!m.Path.StartsWith("$.buyer.", StringComparison.Ordinal) &&
                                           !m.Path.StartsWith("$.fulfillment", StringComparison.Ordinal)))
            .ToList();

        // Cart has NO status field and NO ucp.payment_handlers per UCP v2026-08-25 cart.json
        var payload = new
        {
            ucp = new UcpMetadata
            {
                Version = effectiveUcp.Version,
                Status = "success",
                Capabilities = responseCaps
            },
            id = sessionState.SessionId,
            currency = sessionState.Currency,
            line_items = sessionState.LineItems.Select(MapLineItemResponse).ToList(),
            buyer = MapBuyerResponse(sessionState, stateData, includeBuyerConsent, runtimeSettings),
            context = DeserializeOptionalNode(stateData.ContextJson),
            signals = DeserializeOptionalNode(stateData.SignalsJson),
            attribution = DeserializeOptionalNode(stateData.AttributionJson),
            discounts = includeDiscounts ? MapDiscountsResponse(sessionState.Discounts, stateData.RequestedDiscountCodes) : null,
            totals = MapTotalsResponse(sessionState.Totals),
            messages = cartMessages.Count > 0 ? cartMessages.Select(MapMessageResponse).ToList() : null,
            continue_url = BuildContinueUrl(sessionState, runtimeSettings),
            expires_at = sessionState.ExpiresAt?.ToUniversalTime().ToString("O"),
            links = BuildLegalLinks(runtimeSettings)
        };

        return JsonSerializer.SerializeToNode(payload, UcpJsonOptions) as JsonObject ?? new JsonObject();
    }

    private static object MapLineItemResponse(CheckoutLineItemState li)
    {
        var totals = new List<object>
        {
            new { type = "subtotal", amount = li.LineTotal }
        };

        if (li.DiscountAmount > 0)
        {
            // Per UCP v2026-08-25 discount.md: line-item discounts use type "items_discount" (negative)
            totals.Add(new { type = "items_discount", amount = -li.DiscountAmount });
        }

        totals.Add(new { type = "total", amount = li.FinalTotal });

        return new
        {
            id = li.LineItemId,
            item = new
            {
                id = li.ProductId ?? li.VariantId ?? li.LineItemId,
                title = li.Name,
                price = li.UnitPrice,
                image_url = string.IsNullOrWhiteSpace(li.ImageUrl) ? null : li.ImageUrl
            },
            quantity = li.Quantity,
            totals
        };
    }

    private object? MapBuyerResponse(
        CheckoutSessionState sessionState,
        ProtocolSessionStateData stateData,
        bool includeConsent,
        MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var firstName = FirstNonEmpty(stateData.BuyerFirstName, sessionState.BillingAddress?.FirstName, sessionState.ShippingAddress?.FirstName);
        var lastName = FirstNonEmpty(stateData.BuyerLastName, sessionState.BillingAddress?.LastName, sessionState.ShippingAddress?.LastName);
        var email = FirstNonEmpty(stateData.BuyerEmail, sessionState.BuyerEmail, sessionState.BillingAddress?.Email, sessionState.ShippingAddress?.Email);
        var phone = FirstNonEmpty(stateData.BuyerPhoneNumber, sessionState.BillingAddress?.Phone, sessionState.ShippingAddress?.Phone);
        var consent = includeConsent ? BuildConsentResponse(stateData.BuyerConsent, runtimeSettings) : null;

        if (string.IsNullOrWhiteSpace(firstName) &&
            string.IsNullOrWhiteSpace(lastName) &&
            string.IsNullOrWhiteSpace(email) &&
            string.IsNullOrWhiteSpace(phone) &&
            consent == null)
        {
            return null;
        }

        return new
        {
            first_name = firstName,
            last_name = lastName,
            email,
            phone_number = phone,
            consent
        };
    }

    private Dictionary<string, object> BuildConsentResponse(
        Dictionary<string, ProtocolConsentPurposeData>? storedConsent,
        MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var privacyLinks = BuildLegalLinks(runtimeSettings);

        ProtocolConsentPurposeData GetPurpose(string key) =>
            storedConsent != null && storedConsent.TryGetValue(key, out var existing)
                ? existing
                : new ProtocolConsentPurposeData { Granted = false, Source = "business" };

        ProtocolConsentSegmentData GetSegment(ProtocolConsentPurposeData purpose, string segKey) =>
            purpose.Segments != null && purpose.Segments.TryGetValue(segKey, out var seg)
                ? seg
                : new ProtocolConsentSegmentData { Granted = purpose.Granted, Source = purpose.Source };

        var marketing = GetPurpose(UcpConsentPurposeNames.Marketing);
        var marketingEmail = GetSegment(marketing, UcpConsentPurposeNames.MarketingEmail);
        var marketingSms = GetSegment(marketing, UcpConsentPurposeNames.MarketingSms);
        var analytics = GetPurpose(UcpConsentPurposeNames.Analytics);
        var preferences = GetPurpose(UcpConsentPurposeNames.Preferences);
        var saleOrSharing = GetPurpose(UcpConsentPurposeNames.SaleOrSharing);

        var result = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [UcpConsentPurposeNames.Marketing] = new
            {
                granted = marketing.Granted,
                source = marketing.Source,
                description = "Receive promotional updates and exclusive offers.",
                links = privacyLinks,
                segments = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [UcpConsentPurposeNames.MarketingEmail] = new
                    {
                        granted = marketingEmail.Granted,
                        source = marketingEmail.Source,
                        description = "Receive promotional communications by email."
                    },
                    [UcpConsentPurposeNames.MarketingSms] = new
                    {
                        granted = marketingSms.Granted,
                        source = marketingSms.Source,
                        description = "Receive promotional text messages via SMS (requires phone number)."
                    }
                }
            },
            [UcpConsentPurposeNames.Analytics] = new
            {
                granted = analytics.Granted,
                source = analytics.Source,
                description = "Allow analytics measurement to improve store experience."
            },
            [UcpConsentPurposeNames.Preferences] = new
            {
                granted = preferences.Granted,
                source = preferences.Source,
                description = "Store buyer preferences for personalized shopping."
            },
            [UcpConsentPurposeNames.SaleOrSharing] = new
            {
                granted = saleOrSharing.Granted,
                source = saleOrSharing.Source,
                description = "Permit sharing of personal information with advertising partners."
            }
        };

        // Preserve any custom reverse-DNS consent purposes submitted by the platform
        if (storedConsent != null)
        {
            foreach (var (key, value) in storedConsent)
            {
                if (!result.ContainsKey(key))
                {
                    result[key] = new
                    {
                        granted = value.Granted,
                        source = value.Source,
                        description = $"Consent preference for {key}."
                    };
                }
            }
        }

        return result;
    }

    private static object? MapDiscountsResponse(
        IReadOnlyList<CheckoutDiscountState> appliedDiscounts,
        List<string> requestedCodes)
    {
        var appliedCodes = appliedDiscounts
            .Where(d => !string.IsNullOrWhiteSpace(d.Code))
            .Select(d => d.Code!)
            .ToList();

        // Echo submitted codes (including rejected ones per discount.md) + any applied codes
        var allCodes = requestedCodes
            .Concat(appliedCodes)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (allCodes.Count == 0 && appliedDiscounts.Count == 0)
        {
            return null;
        }

        return new
        {
            codes = allCodes.Count > 0 ? allCodes : null,
            applied = appliedDiscounts.Count > 0
                ? appliedDiscounts.Select(d => new
                {
                    code = d.IsAutomatic ? null : d.Code,
                    title = d.Name,
                    amount = d.Amount,
                    automatic = d.IsAutomatic,
                    method = d.Method,
                    priority = d.Priority,
                    allocations = d.Allocation is { Count: > 0 }
                        ? d.Allocation.Select(a => new
                        {
                            path = a.Target,
                            amount = a.Amount
                        }).ToList()
                        : null
                }).ToList()
                : null
        };
    }

    private static object? MapFulfillmentResponse(
        CheckoutFulfillmentState? fulfillment,
        ProtocolSessionStateData stateData)
    {
        if (fulfillment?.Methods == null || fulfillment.Methods.Count == 0)
        {
            return null;
        }

        var selectedDestId = stateData.SelectedDestinationId;

        return new
        {
            methods = fulfillment.Methods.Select(m => new
            {
                id = string.IsNullOrWhiteSpace(m.MethodId) ? "method_shipping" : m.MethodId,
                type = m.Type,
                line_item_ids = m.LineItemIds,
                destinations = m.Destinations is { Count: > 0 }
                    ? m.Destinations.Select(d => MapShippingDestinationResponse(d, selectedDestId)).ToList()
                    : null,
                selected_destination_id = m.Destinations is { Count: > 0 }
                    ? (selectedDestId ?? m.SelectedDestinationId ?? m.Destinations[0].Id)
                    : null,
                groups = m.Groups.Select(g => new
                {
                    id = g.GroupId,
                    line_item_ids = g.LineItemIds,
                    selected_option_id = g.SelectedOptionId,
                    options = g.Options.Select(o => new
                    {
                        id = o.OptionId,
                        title = o.Title,
                        // Per UCP v2026-08-25 description.json: description MUST be an object { plain }
                        description = !string.IsNullOrWhiteSpace(o.Description)
                            ? new { plain = o.Description }
                            : null,
                        totals = new[]
                        {
                            new { type = "total", amount = o.Amount }
                        },
                        earliest_fulfillment_time = o.EarliestFulfillmentTime,
                        latest_fulfillment_time = o.LatestFulfillmentTime
                    }).ToList()
                }).ToList()
            }).ToList()
        };
    }

    private static object MapShippingDestinationResponse(FulfillmentDestinationState destination, string? preferredId)
    {
        var addr = destination.Address;
        return new
        {
            type = "shipping_address",
            id = !string.IsNullOrWhiteSpace(preferredId) ? preferredId : destination.Id,
            first_name = addr?.FirstName,
            last_name = addr?.LastName,
            street_address = addr?.AddressOne,
            extended_address = addr?.AddressTwo,
            address_locality = addr?.TownCity,
            address_region = !string.IsNullOrWhiteSpace(addr?.RegionCode) ? addr.RegionCode : addr?.CountyState,
            postal_code = addr?.PostalCode,
            address_country = addr?.CountryCode,
            phone_number = addr?.Phone
        };
    }

    private static List<object> MapTotalsResponse(CheckoutTotalsState totals)
    {
        if (totals.Breakdown is { Count: > 0 })
        {
            return totals.Breakdown
                .Select(b => (object)new
                {
                    type = b.Type,
                    amount = b.Amount,
                    display_text = b.Label
                })
                .ToList();
        }

        // Guarantee both subtotal and total are always present per totals.json
        var list = new List<object>
        {
            new { type = "subtotal", amount = totals.Subtotal, display_text = "Subtotal" }
        };

        if (totals.ItemsDiscount > 0)
        {
            list.Add(new { type = "items_discount", amount = -totals.ItemsDiscount, display_text = "Items Discount" });
        }

        if (totals.Discount > 0)
        {
            list.Add(new { type = "discount", amount = -totals.Discount, display_text = "Discount" });
        }

        if (totals.Fulfillment > 0)
        {
            list.Add(new { type = "fulfillment", amount = totals.Fulfillment, display_text = "Shipping" });
        }

        if (totals.Tax > 0)
        {
            list.Add(new { type = "tax", amount = totals.Tax, display_text = "Tax" });
        }

        if (totals.Adjustment != 0)
        {
            list.Add(new { type = "adjustment", amount = totals.Adjustment, display_text = "Adjustment" });
        }

        list.Add(new { type = "total", amount = totals.Total, display_text = "Total" });
        return list;
    }

    private static object MapMessageResponse(CheckoutMessageState msg) => new
    {
        type = msg.Type,
        code = msg.Code,
        path = msg.Path,
        content = msg.Content,
        severity = string.Equals(msg.Type, ProtocolMessageTypes.Error, StringComparison.OrdinalIgnoreCase)
            ? (msg.Severity ?? ProtocolMessageSeverities.Recoverable)
            : null
    };

    private List<object> BuildLegalLinks(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var baseUrl = ResolvePublicBaseUrl(runtimeSettings);
        var ucpDb = runtimeSettings?.Ucp;

        var termsUrl = BuildAbsoluteUrl(baseUrl, !string.IsNullOrWhiteSpace(ucpDb?.TermsUrl) ? ucpDb.TermsUrl : "/terms");
        var privacyUrl = BuildAbsoluteUrl(baseUrl, !string.IsNullOrWhiteSpace(ucpDb?.PrivacyUrl) ? ucpDb.PrivacyUrl : "/privacy");

        return
        [
            new { type = "terms_of_service", url = termsUrl, title = "Terms of Service" },
            new { type = "privacy_policy", url = privacyUrl, title = "Privacy Policy" }
        ];
    }

    #endregion

    #region Domain Helpers (Line Items, Addresses, Fulfillment, Discounts, Consent, AP2, Payments)

    /// <summary>
    /// The answer to a request with more lines or more free data than the shop takes, or null. Ask before anything is read.
    /// </summary>
    private static ProtocolResponse? RefuseTooLarge(
        IReadOnlyCollection<UcpLineItemRequestDto>? lineItems,
        params (string Name, object? Value)[] freeData)
    {
        if (lineItems?.Count > MaxLineItemsPerRequest)
        {
            return ProtocolResponse.BadRequest(
                $"A request can have at most {MaxLineItemsPerRequest} line items (received {lineItems.Count}).",
                ProtocolErrorCodes.RequestTooLarge);
        }

        var tooLong = freeData.FirstOrDefault(part => SerializeOptional(part.Value)?.Length > MaxFreeDataLength).Name;
        return tooLong == null
            ? null
            : ProtocolResponse.BadRequest(
                $"'{tooLong}' can have at most {MaxFreeDataLength} characters.", ProtocolErrorCodes.RequestTooLarge);
    }

    /// <summary>The products that the lines ask for, read in one go.</summary>
    private async Task<RequestedProducts> LoadRequestedProductsAsync(IEnumerable<UcpLineItemRequestDto> requestedItems, CancellationToken ct)
    {
        var productIds = requestedItems
            .Where(item => item.Quantity > 0)
            .Select(item => Guid.TryParse(item.Item?.Id?.Trim(), out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty);
        var products = await _productService.GetVariantsByIds(productIds, ct);
        return new RequestedProducts(products.ToDictionary(p => p.Id), await GetAllowedProductRootIdsForActiveStoreAsync(ct));
    }

    /// <summary>
    /// Adds the products that can be bought, with a message for each that cannot.
    /// </summary>
    private async Task AddRequestedLineItemsAsync(
        Basket basket,
        IReadOnlyList<UcpLineItemRequestDto> requestedItems,
        string countryCode,
        string agentId,
        List<CheckoutMessageState> transientMessages,
        CancellationToken ct)
    {
        var products = await LoadRequestedProductsAsync(requestedItems, ct);
        for (var i = 0; i < requestedItems.Count; i++)
        {
            await AddRequestedLineItemAsync(basket, requestedItems[i], i, products, countryCode, agentId, transientMessages, ct);
        }

        // Recalculate once after batch insertion
        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = countryCode
        }, ct);
    }

    /// <summary>
    /// Adds a product that can be bought, or a message when it cannot. Returns the line that it is on. The basket is not
    /// recalculated.
    /// </summary>
    private async Task<Guid?> AddRequestedLineItemAsync(
        Basket basket,
        UcpLineItemRequestDto requested,
        int index,
        RequestedProducts products,
        string countryCode,
        string agentId,
        List<CheckoutMessageState> transientMessages,
        CancellationToken ct)
    {
        var quantity = requested.Quantity;
        if (quantity <= 0)
        {
            return null;
        }

        var rawProductId = requested.Item?.Id?.Trim();
        if (string.IsNullOrWhiteSpace(rawProductId) || !Guid.TryParse(rawProductId, out var productId))
        {
            transientMessages.Add(new CheckoutMessageState
            {
                Type = ProtocolMessageTypes.Error,
                Code = ProtocolMessageCodes.ItemUnavailable,
                Path = $"$.line_items[{index}].item.id",
                Content = $"Invalid product identifier '{rawProductId}'.",
                Severity = ProtocolMessageSeverities.Recoverable
            });
            return null;
        }

        var product = products.Find(productId);
        var unavailable = FindUnavailability(product, products.AllowedRootIds, rawProductId, index);
        if (product == null || unavailable != null)
        {
            transientMessages.Add(unavailable!);
            return null;
        }

        // The same product twice in one request becomes one line
        var alreadyInBasket = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product && li.ProductId == productId)
            .Sum(li => (long)li.Quantity);
        if (alreadyInBasket + quantity > Constants.Basket.MaxLineItemQuantity)
        {
            transientMessages.Add(CreateQuantityLimitMessage(index));
            return null;
        }

        if (_sellingPlanService != null)
        {
            var spResolution = await _sellingPlanService.ResolveSellingPlanForProductAsync(
                product.ProductRootId,
                sellingPlanId: null,
                preloadedProductRoot: product.ProductRoot,
                ct);
            if (!spResolution.IsValid)
            {
                transientMessages.Add(new CheckoutMessageState
                {
                    Type = ProtocolMessageTypes.Error,
                    Code = ProtocolMessageCodes.Invalid,
                    Path = $"$.line_items[{index}]",
                    Content = spResolution.ErrorMessage ?? $"Product '{product.Name ?? product.Sku ?? rawProductId}' requires a subscription selling plan.",
                    Severity = ProtocolMessageSeverities.Recoverable
                });
                return null;
            }
        }

        AgentBasket.SetAgentBasket(basket);
        var lineItem = _checkoutService.CreateLineItem(product, quantity);
        lineItem.ExtendedData[UcpProtocolMetadataKey] = ProtocolAliases.Ucp;
        lineItem.ExtendedData[UcpAgentIdMetadataKey] = agentId;

        if (product.ProductRoot?.IsDigitalProduct == true)
        {
            lineItem.ExtendedData["IsDigital"] = true;
        }

        await _checkoutService.AddToBasketAsync(basket, lineItem, countryCode, ct);

        var refusals = basket.Errors.Where(e => e.RelatedLineItemId == lineItem.Id).ToList();
        if (refusals.Count > 0)
        {
            basket.Errors.RemoveAll(refusals.Contains);
            transientMessages.Add(new CheckoutMessageState
            {
                Type = ProtocolMessageTypes.Error,
                Code = ProtocolMessageCodes.ItemUnavailable,
                Path = $"$.line_items[{index}]",
                Content = refusals[0].Message ?? $"Product '{rawProductId}' is unavailable.",
                Severity = ProtocolMessageSeverities.Recoverable
            });
            return null;
        }

        // The product can have joined an equal line that was already in the basket.
        var line = basket.LineItems.FirstOrDefault(li => li.Id == lineItem.Id)
            ?? basket.LineItems.FirstOrDefault(li => li.LineItemType == LineItemType.Product && li.ProductId == productId);
        return line?.Id;
    }

    private async Task ReplaceLineItemsAsync(
        Basket basket,
        IReadOnlyList<UcpLineItemRequestDto> requestedItems,
        string countryCode,
        string agentId,
        List<CheckoutMessageState> transientMessages,
        CancellationToken ct)
    {
        // Full replacement semantics per UCP v2026-08-25 PUT /checkout-sessions/{id} and PUT /carts/{id}:
        // Remove any existing product line items not present in the replacement list (or with quantity <= 0)
        var existingProducts = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Product)
            .ToList();

        var keptIds = new HashSet<Guid>();
        var products = await LoadRequestedProductsAsync(requestedItems, ct);

        for (var i = 0; i < requestedItems.Count; i++)
        {
            var req = requestedItems[i];
            if (req.Quantity <= 0)
            {
                continue;
            }

            var existing = FindMatchingLineItem(existingProducts, req);
            if (existing != null)
            {
                keptIds.Add(existing.Id);
                if (existing.Quantity != req.Quantity)
                {
                    if (await RefuseQuantityAsync(existing, req.Quantity, i, products, ct) is { } refusal)
                    {
                        transientMessages.Add(refusal);
                        continue;
                    }

                    var oldQty = existing.Quantity;
                    var changingNotification = new BasketItemQuantityChangingNotification(basket, existing, oldQty, req.Quantity);
                    if (await _notificationPublisher.PublishCancelableAsync(changingNotification, ct))
                    {
                        transientMessages.Add(new CheckoutMessageState
                        {
                            Type = ProtocolMessageTypes.Error,
                            Code = ProtocolMessageCodes.Invalid,
                            Path = $"$.line_items[{i}].quantity",
                            Content = changingNotification.CancelReason ?? "Line item quantity update was rejected.",
                            Severity = ProtocolMessageSeverities.Recoverable
                        });
                    }
                    else
                    {
                        if (_checkoutService is ILineQuantityService quantities)
                        {
                            await quantities.SetQuantityAsync(basket, existing, req.Quantity, countryCode, ct);
                        }
                        else
                        {
                            existing.Quantity = req.Quantity;
                        }

                        basket.DateUpdated = DateTime.UtcNow;
                        await _notificationPublisher.PublishAsync(
                            new BasketItemQuantityChangedNotification(basket, existing, oldQty, req.Quantity),
                            ct);
                    }
                }
            }
            else if (await AddRequestedLineItemAsync(
                         basket, req, i, products, countryCode, agentId, transientMessages, ct) is { } addedLineId)
            {
                keptIds.Add(addedLineId);
            }
        }

        // Remove omitted product line items
        var toRemove = existingProducts.Where(li => !keptIds.Contains(li.Id)).ToList();
        foreach (var removed in toRemove)
        {
            await _checkoutService.RemoveFromBasketAsync(basket, removed.Id, countryCode, ct);
        }

        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = countryCode
        }, ct);
    }

    /// <summary>
    /// Why a line that is already in the basket cannot get this quantity, or null when it can. Fewer of a product is always
    /// allowed; more of it only when it can still be bought, as for a new line.
    /// </summary>
    private async Task<CheckoutMessageState?> RefuseQuantityAsync(
        LineItem line, int quantity, int index, RequestedProducts products, CancellationToken ct)
    {
        if (quantity > Constants.Basket.MaxLineItemQuantity)
        {
            return CreateQuantityLimitMessage(index);
        }

        if (quantity < line.Quantity || line.ProductId is not { } productId)
        {
            return null;
        }

        // A request may name the line only, so its product is not always among those that were read
        var product = products.Find(productId) ?? (await _productService.GetVariantsByIds([productId], ct)).FirstOrDefault();
        return FindUnavailability(product, products.AllowedRootIds, productId.ToString(), index);
    }

    private static CheckoutMessageState CreateQuantityLimitMessage(int index) => new()
    {
        Type = ProtocolMessageTypes.Error,
        Code = ProtocolMessageCodes.QuantityLimitExceeded,
        Path = $"$.line_items[{index}].quantity",
        Content = $"Quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}.",
        Severity = ProtocolMessageSeverities.Recoverable
    };

    private static CheckoutMessageState? FindUnavailability(Product? product, IReadOnlySet<Guid>? allowedRootIds, string requestedId, int index)
    {
        if (product == null ||
            !product.CanPurchase ||
            (product.ProductRoot != null && !product.ProductRoot.IsCurrentlyPublished()) ||
            (allowedRootIds != null && !allowedRootIds.Contains(product.ProductRootId)))
        {
            return new CheckoutMessageState
            {
                Type = ProtocolMessageTypes.Error,
                Code = ProtocolMessageCodes.ItemUnavailable,
                Path = $"$.line_items[{index}]",
                Content = $"Product '{requestedId}' is unavailable.",
                Severity = ProtocolMessageSeverities.Recoverable
            };
        }

        return product.AvailableForPurchase
            ? null
            : new CheckoutMessageState
            {
                Type = ProtocolMessageTypes.Error,
                Code = ProtocolMessageCodes.OutOfStock,
                Path = $"$.line_items[{index}]",
                Content = $"Product '{product.Name ?? product.Sku ?? requestedId}' is out of stock.",
                Severity = ProtocolMessageSeverities.Recoverable
            };
    }

    /// <summary>
    /// The line that the agent means. A line ID with another product is a request to replace the product of that line.
    /// </summary>
    private static LineItem? FindMatchingLineItem(IReadOnlyList<LineItem> existing, UcpLineItemRequestDto req)
    {
        var byLineId = Guid.TryParse(req.Id, out var lineItemId)
            ? existing.FirstOrDefault(li => li.Id == lineItemId)
            : null;

        // The response gives the line ID as the item ID of a line without a product.
        var itemId = req.Item?.Id?.Trim();
        if (string.IsNullOrEmpty(itemId) ||
            (byLineId != null && Guid.TryParse(itemId, out var id) && id == (byLineId.ProductId ?? byLineId.Id)))
        {
            return byLineId;
        }

        return Guid.TryParse(itemId, out var productId)
            ? existing.FirstOrDefault(li => li.ProductId == productId)
            : null;
    }

    private void ApplyBuyerMetadataAndConsent(
        UcpBuyerInfoDto? buyer,
        ProtocolSessionStateData stateData,
        UcpSettings effectiveUcp,
        IReadOnlyDictionary<string, List<UcpResponseCapability>> negotiatedCaps,
        List<CheckoutMessageState> transientMessages)
    {
        if (buyer == null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(buyer.FirstName)) stateData.BuyerFirstName = buyer.FirstName.Trim();
        if (!string.IsNullOrWhiteSpace(buyer.LastName)) stateData.BuyerLastName = buyer.LastName.Trim();
        if (!string.IsNullOrWhiteSpace(buyer.Email)) stateData.BuyerEmail = buyer.Email.Trim();
        if (!string.IsNullOrWhiteSpace(buyer.PhoneNumber)) stateData.BuyerPhoneNumber = buyer.PhoneNumber.Trim();

        if (buyer.Consent is { Count: > 0 } &&
            effectiveUcp.Extensions.BuyerConsent &&
            negotiatedCaps.ContainsKey(UcpExtensionNames.BuyerConsent))
        {
            stateData.BuyerConsent ??= new Dictionary<string, ProtocolConsentPurposeData>(StringComparer.Ordinal);

            foreach (var (purposeKey, purposeDto) in buyer.Consent)
            {
                if (string.IsNullOrWhiteSpace(purposeKey) || purposeDto == null)
                {
                    continue;
                }

                Dictionary<string, ProtocolConsentSegmentData>? segments = null;
                if (purposeDto.Segments is { Count: > 0 })
                {
                    segments = new Dictionary<string, ProtocolConsentSegmentData>(StringComparer.Ordinal);
                    foreach (var (segKey, segDto) in purposeDto.Segments)
                    {
                        if (string.IsNullOrWhiteSpace(segKey) || segDto == null)
                        {
                            continue;
                        }

                        segments[segKey] = new ProtocolConsentSegmentData
                        {
                            Granted = segDto.Granted,
                            Source = string.Equals(segDto.Source, "business", StringComparison.OrdinalIgnoreCase)
                                ? "business"
                                : "platform"
                        };
                    }
                }

                stateData.BuyerConsent[purposeKey] = new ProtocolConsentPurposeData
                {
                    Granted = purposeDto.Granted,
                    Source = string.Equals(purposeDto.Source, "business", StringComparison.OrdinalIgnoreCase)
                        ? "business"
                        : "platform",
                    Segments = segments
                };
            }

            // Propagate marketing opt-in to Merchello's AcceptsMarketing flag
            if (stateData.BuyerConsent.TryGetValue(UcpConsentPurposeNames.Marketing, out var marketing))
            {
                var smsGranted = marketing.Segments != null &&
                                 marketing.Segments.TryGetValue(UcpConsentPurposeNames.MarketingSms, out var smsSeg) &&
                                 smsSeg.Granted;
                var emailGranted = marketing.Segments != null &&
                                   marketing.Segments.TryGetValue(UcpConsentPurposeNames.MarketingEmail, out var emailSeg)
                    ? emailSeg.Granted
                    : marketing.Granted;

                stateData.AcceptsMarketing = marketing.Granted || emailGranted || smsGranted;

                // UCP buyer-consent.md data dependency check: SMS marketing consent requires a phone number
                if (smsGranted && string.IsNullOrWhiteSpace(stateData.BuyerPhoneNumber))
                {
                    transientMessages.Add(new CheckoutMessageState
                    {
                        Type = ProtocolMessageTypes.Error,
                        Code = ProtocolMessageCodes.ConsentInvalid,
                        Path = "$.buyer.phone_number",
                        Content = "A phone number is required when SMS marketing consent is granted.",
                        Severity = ProtocolMessageSeverities.Recoverable
                    });
                }
            }
        }
    }

    private async Task<Basket> ApplyAddressesAndContextAsync(
        Basket basket,
        UcpBuyerInfoDto? buyer,
        UcpAddressDto? shippingDestination,
        UcpAddressDto? billingAddressOverride,
        UcpCartContextDto? context,
        ProtocolSessionStateData stateData,
        List<CheckoutMessageState> transientMessages,
        CancellationToken ct)
    {
        var effectiveEmail = FirstNonEmpty(
            buyer?.Email,
            stateData.BuyerEmail,
            basket.BillingAddress.Email,
            basket.ShippingAddress.Email);

        var buyerName = BuildFullName(
            FirstNonEmpty(buyer?.FirstName, stateData.BuyerFirstName),
            FirstNonEmpty(buyer?.LastName, stateData.BuyerLastName));

        var effectivePhone = FirstNonEmpty(buyer?.PhoneNumber, stateData.BuyerPhoneNumber);

        var shippingDto = MapToAddressDto(basket.ShippingAddress);
        if (shippingDestination != null)
        {
            shippingDto = MergeAddressDto(shippingDto, shippingDestination, buyerName, effectivePhone, effectiveEmail);
        }
        else if (context != null &&
                 (!string.IsNullOrWhiteSpace(context.AddressCountry) ||
                  !string.IsNullOrWhiteSpace(context.AddressRegion) ||
                  !string.IsNullOrWhiteSpace(context.PostalCode)))
        {
            if (!string.IsNullOrWhiteSpace(context.AddressCountry)) shippingDto.CountryCode = context.AddressCountry.Trim().ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(context.AddressRegion))
            {
                var region = context.AddressRegion.Trim();
                shippingDto.CountyState = region;
                shippingDto.RegionCode = region;
            }
            if (!string.IsNullOrWhiteSpace(context.PostalCode)) shippingDto.PostalCode = context.PostalCode.Trim();
        }

        if (!string.IsNullOrWhiteSpace(effectiveEmail)) shippingDto.Email = effectiveEmail;
        if (string.IsNullOrWhiteSpace(shippingDto.Name) && !string.IsNullOrWhiteSpace(buyerName)) shippingDto.Name = buyerName;
        if (string.IsNullOrWhiteSpace(shippingDto.Phone) && !string.IsNullOrWhiteSpace(effectivePhone)) shippingDto.Phone = effectivePhone;

        var billingDto = MapToAddressDto(basket.BillingAddress);
        var hasExplicitBilling = billingAddressOverride != null || HasOwnBillingAddress(basket);
        if (billingAddressOverride != null)
        {
            // A new billing address must not keep the city or postal code of the delivery address.
            var isNewAddress = !string.IsNullOrWhiteSpace(billingAddressOverride.StreetAddress) && !HasOwnBillingAddress(basket);
            billingDto = MergeAddressDto(
                isNewAddress ? new AddressDto { Company = billingDto.Company } : billingDto, billingAddressOverride, buyerName, effectivePhone, effectiveEmail);
        }
        else if (!hasExplicitBilling && !string.IsNullOrWhiteSpace(shippingDto.CountryCode))
        {
            // Default billing address from shipping destination when not separately provided
            billingDto = CloneAddressDto(shippingDto);
        }

        if (!string.IsNullOrWhiteSpace(effectiveEmail)) billingDto.Email = effectiveEmail;
        if (string.IsNullOrWhiteSpace(billingDto.Name) && !string.IsNullOrWhiteSpace(buyerName)) billingDto.Name = buyerName;
        if (string.IsNullOrWhiteSpace(billingDto.Phone) && !string.IsNullOrWhiteSpace(effectivePhone)) billingDto.Phone = effectivePhone;

        var shippingSameAsBilling = !hasExplicitBilling;
        var isPartial = string.IsNullOrWhiteSpace(effectiveEmail);

        var saveResult = await _checkoutService.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = basket,
            Email = effectiveEmail,
            BillingAddress = billingDto,
            ShippingAddress = shippingDto,
            ShippingSameAsBilling = shippingSameAsBilling,
            AcceptsMarketing = stateData.AcceptsMarketing,
            HasExplicitMarketingPreference = stateData.BuyerConsent?.ContainsKey(UcpConsentPurposeNames.Marketing) == true,
            IsPartial = isPartial,
            PreserveCurrency = true // CRITICAL: never clobber explicitly requested UCP currency!
        }, ct);

        if (!saveResult.Success)
        {
            foreach (var msg in saveResult.Messages.Where(m => m.ResultMessageType == ResultMessageType.Error))
            {
                transientMessages.Add(new CheckoutMessageState
                {
                    Type = ProtocolMessageTypes.Error,
                    Code = ProtocolMessageCodes.Invalid,
                    Path = "$.buyer",
                    Content = msg.Message ?? "Failed to update buyer or address details.",
                    Severity = ProtocolMessageSeverities.Recoverable
                });
            }

            return await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id }, ct) ?? basket;
        }

        var updatedBasket = saveResult.ResultObject
            ?? await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id }, ct)
            ?? basket;

        // If partial save skipped recalculation (e.g., shipping country set before buyer email),
        // recalculate basket totals so tax/shipping/groups are immediately accurate.
        if (isPartial && !string.IsNullOrWhiteSpace(updatedBasket.ShippingAddress.CountryCode))
        {
            await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
            {
                Basket = updatedBasket,
                CountryCode = updatedBasket.ShippingAddress.CountryCode
            }, ct);
            await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = updatedBasket }, ct);
        }

        return updatedBasket;
    }

    /// <summary>
    /// Whether the agent gave a billing address before that is not the delivery address. Without one, the billing address
    /// follows the delivery address.
    /// </summary>
    private static bool HasOwnBillingAddress(Basket basket)
    {
        var billing = basket.BillingAddress;
        var shipping = basket.ShippingAddress;
        return !string.IsNullOrWhiteSpace(billing.AddressOne) &&
               !(IsSame(billing.AddressOne, shipping.AddressOne) &&
                 IsSame(billing.TownCity, shipping.TownCity) &&
                 IsSame(billing.PostalCode, shipping.PostalCode) &&
                 IsSame(billing.CountryCode, shipping.CountryCode));

        static bool IsSame(string? first, string? second) =>
            string.Equals(first?.Trim() ?? string.Empty, second?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<Basket> ApplyFulfillmentGroupSelectionsAsync(
        Basket basket,
        UcpFulfillmentRequestDto fulfillment,
        List<CheckoutMessageState> transientMessages,
        CancellationToken ct)
    {
        var groupSelections = ExtractFulfillmentGroupSelections(fulfillment);
        if (groupSelections.Count == 0)
        {
            return basket;
        }

        var session = await _checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var selections = new Dictionary<Guid, string>(session.SelectedShippingOptions);
        var hasValidChanges = false;

        foreach (var groupSelection in groupSelections)
        {
            if (string.IsNullOrWhiteSpace(groupSelection.Id) ||
                !Guid.TryParse(groupSelection.Id, out var groupId))
            {
                transientMessages.Add(new CheckoutMessageState
                {
                    Type = ProtocolMessageTypes.Error,
                    Code = ProtocolMessageCodes.Invalid,
                    Path = "$.fulfillment.methods[0].groups",
                    Content = $"Invalid fulfillment group ID '{groupSelection.Id}'.",
                    Severity = ProtocolMessageSeverities.Recoverable
                });
                continue;
            }

            if (string.IsNullOrWhiteSpace(groupSelection.SelectedOptionId))
            {
                continue;
            }

            if (!SelectionKeyExtensions.TryParse(groupSelection.SelectedOptionId, out _, out _, out _))
            {
                transientMessages.Add(new CheckoutMessageState
                {
                    Type = ProtocolMessageTypes.Error,
                    Code = ProtocolMessageCodes.Invalid,
                    Path = "$.fulfillment.methods[0].groups",
                    Content = $"Invalid shipping option selection key '{groupSelection.SelectedOptionId}'.",
                    Severity = ProtocolMessageSeverities.Recoverable
                });
                continue;
            }

            selections[groupId] = groupSelection.SelectedOptionId.Trim();
            hasValidChanges = true;
        }

        if (!hasValidChanges)
        {
            return basket;
        }

        var result = await _checkoutService.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
        {
            Basket = basket,
            Session = session,
            Selections = selections
        }, ct);

        if (!result.Success)
        {
            foreach (var msg in result.Messages.Where(m => m.ResultMessageType == ResultMessageType.Error))
            {
                transientMessages.Add(new CheckoutMessageState
                {
                    Type = ProtocolMessageTypes.Error,
                    Code = ProtocolMessageCodes.AddressUndeliverable,
                    Path = "$.fulfillment",
                    Content = msg.Message ?? "Unable to apply selected shipping option.",
                    Severity = ProtocolMessageSeverities.Recoverable
                });
            }

            return await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id }, ct) ?? basket;
        }

        return result.ResultObject
            ?? await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id }, ct)
            ?? basket;
    }

    /// <summary>
    /// Brings the delivery of the checkout up to date before the agent sees it: chooses the only option of a group, lets go of
    /// an option that is gone, and puts today's price of the chosen options in the total. The invoice has that price too.
    /// </summary>
    private async Task<Basket> AutoSelectSingleOptionGroupsAsync(Basket basket, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(basket.ShippingAddress.CountryCode))
        {
            return basket;
        }

        var session = await _checkoutSessionService.GetSessionAsync(basket.Id, ct);
        var orderGroups = await _checkoutService.GetOrderGroupsAsync(
            new GetOrderGroupsParameters { Basket = basket, Session = session },
            ct);

        if (orderGroups?.Groups == null || orderGroups.Groups.Count == 0)
        {
            return basket;
        }

        var selections = new Dictionary<Guid, string>(session.SelectedShippingOptions);
        var isSelectionChanged = false;
        var delivery = 0m;

        foreach (var group in orderGroups.Groups)
        {
            var selectedKey = group.SelectedShippingOptionId ?? selections.GetValueOrDefault(group.GroupId);
            var selected = group.AvailableShippingOptions.FirstOrDefault(o =>
                string.Equals(o.SelectionKey, selectedKey, StringComparison.OrdinalIgnoreCase));

            if (selected == null)
            {
                isSelectionChanged |= selections.Remove(group.GroupId);
                if (group.AvailableShippingOptions.Count != 1)
                {
                    continue;
                }

                selected = group.AvailableShippingOptions[0];
                selections[group.GroupId] = selected.SelectionKey;
                isSelectionChanged = true;
            }

            delivery += selected.Cost;
        }

        if (!isSelectionChanged && (selections.Count == 0 || BasketCalculationService.GetSelectedShipping(basket) == delivery))
        {
            return basket;
        }

        // An invoice charges today's price of the shop's own options. Only the price of a carrier is kept for a while.
        var current = CheckoutSessionService.CloneCheckoutSession(session);
        foreach (var (groupId, quoted) in session.QuotedShippingCosts)
        {
            if (!SelectionKeyExtensions.IsDynamicProvider(quoted.SelectionKey))
            {
                current.QuotedShippingCosts.Remove(groupId);
            }
        }

        var saveResult = await _checkoutService.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
        {
            Basket = basket,
            Session = current,
            Selections = selections
        }, ct);

        return saveResult.ResultObject
            ?? await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id }, ct)
            ?? basket;
    }

    private async Task<IReadOnlySet<Guid>?> GetAllowedProductRootIdsForActiveStoreAsync(CancellationToken ct)
    {
        if (_storeContext == null || _multiStoreService == null)
        {
            return null;
        }

        return await _storeContext.ResolveEffectiveAllowedProductRootIdsAsync(_multiStoreService, ct);
    }

    private async Task<Basket> SyncPromotionalDiscountCodesAsync(
        Basket basket,
        IReadOnlyList<string> requestedCodes,
        ProtocolSessionStateData stateData,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        List<CheckoutMessageState> transientMessages,
        string? agentId,
        CancellationToken ct)
    {
        if (_checkoutDiscountService == null)
        {
            return basket;
        }

        var countryCode = basket.ShippingAddress.CountryCode ?? GetDefaultShippingCountry(runtimeSettings);
        var distinctRequested = requestedCodes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var normalizedRequested = distinctRequested;
        if (distinctRequested.Count > MaxDiscountCodesPerRequest)
        {
            normalizedRequested = distinctRequested.Take(MaxDiscountCodesPerRequest).ToList();
            transientMessages.Add(new CheckoutMessageState
            {
                Type = ProtocolMessageTypes.Warning,
                Code = ProtocolMessageCodes.Invalid,
                Path = "$.discounts.codes",
                Content = $"At most {MaxDiscountCodesPerRequest} discount codes may be evaluated per request."
            });
        }

        // Echo submitted codes (bounded to max per request) per UCP v2026-08-25 discount.md
        stateData.RequestedDiscountCodes = normalizedRequested;

        var existingCodeLines = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount && !string.IsNullOrWhiteSpace(GetDiscountCode(li)))
            .ToList();

        // Remove codes no longer in the requested list
        foreach (var existingLine in existingCodeLines)
        {
            var code = GetDiscountCode(existingLine);
            if (code == null || normalizedRequested.Contains(code, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (existingLine.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var discountIdObj) &&
                Guid.TryParse(discountIdObj.UnwrapJsonElement()?.ToString(), out var discountId))
            {
                var removeResult = await _checkoutDiscountService.RemovePromotionalDiscountAsync(basket, discountId, countryCode, ct);
                basket = removeResult.ResultObject ?? basket;
            }
        }

        var activeCodes = basket.LineItems
            .Where(li => li.LineItemType == LineItemType.Discount)
            .Select(GetDiscountCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var rateLimitStoreKey = ResolveCurrentStampStoreId()?.ToString("N") ?? "default";
        var rateLimitAgentKey = string.IsNullOrWhiteSpace(agentId) ? "anonymous" : agentId.Trim().ToLowerInvariant();
        var agentRateLimitKey = $"ucp-discount-attempts:{rateLimitStoreKey}:{rateLimitAgentKey}";

        for (var i = 0; i < normalizedRequested.Count; i++)
        {
            var code = normalizedRequested[i];
            if (activeCodes.Contains(code))
            {
                continue;
            }

            if (_rateLimiter != null)
            {
                var agentRateResult = _rateLimiter.TryAcquire(
                    agentRateLimitKey,
                    MaxUcpDiscountAttemptsPerMinute,
                    UcpDiscountRateLimitWindow);
                if (!agentRateResult.IsAllowed)
                {
                    transientMessages.Add(new CheckoutMessageState
                    {
                        Type = ProtocolMessageTypes.Warning,
                        Code = ProtocolMessageCodes.DiscountCodeInvalid,
                        Path = $"$.discounts.codes[{i}]",
                        Content = "Too many discount code attempts. Please wait a minute and try again."
                    });
                    break;
                }
            }

            var applyResult = await _checkoutDiscountService.ApplyDiscountCodeAsync(basket, code, countryCode, ct);
            if (!applyResult.Success)
            {
                var errorMessage = applyResult.Messages
                    .FirstOrDefault(m => m.ResultMessageType == ResultMessageType.Error)?.Message
                    ?? $"Discount code '{code}' could not be applied.";

                // Per UCP v2026-08-25 discount.md: rejected codes emit type="warning" with standard discount_code_* code
                transientMessages.Add(new CheckoutMessageState
                {
                    Type = ProtocolMessageTypes.Warning,
                    Code = MapDiscountRejectionCode(errorMessage),
                    Path = $"$.discounts.codes[{i}]",
                    Content = errorMessage
                });

                if (errorMessage.Contains("too many", StringComparison.OrdinalIgnoreCase) ||
                    errorMessage.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                continue;
            }

            basket = applyResult.ResultObject ?? basket;
            activeCodes.Add(code);
        }

        // Refresh automatic & applied promotional discounts once after syncing codes, then persist basket
        var refreshResult = await _checkoutDiscountService.RefreshPromotionalDiscountsAsync(basket, countryCode, ct);
        basket = refreshResult.ResultObject ?? basket;
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
        return basket;
    }

    private static string MapDiscountRejectionCode(string message)
    {
        var lower = message.ToLowerInvariant();
        if (lower.Contains("expired") || lower.Contains("ended"))
        {
            return ProtocolMessageCodes.DiscountCodeExpired;
        }
        if (lower.Contains("already") || lower.Contains("duplicate"))
        {
            return ProtocolMessageCodes.DiscountCodeAlreadyApplied;
        }
        if (lower.Contains("combin") || lower.Contains("stack"))
        {
            return ProtocolMessageCodes.DiscountCodeCombinationDisallowed;
        }
        if (lower.Contains("log in") || lower.Contains("logged in") || lower.Contains("account"))
        {
            return ProtocolMessageCodes.DiscountCodeUserNotLoggedIn;
        }
        if (lower.Contains("eligib") || lower.Contains("minimum") || lower.Contains("limit") || lower.Contains("customer"))
        {
            return ProtocolMessageCodes.DiscountCodeUserIneligible;
        }

        return ProtocolMessageCodes.DiscountCodeInvalid;
    }

    private async Task<(bool IsValid, string? ErrorCode, string? ErrorMessage)> ValidateAp2CheckoutMandateAsync(
        string? checkoutMandate,
        AgentIdentity? agentIdentity,
        string sessionId,
        string currency,
        long total,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(checkoutMandate))
        {
            return (false, ProtocolMessageCodes.MandateRequired, "AP2 checkout_mandate is required to complete this checkout.");
        }

        IReadOnlyList<UcpSigningKey> agentKeys = [];
        if (!string.IsNullOrWhiteSpace(agentIdentity?.ProfileUri))
        {
            var profile = await _agentProfileService.GetProfileAsync(agentIdentity.ProfileUri, ct);
            agentKeys = profile?.Keys ?? [];
        }

        var publicKeys = await _signingKeyStore.GetPublicKeysAsync(ct);
        var merchantKeys = publicKeys
            .Where(k => !string.IsNullOrWhiteSpace(k.Kid) && !string.IsNullOrWhiteSpace(k.Kty))
            .Select(k => new UcpSigningKey
            {
                Kid = k.Kid!,
                Kty = k.Kty!,
                Crv = k.Crv,
                X = k.X,
                Y = k.Y,
                Use = k.Use ?? "sig",
                Alg = k.Alg ?? "ES256"
            })
            .ToList();

        return _httpMessageSigner.VerifyAp2CheckoutMandate(
            checkoutMandate,
            agentKeys,
            merchantKeys,
            sessionId,
            currency,
            total);
    }

    private async Task<ProtocolResponse> BuildCompleteValidationFailureResponseAsync(
        Guid basketId,
        ProtocolSessionStateData stateData,
        AgentIdentity? agentIdentity,
        UcpSettings effectiveUcp,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        string errorCode,
        string errorMessage,
        string path,
        CancellationToken ct)
    {
        _ = await _checkoutService.GetSessionStateAsync(
            new GetSessionStateParameters
            {
                BasketId = basketId,
                AdditionalMessages =
                [
                    new CheckoutMessageState
                    {
                        Type = ProtocolMessageTypes.Error,
                        Code = errorCode,
                        Path = path,
                        Content = errorMessage,
                        Severity = ProtocolMessageSeverities.Recoverable
                    }
                ]
            },
            ct);

        return ProtocolResponse.BadRequest(errorMessage, errorCode);
    }

    private static (UcpPaymentInstrumentDto? Instrument, string? Error) ResolvePaymentInstrument(UcpPaymentRequestDto? payment)
    {
        if (payment?.Instruments == null || payment.Instruments.Count == 0)
        {
            return (null, "Payment instruments array must contain an instrument to complete checkout.");
        }

        if (payment.Instruments.Count == 1)
        {
            return (payment.Instruments[0], null);
        }

        var selected = payment.Instruments.Where(i => i.Selected == true).ToList();
        if (selected.Count != 1)
        {
            return (null, "Exactly one payment instrument must be marked selected when multiple instruments are provided.");
        }

        return (selected[0], null);
    }

    private static (string? Token, Dictionary<string, string>? FormData, string? Error) ExtractPaymentCredentials(
        ProtocolPaymentHandler handler,
        UcpPaymentInstrumentDto instrument)
    {
        var token = instrument.Credential?.Token;
        Dictionary<string, string>? formData = null;

        if (instrument.Credential?.AdditionalProperties is { Count: > 0 })
        {
            formData = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in instrument.Credential.AdditionalProperties)
            {
                var str = v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    formData[k] = str;
                }
            }
        }

        if (handler.Type is ProtocolPaymentHandlerTypes.Tokenized or ProtocolPaymentHandlerTypes.Wallet)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return (null, null, $"Payment credential token is required for handler '{handler.HandlerId}'.");
            }
        }
        else if (handler.Type is ProtocolPaymentHandlerTypes.Form or ProtocolPaymentHandlerTypes.Redirect)
        {
            if (string.IsNullOrWhiteSpace(token) && (formData == null || formData.Count == 0))
            {
                // Allow manual/form credential type without extra properties if credential.type is explicitly provided
                if (!string.IsNullOrWhiteSpace(instrument.Credential?.Type))
                {
                    formData = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["credential_type"] = instrument.Credential.Type
                    };
                }
                else
                {
                    return (null, null, $"Payment credential details are required for handler '{handler.HandlerId}'.");
                }
            }
        }

        return (token, formData, null);
    }

    private async Task<Basket> RefreshAutomaticDiscountsAsync(Basket basket, string defaultCountry, CancellationToken ct)
    {
        if (_checkoutDiscountService == null)
        {
            return basket;
        }

        var refreshed = await _checkoutDiscountService.RefreshPromotionalDiscountsAsync(
            basket,
            basket.ShippingAddress.CountryCode ?? defaultCountry,
            ct);
        basket = refreshed?.ResultObject ?? basket;
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
        return basket;
    }

    private async Task<ProtocolPaymentHandler?> FindPaymentHandlerAsync(string handlerId, Guid sessionId, CancellationToken ct)
    {
        var handlers = await _paymentHandlerExporter.ExportHandlersAsync(ProtocolAliases.Ucp, sessionId.ToString(), ct);
        return handlers.FirstOrDefault(h => string.Equals(h.HandlerId, handlerId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Puts the fee of the payment method that the agent chose in the total. Without a choice nothing changes.
    /// </summary>
    private async Task<Basket> ApplyRequestedPaymentMethodAsync(
        Basket basket,
        UcpPaymentRequestDto? payment,
        string defaultCountry,
        List<CheckoutMessageState> transientMessages,
        CancellationToken ct)
    {
        var (instrument, _) = ResolvePaymentInstrument(payment);
        var handlerId = instrument?.HandlerId?.Trim();
        if (string.IsNullOrEmpty(handlerId))
        {
            return basket;
        }

        var handler = await FindPaymentHandlerAsync(handlerId, basket.Id, ct);
        if (handler?.HandlerId.Split(':', 2) is not [var providerAlias, var methodAlias])
        {
            transientMessages.Add(new CheckoutMessageState
            {
                Type = ProtocolMessageTypes.Warning,
                Code = ProtocolMessageCodes.PaymentMethodUnavailable,
                Path = "$.payment.instruments",
                Content = $"Payment handler '{handlerId}' is not enabled or available."
            });
            return basket;
        }

        await SelectPaymentMethodAsync(basket.Id, providerAlias, methodAlias, defaultCountry, ct);
        return await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basket.Id }, ct) ?? basket;
    }

    /// <summary>
    /// Stores the payment method on the basket and calculates the basket with its fee, as the checkout page does.
    /// Returns false when the basket already had this payment method.
    /// </summary>
    private async Task<bool> SelectPaymentMethodAsync(
        Guid basketId,
        string providerAlias,
        string methodAlias,
        string defaultCountry,
        CancellationToken ct)
    {
        var basket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId }, ct);
        if (basket == null || BasketCalculationService.IsPaymentMethodSelected(basket, providerAlias, methodAlias))
        {
            return false;
        }

        await _checkoutService.CalculateBasketAsync(new CalculateBasketParameters
        {
            Basket = basket,
            CountryCode = basket.ShippingAddress.CountryCode ?? defaultCountry,
            RegionCode = basket.ShippingAddress.CountyState?.RegionCode,
            SelectedPaymentProviderAlias = providerAlias,
            SelectedPaymentMethodAlias = methodAlias
        }, ct);
        await _checkoutService.SaveBasketAsync(new SaveBasketParameters { Basket = basket }, ct);
        await RefreshAutomaticDiscountsAsync(basket, defaultCountry, ct);
        return true;
    }

    private static object? SanitizePaymentForResponse(UcpPaymentRequestDto? payment)
    {
        if (payment?.Instruments == null || payment.Instruments.Count == 0)
        {
            return null;
        }

        // Unidirectional PCI-DSS rule: NEVER echo payment.instruments[].credential in responses
        return new
        {
            instruments = payment.Instruments.Select(i => new
            {
                id = i.Id ?? $"instr_{Guid.NewGuid():N}"[..14],
                handler_id = i.HandlerId,
                type = i.Type ?? "card",
                selected = i.Selected,
                billing_address = i.BillingAddress,
                display = i.Display
            }).ToList()
        };
    }

    #endregion

    #region Ownership, Persistence, Discovery Builders & Utilities

    private async Task<(ProtocolSession? Session, ProtocolResponse? Failure)> VerifySessionOwnershipAsync(
        Guid id,
        string expectedSessionType,
        AgentIdentity? agentIdentity,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(agentIdentity?.AgentId))
        {
            return (null, ProtocolResponse.Unauthorized("Agent authentication is required."));
        }

        var activeScope = ResolveActiveScopeFilter();
        var session = await _protocolSessionStore.GetByIdAsync(id, ct);
        if (session == null)
        {
            // Fallback for pre-existing baskets without a ProtocolSession record
            var basket = await _checkoutService.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = id }, ct);
            if (basket == null || (activeScope.HasValue && !basket.StoreId.MatchesStoreScope(activeScope.Value)))
            {
                return (null, ProtocolResponse.NotFound($"{(expectedSessionType == "cart" ? "Cart" : "Checkout session")} '{id}' not found."));
            }

            var ownerFromLineItem = basket.LineItems
                .Select(li => li.ExtendedData.TryGetValue(UcpAgentIdMetadataKey, out var val) ? val.UnwrapJsonElement()?.ToString() : null)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

            if (string.IsNullOrWhiteSpace(ownerFromLineItem) ||
                !string.Equals(ownerFromLineItem, agentIdentity.AgentId, StringComparison.OrdinalIgnoreCase))
            {
                return (null, ProtocolResponse.NotFound($"{(expectedSessionType == "cart" ? "Cart" : "Checkout session")} '{id}' not found."));
            }

            return (null, null);
        }

        if (activeScope.HasValue && !session.StoreId.MatchesStoreScope(activeScope.Value))
        {
            // Return 404 on cross-store access to prevent resource ID enumeration
            return (null, ProtocolResponse.NotFound($"{(expectedSessionType == "cart" ? "Cart" : "Checkout session")} '{id}' not found."));
        }

        if (!string.Equals(session.AgentId, agentIdentity.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            // Return 404 on cross-agent access to prevent resource ID enumeration
            return (null, ProtocolResponse.NotFound($"{(expectedSessionType == "cart" ? "Cart" : "Checkout session")} '{id}' not found."));
        }

        if (!string.Equals(session.SessionType, expectedSessionType, StringComparison.OrdinalIgnoreCase))
        {
            return (null, ProtocolResponse.NotFound($"{(expectedSessionType == "cart" ? "Cart" : "Checkout session")} '{id}' not found."));
        }

        return (session, null);
    }

    private StoreScopeFilter? ResolveActiveScopeFilter() =>
        _storeContext?.GetScopeFilter() ?? StoreContext.TryGetAmbientScopeFilter();

    private Guid? ResolveCurrentStampStoreId()
    {
        if (_storeContext != null)
        {
            return _storeContext.GetStampStoreId();
        }

        var ambient = StoreContext.TryGetAmbientScopeFilter();
        return ambient is { StoreId: var sid } && sid != Guid.Empty ? sid : null;
    }

    private async Task MergeAndSaveProtocolSessionMetadataAsync(
        Guid sessionId,
        ProtocolSessionStateData updatedMetadata,
        string? status,
        Guid? invoiceId,
        CancellationToken ct)
    {
        var persisted = await ReadMergedMetadataAsync(sessionId, updatedMetadata, ct);
        if (persisted == null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            persisted.Status = status;
        }
        else
        {
            persisted.WithoutClaim();
        }

        if (invoiceId.HasValue)
        {
            persisted.InvoiceId = invoiceId;
        }

        await _protocolSessionStore.UpsertAsync(persisted, ct);
    }

    /// <summary>
    /// The stored session with the UCP metadata of a request put into its state. Saves nothing.
    /// </summary>
    private async Task<ProtocolSession?> ReadMergedMetadataAsync(
        Guid sessionId,
        ProtocolSessionStateData updatedMetadata,
        CancellationToken ct)
    {
        var persisted = await _protocolSessionStore.GetByIdAsync(sessionId, ct);
        if (persisted == null)
        {
            return null;
        }

        // Preserve shipping/address fields written by CheckoutSessionService while updating UCP metadata fields
        var current = _protocolSessionStore.DeserializeState(persisted);
        current.BuyerFirstName = updatedMetadata.BuyerFirstName ?? current.BuyerFirstName;
        current.BuyerLastName = updatedMetadata.BuyerLastName ?? current.BuyerLastName;
        current.BuyerEmail = updatedMetadata.BuyerEmail ?? current.BuyerEmail;
        current.BuyerPhoneNumber = updatedMetadata.BuyerPhoneNumber ?? current.BuyerPhoneNumber;
        var hasUpdatedMarketingConsent = updatedMetadata.BuyerConsent != null &&
                                         updatedMetadata.BuyerConsent.ContainsKey(UcpConsentPurposeNames.Marketing);
        current.AcceptsMarketing = hasUpdatedMarketingConsent
            ? updatedMetadata.AcceptsMarketing
            : (updatedMetadata.AcceptsMarketing || current.AcceptsMarketing);
        if (hasUpdatedMarketingConsent)
        {
            current.HasExplicitMarketingPreference = true;
        }
        current.SelectedDestinationId = updatedMetadata.SelectedDestinationId ?? current.SelectedDestinationId;
        current.RequestedDiscountCodes = updatedMetadata.RequestedDiscountCodes;
        current.BuyerConsent = updatedMetadata.BuyerConsent ?? current.BuyerConsent;
        current.ContextJson = updatedMetadata.ContextJson ?? current.ContextJson;
        current.SignalsJson = updatedMetadata.SignalsJson ?? current.SignalsJson;
        current.AttributionJson = updatedMetadata.AttributionJson ?? current.AttributionJson;
        current.NegotiatedCapabilities = updatedMetadata.NegotiatedCapabilities.Count > 0
            ? updatedMetadata.NegotiatedCapabilities
            : current.NegotiatedCapabilities;
        current.SupportsMultiGroup = updatedMetadata.SupportsMultiGroup ?? current.SupportsMultiGroup;
        current.Ap2Required = updatedMetadata.Ap2Required;
        current.SourceMetadata = updatedMetadata.SourceMetadata ?? current.SourceMetadata;
        current.TerminalSnapshotJson = updatedMetadata.TerminalSnapshotJson ?? current.TerminalSnapshotJson;
        current.Shown = updatedMetadata.Shown ?? current.Shown;
        persisted.StateJson = _protocolSessionStore.SerializeState(current);
        return persisted;
    }

    private async Task UpdateProtocolSessionStatusAsync(Guid sessionId, string status, CancellationToken ct)
    {
        // Only a payment itself says that it goes on. The one that was read here may have ended.
        if (status == ProtocolSessionStatuses.CompleteInProgress)
        {
            return;
        }

        var persisted = await _protocolSessionStore.GetByIdAsync(sessionId, ct);
        if (persisted == null || string.Equals(persisted.Status, status, StringComparison.Ordinal))
        {
            return;
        }

        persisted.Status = status;
        await _protocolSessionStore.UpsertAsync(persisted, ct);
    }

    private Dictionary<string, List<UcpCapability>> BuildCapabilitiesMap(UcpSettings settings)
    {
        var v = settings.Version;
        var map = new Dictionary<string, List<UcpCapability>>(StringComparer.Ordinal);

        if (settings.Capabilities.Checkout)
        {
            map[UcpCapabilityNames.Checkout] =
            [
                new UcpCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/checkout/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/checkout.json"
                }
            ];
        }

        if (settings.Capabilities.Cart)
        {
            map[UcpCapabilityNames.Cart] =
            [
                new UcpCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/cart/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/cart.json"
                }
            ];
        }

        if (settings.Capabilities.Order)
        {
            map[UcpCapabilityNames.Order] =
            [
                new UcpCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/order/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/order.json"
                }
            ];
        }

        if (settings.Capabilities.CatalogSearch)
        {
            map[UcpCapabilityNames.CatalogSearch] =
            [
                new UcpCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/catalog/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/catalog_search.json"
                }
            ];
        }

        if (settings.Capabilities.CatalogLookup)
        {
            map[UcpCapabilityNames.CatalogLookup] =
            [
                new UcpCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/catalog/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/catalog_lookup.json"
                }
            ];
        }

        // Extensions declare only enabled parent capabilities
        var cartAndCheckoutParents = BuildEnabledParents(
            (settings.Capabilities.Checkout, UcpCapabilityNames.Checkout),
            (settings.Capabilities.Cart, UcpCapabilityNames.Cart));

        if (settings.Extensions.Discount && cartAndCheckoutParents != null)
        {
            map[UcpExtensionNames.Discount] =
            [
                new UcpCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/discount/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/discount.json",
                    Extends = cartAndCheckoutParents
                }
            ];
        }

        if (settings.Extensions.BuyerConsent && cartAndCheckoutParents != null)
        {
            map[UcpExtensionNames.BuyerConsent] =
            [
                new UcpCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/buyer-consent/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/buyer_consent.json",
                    Extends = cartAndCheckoutParents
                }
            ];
        }

        var fulfillmentParents = BuildEnabledParents(
            (settings.Capabilities.Checkout, UcpCapabilityNames.Checkout),
            (settings.Capabilities.CatalogSearch, UcpCapabilityNames.CatalogSearch),
            (settings.Capabilities.CatalogLookup, UcpCapabilityNames.CatalogLookup));

        if (settings.Extensions.Fulfillment && fulfillmentParents != null)
        {
            map[UcpExtensionNames.Fulfillment] =
            [
                new UcpCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/fulfillment/",
                    Schema = $"https://ucp.dev/{v}/schemas/shopping/fulfillment.json",
                    Extends = fulfillmentParents,
                    Config = new
                    {
                        method_combinations = new[] { new[] { ProtocolFulfillmentTypes.Shipping } }
                    }
                }
            ];
        }

        if (settings.Extensions.Ap2Mandates && settings.Capabilities.Checkout)
        {
            map[UcpExtensionNames.Ap2Mandates] =
            [
                new UcpCapability
                {
                    Version = v,
                    Spec = $"https://ucp.dev/{v}/specification/ap2-mandates/",
                    Schema = $"https://ucp.dev/{v}/schemas/common/payment_ap2_mandate.json",
                    Extends = UcpCapabilityNames.Checkout
                }
            ];
        }

        return map;
    }

    private static object? BuildEnabledParents(params (bool Enabled, string Name)[] candidates)
    {
        var enabled = candidates.Where(c => c.Enabled).Select(c => c.Name).ToList();
        return enabled.Count switch
        {
            0 => null,
            1 => enabled[0],
            _ => enabled
        };
    }

    private async Task<(Dictionary<string, List<UcpPaymentHandlerDeclaration>> Map, List<string> Order)> BuildPaymentHandlerRegistryAsync(
        string version,
        string? sessionId,
        CancellationToken ct)
    {
        var handlers = await _paymentHandlerExporter.ExportHandlersAsync(ProtocolAliases.Ucp, sessionId, ct);
        var map = new Dictionary<string, List<UcpPaymentHandlerDeclaration>>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var h in handlers)
        {
            var ns = !string.IsNullOrWhiteSpace(h.Namespace)
                ? h.Namespace
                : $"io.merchello.payments.{h.HandlerId.Split(':')[0].ToLowerInvariant()}";

            if (!map.TryGetValue(ns, out var entries))
            {
                entries = [];
                map[ns] = entries;
                order.Add(ns);
            }

            entries.Add(new UcpPaymentHandlerDeclaration
            {
                Id = h.HandlerId,
                Version = version,
                AvailableInstruments = h.AvailableInstruments is { Count: > 0 }
                    ? h.AvailableInstruments.Select(t => new UcpAvailablePaymentInstrument { Type = t }).ToList()
                    : null,
                Config = h.Config
            });
        }

        return (map, order);
    }

    private async Task<Dictionary<string, object>?> BuildSourceMetadataAsync(
        AgentIdentity? agentIdentity,
        UcpSettings effectiveUcp,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(agentIdentity?.ProfileUri))
        {
            return null;
        }

        var metadata = new Dictionary<string, object>(StringComparer.Ordinal);
        try
        {
            var profile = await _agentProfileService.GetProfileAsync(agentIdentity.ProfileUri, ct);
            if (profile != null)
            {
                if (!string.IsNullOrWhiteSpace(profile.Name))
                {
                    metadata[Constants.UcpMetadataKeys.AgentName] = profile.Name;
                }

                var webhookUrl = _agentProfileService.GetOrderWebhookUrl(profile);
                if (!string.IsNullOrWhiteSpace(webhookUrl) &&
                    UrlSecurityValidator.TryValidatePublicHttpUrl(webhookUrl, requireHttps: true, out _, out _))
                {
                    metadata[Constants.UcpMetadataKeys.WebhookUrl] = webhookUrl;
                }

                var capabilities = profile.GetCapabilityNames();
                if (capabilities.Count > 0)
                {
                    metadata[Constants.UcpMetadataKeys.AgentCapabilities] = capabilities;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to enrich invoice source metadata from profile {ProfileUri}", agentIdentity.ProfileUri);
        }

        return metadata.Count > 0 ? metadata : null;
    }

    private static UcpAddressDto? ExtractPreferredDestinationAddress(UcpFulfillmentRequestDto? fulfillment)
    {
        if (fulfillment?.Methods == null)
        {
            return null;
        }

        foreach (var method in fulfillment.Methods)
        {
            if (method.Destinations == null || method.Destinations.Count == 0)
            {
                continue;
            }

            var selected = !string.IsNullOrWhiteSpace(method.SelectedDestinationId)
                ? method.Destinations.FirstOrDefault(d => string.Equals(d.Id, method.SelectedDestinationId, StringComparison.OrdinalIgnoreCase))
                : null;

            var chosen = selected ?? method.Destinations[0];
            if (!string.IsNullOrWhiteSpace(chosen.AddressCountry) ||
                !string.IsNullOrWhiteSpace(chosen.StreetAddress) ||
                !string.IsNullOrWhiteSpace(chosen.PostalCode))
            {
                return chosen.ToAddressDto();
            }
        }

        return null;
    }

    private static UcpAddressDto? ExtractPrimaryBillingAddress(UcpPaymentRequestDto? payment)
    {
        if (payment?.Instruments == null || payment.Instruments.Count == 0)
        {
            return null;
        }

        var selected = payment.Instruments.FirstOrDefault(i => i.Selected == true) ?? payment.Instruments[0];
        return selected.BillingAddress;
    }

    private static List<UcpFulfillmentGroupSelectionDto> ExtractFulfillmentGroupSelections(UcpFulfillmentRequestDto fulfillment)
    {
        if (fulfillment.Methods == null)
        {
            return [];
        }

        return fulfillment.Methods
            .Where(m => m.Groups != null)
            .SelectMany(m => m.Groups!)
            .Where(g => !string.IsNullOrWhiteSpace(g.Id))
            .GroupBy(g => g.Id!, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();
    }

    private static AddressDto MapToAddressDto(Address address) => new()
    {
        Name = address.Name,
        Company = address.Company,
        AddressOne = address.AddressOne,
        AddressTwo = address.AddressTwo,
        TownCity = address.TownCity,
        CountyState = address.CountyState.Name,
        RegionCode = address.CountyState.RegionCode,
        PostalCode = address.PostalCode,
        Country = address.Country,
        CountryCode = address.CountryCode,
        Email = address.Email,
        Phone = address.Phone
    };

    private static AddressDto CloneAddressDto(AddressDto source) => new()
    {
        Name = source.Name,
        Company = source.Company,
        AddressOne = source.AddressOne,
        AddressTwo = source.AddressTwo,
        TownCity = source.TownCity,
        CountyState = source.CountyState,
        RegionCode = source.RegionCode,
        PostalCode = source.PostalCode,
        Country = source.Country,
        CountryCode = source.CountryCode,
        Email = source.Email,
        Phone = source.Phone
    };

    private static AddressDto MergeAddressDto(
        AddressDto target,
        UcpAddressDto source,
        string? fallbackName,
        string? fallbackPhone,
        string? fallbackEmail)
    {
        var fullName = BuildFullName(source.FirstName, source.LastName) ?? fallbackName;
        if (!string.IsNullOrWhiteSpace(fullName)) target.Name = fullName;
        if (!string.IsNullOrWhiteSpace(source.StreetAddress)) target.AddressOne = source.StreetAddress.Trim();
        if (source.ExtendedAddress != null) target.AddressTwo = string.IsNullOrWhiteSpace(source.ExtendedAddress) ? null : source.ExtendedAddress.Trim();
        if (!string.IsNullOrWhiteSpace(source.AddressLocality)) target.TownCity = source.AddressLocality.Trim();
        if (!string.IsNullOrWhiteSpace(source.AddressRegion))
        {
            var region = source.AddressRegion.Trim();
            target.CountyState = region;
            target.RegionCode = region;
        }
        if (!string.IsNullOrWhiteSpace(source.PostalCode)) target.PostalCode = source.PostalCode.Trim();
        if (!string.IsNullOrWhiteSpace(source.AddressCountry)) target.CountryCode = source.AddressCountry.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(source.PhoneNumber)) target.Phone = source.PhoneNumber.Trim();
        else if (string.IsNullOrWhiteSpace(target.Phone) && !string.IsNullOrWhiteSpace(fallbackPhone)) target.Phone = fallbackPhone;
        if (!string.IsNullOrWhiteSpace(fallbackEmail)) target.Email = fallbackEmail;
        return target;
    }

    private static string? BuildFullName(string? firstName, string? lastName)
    {
        var joined = string.Join(" ", new[] { firstName?.Trim(), lastName?.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return string.IsNullOrWhiteSpace(joined) ? null : joined;
    }

    private static string? GetDiscountCode(LineItem li)
        => li.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountCode, out var obj)
            ? obj.UnwrapJsonElement()?.ToString()
            : null;

    private async Task<string> ResolveRequestedCurrencyAsync(
        string? requestedCurrency,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        CancellationToken ct)
    {
        var storeCurrency = !string.IsNullOrWhiteSpace(runtimeSettings?.Merchello.StoreCurrencyCode)
            ? runtimeSettings.Merchello.StoreCurrencyCode.Trim().ToUpperInvariant()
            : _merchelloSettings.StoreCurrencyCode.Trim().ToUpperInvariant();

        if (string.IsNullOrWhiteSpace(requestedCurrency))
        {
            return storeCurrency;
        }

        var normalized = requestedCurrency.Trim().ToUpperInvariant();
        if (normalized.Length != 3 || !normalized.All(char.IsAsciiLetter))
        {
            return storeCurrency;
        }

        if (string.Equals(normalized, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return storeCurrency;
        }

        if (_exchangeRateCache != null)
        {
            var rate = await _exchangeRateCache.GetRateAsync(storeCurrency, normalized, ct);
            if (rate is not > 0m)
            {
                _logger.LogWarning(
                    "Requested UCP currency {RequestedCurrency} has no available exchange rate from {StoreCurrency}; falling back to store currency.",
                    normalized,
                    storeCurrency);
                return storeCurrency;
            }
        }

        return normalized;
    }

    private long ToMinorUnits(decimal amount, string currencyCode)
        => _currencyService != null
            ? _currencyService.ToMinorUnits(amount, currencyCode)
            : (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero);

    private string GetDefaultShippingCountry(MerchelloStoreRuntimeSettings? runtimeSettings)
        => runtimeSettings?.Merchello.DefaultShippingCountry ?? _merchelloSettings.DefaultShippingCountry ?? "US";

    private string ResolveOriginBaseUrl(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var candidates = new[]
        {
            runtimeSettings?.Ucp.PublicBaseUrl,
            _protocolSettings.PublicBaseUrl,
            runtimeSettings?.Merchello.Store.WebsiteUrl,
            _merchelloSettings.Store.WebsiteUrl
        };

        foreach (var candidate in candidates)
        {
            if (StoreUrlHelper.NormalizeOriginRoot(candidate, _protocolSettings.RequireHttps) is { } origin)
            {
                return origin;
            }
        }

        return "https://localhost";
    }

    private string ResolvePublicBaseUrl(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var candidates = new[]
        {
            runtimeSettings?.Ucp.PublicBaseUrl,
            _protocolSettings.PublicBaseUrl,
            runtimeSettings?.Merchello.Store.WebsiteUrl,
            _merchelloSettings.Store.WebsiteUrl
        };

        foreach (var candidate in candidates)
        {
            if (StoreUrlHelper.NormalizeStoreBaseUrl(candidate, _protocolSettings.RequireHttps) is { } normalized)
            {
                return normalized;
            }
        }

        return "https://localhost";
    }

    private static string BuildAbsoluteUrl(string baseUrl, string pathOrUrl)
        => StoreUrlHelper.BuildStorefrontUrl(baseUrl, pathOrUrl);

    private async Task<MerchelloStoreRuntimeSettings?> GetRuntimeSettingsSafeAsync(CancellationToken ct)
    {
        return _storeSettingsService == null ? null : await _storeSettingsService.GetRuntimeSettingsAsync(ct);
    }

    private UcpSettings GetEffectiveUcp(MerchelloStoreRuntimeSettings? runtimeSettings)
    {
        var db = runtimeSettings?.Ucp;
        var cfg = _protocolSettings.Ucp;

        return new UcpSettings
        {
            Version = cfg.Version,
            AllowedAgents = db?.AllowedAgents ?? cfg.AllowedAgents,
            SigningKeyRotationDays = cfg.SigningKeyRotationDays,
            WebhookTimeoutSeconds = db?.WebhookTimeoutSeconds ?? cfg.WebhookTimeoutSeconds,
            Capabilities = new UcpCapabilitySettings
            {
                Checkout = db?.CapabilityCheckout ?? cfg.Capabilities.Checkout,
                Order = db?.CapabilityOrder ?? cfg.Capabilities.Order,
                Cart = db?.CapabilityCart ?? cfg.Capabilities.Cart,
                CatalogSearch = db?.CapabilityCatalogSearch ?? cfg.Capabilities.CatalogSearch,
                CatalogLookup = db?.CapabilityCatalogLookup ?? cfg.Capabilities.CatalogLookup
            },
            Extensions = new UcpExtensionSettings
            {
                Discount = db?.ExtensionDiscount ?? cfg.Extensions.Discount,
                Fulfillment = db?.ExtensionFulfillment ?? cfg.Extensions.Fulfillment,
                BuyerConsent = db?.ExtensionBuyerConsent ?? cfg.Extensions.BuyerConsent,
                Ap2Mandates = db?.ExtensionAp2Mandates ?? cfg.Extensions.Ap2Mandates
            }
        };
    }

    private static T? ConvertRequest<T>(object? request) where T : class
    {
        if (request == null)
        {
            return null;
        }

        if (request is T typed)
        {
            return typed;
        }

        if (request is JsonElement element)
        {
            return element.Deserialize<T>(RequestDeserializeOptions);
        }

        if (request is string json)
        {
            return JsonSerializer.Deserialize<T>(json, RequestDeserializeOptions);
        }

        var serialized = JsonSerializer.Serialize(request, UcpJsonOptions);
        return JsonSerializer.Deserialize<T>(serialized, RequestDeserializeOptions);
    }

    private static string? SerializeOptional(object? value)
        => value == null ? null : JsonSerializer.Serialize(value, UcpJsonOptions);

    private static JsonNode? DeserializeOptionalNode(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json);
        }
        catch
        {
            return null;
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    #endregion
}
