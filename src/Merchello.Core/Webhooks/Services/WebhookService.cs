using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Security;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Webhooks.Dtos;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// Service for managing webhook subscriptions and deliveries.
/// </summary>
public class WebhookService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IWebhookTopicRegistry topicRegistry,
    IWebhookDispatcher dispatcher,
    IOptions<WebhookSettings> options,
    ILogger<WebhookService> logger,
    IProviderSettingsProtector? providerSettingsProtector = null,
    IStoreContext? storeContext = null,
    AuditTrailEntryFactory? auditTrailEntryFactory = null,
    IServiceScopeFactory? serviceScopeFactory = null) : IWebhookService
{
    private readonly WebhookSettings _settings = options.Value;
    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();
    private static readonly JsonSerializerOptions WebhookJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };
    public const string MaskedHeaderValuePlaceholder = "********";
    private const int MinTimeoutSeconds = 1;
    private const int MaxTimeoutSeconds = 300;
    private const int InlineDeliveryTimeoutSeconds = 5;
    private const int MaxInlineConcurrency = 5;
    private const int SendingRecoveryGraceSeconds = 60;
    private const int MaxRetryAfterSeconds = 14_400;
    private const int MaxPageSize = 200;
    private const int MaxNameLength = 200;
    private const int MaxTargetUrlLength = 2_000;
    private const int MaxAuthHeaderNameLength = 100;
    private const int MaxProtectedAuthHeaderValueLength = 1_000;
    private const int MaxFilterExpressionLength = 2_000;
    private const int MaxProtectedHeadersJsonLength = 4_000;
    private const int MaxResponseBodyLength = 10_000;
    private const int MaxResponseHeadersLength = 4_000;
    private const int MaxErrorMessageLength = 2_000;

    #region Subscriptions

    public async Task<CrudResult<WebhookSubscription>> CreateSubscriptionAsync(
        CreateWebhookSubscriptionParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<WebhookSubscription>();

        var name = parameters.Name?.Trim() ?? string.Empty;
        var topic = parameters.Topic?.Trim() ?? string.Empty;
        var targetUrl = parameters.TargetUrl?.Trim() ?? string.Empty;

        // Validate required fields & column lengths
        if (string.IsNullOrWhiteSpace(name))
        {
            return AddError(result, "Name is required.");
        }

        if (name.Length > MaxNameLength)
        {
            return AddError(result, $"Name must be {MaxNameLength} characters or fewer.");
        }

        if (string.IsNullOrWhiteSpace(topic))
        {
            return AddError(result, "Topic is required.");
        }

        if (string.IsNullOrWhiteSpace(targetUrl))
        {
            return AddError(result, "Target URL is required.");
        }

        if (targetUrl.Length > MaxTargetUrlLength)
        {
            return AddError(result, $"Target URL must be {MaxTargetUrlLength} characters or fewer.");
        }

        if (!TryValidateWebhookUrl(targetUrl, out var urlError))
        {
            return AddError(result, $"Target URL is not allowed: {urlError}");
        }

        var normalizedFilterExpression = string.IsNullOrWhiteSpace(parameters.FilterExpression)
            ? null
            : parameters.FilterExpression.Trim();
        if (normalizedFilterExpression is { Length: > MaxFilterExpressionLength })
        {
            return AddError(result, $"Filter expression must be {MaxFilterExpressionLength} characters or fewer.");
        }

        if (!WebhookFilterExpressionEvaluator.TryParse(normalizedFilterExpression, out _, out var filterError))
        {
            return AddError(result, filterError ?? "Invalid filter expression.");
        }

        if (!Enum.IsDefined(parameters.AuthType))
        {
            return AddError(result, $"Invalid authentication type: {parameters.AuthType}.");
        }

        // Validate topic exists
        var topics = await GetAvailableTopicsAsync(ct);
        if (!topics.Any(t => t.Key == topic))
        {
            return AddError(result, $"Invalid topic: {topic}");
        }

        // Validate authentication configuration
        if (!TryValidateAuthConfiguration(
                parameters.AuthType,
                parameters.AuthHeaderName,
                parameters.AuthHeaderValue,
                existingAuthHeaderValue: null,
                isAuthTypeChanged: true,
                out var normalizedAuthHeaderName,
                out var plaintextAuthHeaderValue,
                out var authError))
        {
            return AddError(result, authError);
        }

        // Validate and normalize custom headers
        if (!TryValidateAndNormalizeHeaders(parameters.Headers, out var plaintextHeaders, out var headersError))
        {
            return AddError(result, headersError);
        }

        var protectedAuthHeaderValue = ProtectString(plaintextAuthHeaderValue);
        if (protectedAuthHeaderValue is { Length: > MaxProtectedAuthHeaderValueLength })
        {
            return AddError(result, "Authentication credential exceeds the maximum supported length.");
        }

        var protectedHeaders = ProtectHeaders(plaintextHeaders);
        if (JsonSerializer.Serialize(protectedHeaders).Length > MaxProtectedHeadersJsonLength)
        {
            return AddError(result, "Custom headers exceed the maximum supported size.");
        }

        Guid? targetStoreId;
        if (parameters.StoreId.HasValue)
        {
            if (parameters.StoreId.Value == Guid.Empty)
            {
                return AddError(result, "Target StoreId must be a non-empty store identifier.");
            }

            if (storeContext != null && !parameters.StoreId.MatchesStoreScope(storeContext))
            {
                return AddError(result, "Target StoreId is outside the active store scope.");
            }

            targetStoreId = parameters.StoreId.Value;
        }
        else if (storeContext?.IsAllStoresScope == true)
        {
            return AddError(result, "Cannot create a webhook subscription in All Stores scope without selecting a specific target store.");
        }
        else
        {
            targetStoreId = storeContext?.GetStampStoreId();
        }

        var plaintextSecret = GenerateSecret();

        var subscription = new WebhookSubscription
        {
            Id = GuidExtensions.NewSequentialGuid,
            Name = name,
            Topic = topic,
            TargetUrl = targetUrl,
            Secret = ProtectString(plaintextSecret) ?? plaintextSecret,
            AuthType = parameters.AuthType,
            AuthHeaderName = normalizedAuthHeaderName,
            AuthHeaderValue = protectedAuthHeaderValue,
            TimeoutSeconds = ClampTimeoutSeconds(
                parameters.TimeoutSeconds > 0
                    ? parameters.TimeoutSeconds
                    : _settings.DefaultTimeoutSeconds),
            FilterExpression = normalizedFilterExpression,
            Headers = protectedHeaders,
            IsActive = true,
            DateCreated = DateTime.UtcNow,
            DateUpdated = DateTime.UtcNow,
            StoreId = targetStoreId
        };

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            db.WebhookSubscriptions.Add(subscription);
            if (auditTrailEntryFactory != null)
            {
                db.AuditTrailEntries.Add(auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                {
                    StoreId = subscription.StoreId,
                    EntityType = "WebhookSubscription",
                    EntityId = subscription.Id,
                    EntityReference = subscription.Name,
                    Action = AuditAction.Created,
                    ActionDescription = $"Created webhook subscription '{subscription.Name}' for topic '{subscription.Topic}'.",
                    Source = "Backoffice",
                    ExtendedData = new Dictionary<string, object>
                    {
                        ["topic"] = subscription.Topic,
                        ["targetUrl"] = subscription.TargetUrl,
                        ["authType"] = subscription.AuthType.ToString()
                    }
                }));
            }

            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        logger.LogInformation("Created webhook subscription {SubscriptionId} for topic {Topic}", subscription.Id, subscription.Topic);

        result.ResultObject = CloneUnprotected(subscription, plaintextSecret, plaintextAuthHeaderValue, plaintextHeaders);
        return result;
    }

    public async Task<CrudResult<WebhookSubscription>> UpdateSubscriptionAsync(
        UpdateWebhookSubscriptionParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<WebhookSubscription>();

        WebhookSubscription? updatedSubscription = null;
        string? errorMessage = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var subscription = await db.WebhookSubscriptions
                    .ApplyStoreScope(storeContext, s => s.StoreId)
                    .FirstOrDefaultAsync(s => s.Id == parameters.Id, ct);
                if (subscription == null)
                {
                    errorMessage = "Subscription not found.";
                    return false;
                }

                if (parameters.Name != null)
                {
                    var trimmedName = parameters.Name.Trim();
                    if (string.IsNullOrWhiteSpace(trimmedName))
                    {
                        errorMessage = "Name cannot be empty.";
                        return false;
                    }

                    if (trimmedName.Length > MaxNameLength)
                    {
                        errorMessage = $"Name must be {MaxNameLength} characters or fewer.";
                        return false;
                    }

                    subscription.Name = trimmedName;
                }

                var originalTargetUrl = subscription.TargetUrl;
                if (parameters.TargetUrl != null)
                {
                    var trimmedUrl = parameters.TargetUrl.Trim();
                    if (string.IsNullOrWhiteSpace(trimmedUrl))
                    {
                        errorMessage = "Target URL cannot be empty.";
                        return false;
                    }

                    if (trimmedUrl.Length > MaxTargetUrlLength)
                    {
                        errorMessage = $"Target URL must be {MaxTargetUrlLength} characters or fewer.";
                        return false;
                    }

                    if (!TryValidateWebhookUrl(trimmedUrl, out var urlError))
                    {
                        errorMessage = $"Target URL is not allowed: {urlError}";
                        return false;
                    }

                    subscription.TargetUrl = trimmedUrl;
                }

                var isTargetUrlChanged = !IsSameTargetUrl(originalTargetUrl, subscription.TargetUrl);

                string? normalizedFilterExpression = null;
                var hasFilterExpressionUpdate = parameters.FilterExpression != null;
                if (hasFilterExpressionUpdate)
                {
                    normalizedFilterExpression = string.IsNullOrWhiteSpace(parameters.FilterExpression)
                        ? null
                        : parameters.FilterExpression!.Trim();
                    if (normalizedFilterExpression is { Length: > MaxFilterExpressionLength })
                    {
                        errorMessage = $"Filter expression must be {MaxFilterExpressionLength} characters or fewer.";
                        return false;
                    }

                    if (!WebhookFilterExpressionEvaluator.TryParse(normalizedFilterExpression, out _, out var filterError))
                    {
                        errorMessage = filterError ?? "Invalid filter expression.";
                        return false;
                    }
                }

                if (parameters.AuthType.HasValue && !Enum.IsDefined(parameters.AuthType.Value))
                {
                    errorMessage = $"Invalid authentication type: {parameters.AuthType.Value}.";
                    return false;
                }

                var originalAuthType = subscription.AuthType;
                var effectiveAuthType = parameters.AuthType ?? originalAuthType;
                var isAuthTypeChanged = effectiveAuthType != originalAuthType;
                var existingPlaintextAuthValue = UnprotectString(subscription.AuthHeaderValue);
                var candidateAuthHeaderName = parameters.AuthHeaderName ?? subscription.AuthHeaderName;

                if (!TryValidateAuthConfiguration(
                        effectiveAuthType,
                        candidateAuthHeaderName,
                        parameters.AuthHeaderValue,
                        existingPlaintextAuthValue,
                        isAuthTypeChanged || isTargetUrlChanged,
                        out var normalizedAuthHeaderName,
                        out var effectiveAuthHeaderValue,
                        out var authError))
                {
                    errorMessage = isTargetUrlChanged && !isAuthTypeChanged
                        ? "Authentication credential must be re-entered when changing the webhook target URL."
                        : authError;
                    return false;
                }

                var protectedAuthHeaderValue = ProtectString(effectiveAuthHeaderValue);
                if (protectedAuthHeaderValue is { Length: > MaxProtectedAuthHeaderValueLength })
                {
                    errorMessage = "Authentication credential exceeds the maximum supported length.";
                    return false;
                }

                Dictionary<string, string>? protectedHeadersToSave = null;
                if (parameters.Headers != null)
                {
                    var existingPlaintextHeaders = isTargetUrlChanged
                        ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        : UnprotectHeaders(subscription.Headers);
                    var resolvedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (headerKey, headerValue) in parameters.Headers)
                    {
                        if (string.Equals(headerValue, MaskedHeaderValuePlaceholder, StringComparison.Ordinal))
                        {
                            if (isTargetUrlChanged)
                            {
                                errorMessage = "Custom header values must be re-entered when changing the webhook target URL.";
                                return false;
                            }

                            if (existingPlaintextHeaders.TryGetValue(headerKey, out var preservedValue))
                            {
                                resolvedHeaders[headerKey] = preservedValue;
                                continue;
                            }
                        }

                        resolvedHeaders[headerKey] = headerValue;
                    }

                    if (!TryValidateAndNormalizeHeaders(resolvedHeaders, out var normalizedHeaders, out var headersError))
                    {
                        errorMessage = headersError;
                        return false;
                    }

                    protectedHeadersToSave = ProtectHeaders(normalizedHeaders);
                    if (JsonSerializer.Serialize(protectedHeadersToSave).Length > MaxProtectedHeadersJsonLength)
                    {
                        errorMessage = "Custom headers exceed the maximum supported size.";
                        return false;
                    }
                }
                else if (isTargetUrlChanged && subscription.Headers.Count > 0)
                {
                    // Never carry over existing secret custom headers onto a different destination origin
                    protectedHeadersToSave = new Dictionary<string, string>();
                }

                if (parameters.IsActive.HasValue)
                {
                    subscription.IsActive = parameters.IsActive.Value;
                    if (parameters.IsActive.Value)
                    {
                        // Manual re-enable clears circuit breaker state so deliveries resume cleanly
                        subscription.ConsecutiveFailures = 0;
                        subscription.AutoDisabledAtUtc = null;
                        subscription.AutoDisabledReason = null;
                    }
                }
                subscription.AuthType = effectiveAuthType;
                subscription.AuthHeaderName = normalizedAuthHeaderName;
                subscription.AuthHeaderValue = protectedAuthHeaderValue;

                if (parameters.TimeoutSeconds.HasValue)
                {
                    subscription.TimeoutSeconds = ClampTimeoutSeconds(parameters.TimeoutSeconds.Value);
                }

                if (hasFilterExpressionUpdate) subscription.FilterExpression = normalizedFilterExpression;
                if (protectedHeadersToSave != null) subscription.Headers = protectedHeadersToSave;

                if (!string.IsNullOrEmpty(subscription.Secret) && !_settingsProtector.IsProtected(subscription.Secret))
                {
                    subscription.Secret = ProtectString(subscription.Secret) ?? subscription.Secret;
                }

                subscription.DateUpdated = DateTime.UtcNow;

                if (auditTrailEntryFactory != null)
                {
                    db.AuditTrailEntries.Add(auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                    {
                        StoreId = subscription.StoreId,
                        EntityType = "WebhookSubscription",
                        EntityId = subscription.Id,
                        EntityReference = subscription.Name,
                        Action = AuditAction.Updated,
                        ActionDescription = $"Updated webhook subscription '{subscription.Name}' (active: {subscription.IsActive}).",
                        Source = "Backoffice",
                        ExtendedData = new Dictionary<string, object>
                        {
                            ["topic"] = subscription.Topic,
                            ["targetUrl"] = subscription.TargetUrl,
                            ["isActive"] = subscription.IsActive
                        }
                    }));
                }

                await db.SaveChangesAsync(ct);
                updatedSubscription = subscription;
                return true;
            });
            scope.Complete();
        }

        if (errorMessage != null || updatedSubscription == null)
        {
            return AddError(result, errorMessage ?? "Subscription not found.");
        }

        logger.LogInformation("Updated webhook subscription {SubscriptionId}", updatedSubscription.Id);

        result.ResultObject = UnprotectSubscription(updatedSubscription);
        return result;
    }

    public async Task<bool> DeleteSubscriptionAsync(Guid subscriptionId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var subscription = await db.WebhookSubscriptions
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
            if (subscription == null) return false;

            var now = DateTime.UtcNow;
            await db.OutboundDeliveries
                .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook &&
                            d.ConfigurationId == subscriptionId &&
                            (d.Status == OutboundDeliveryStatus.Pending ||
                             d.Status == OutboundDeliveryStatus.Retrying))
                .ExecuteUpdateAsync(setters => setters
                        .SetProperty(d => d.Status, OutboundDeliveryStatus.Abandoned)
                        .SetProperty(d => d.DateCompleted, _ => (DateTime?)now)
                        .SetProperty(d => d.NextRetryUtc, _ => (DateTime?)null)
                        .SetProperty(d => d.ErrorMessage, _ => "Subscription deleted"),
                    ct);

            if (auditTrailEntryFactory != null)
            {
                db.AuditTrailEntries.Add(auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                {
                    StoreId = subscription.StoreId,
                    EntityType = "WebhookSubscription",
                    EntityId = subscription.Id,
                    EntityReference = subscription.Name,
                    Action = AuditAction.Deleted,
                    ActionDescription = $"Deleted webhook subscription '{subscription.Name}' (topic '{subscription.Topic}').",
                    Source = "Backoffice"
                }));
            }

            db.WebhookSubscriptions.Remove(subscription);
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        if (deleted)
        {
            logger.LogInformation("Deleted webhook subscription {SubscriptionId}", subscriptionId);
        }

        return deleted;
    }

    public async Task<WebhookSubscription?> GetSubscriptionAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var subscription = await scope.ExecuteWithContextAsync(async db =>
            await db.WebhookSubscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(s => s.Id == id, ct));
        scope.Complete();
        return subscription != null ? UnprotectSubscription(subscription) : null;
    }

    public async Task<PaginatedList<WebhookSubscription>> QuerySubscriptionsAsync(
        WebhookSubscriptionQueryParameters parameters,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.WebhookSubscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId);

            if (!string.IsNullOrWhiteSpace(parameters.Topic))
                query = query.Where(s => s.Topic == parameters.Topic);

            if (parameters.IsActive.HasValue)
                query = query.Where(s => s.IsActive == parameters.IsActive.Value);

            if (!string.IsNullOrWhiteSpace(parameters.SearchTerm))
            {
                var term = parameters.SearchTerm.ToLower();
                query = query.Where(s => s.Name.ToLower().Contains(term) || s.TargetUrl.ToLower().Contains(term));
            }

            var totalCount = await query.CountAsync(ct);

            query = parameters.SortBy?.ToLower() switch
            {
                "name" => parameters.SortDirection?.ToLower() == "desc"
                    ? query.OrderByDescending(s => s.Name)
                    : query.OrderBy(s => s.Name),
                "topic" => parameters.SortDirection?.ToLower() == "desc"
                    ? query.OrderByDescending(s => s.Topic)
                    : query.OrderBy(s => s.Topic),
                _ => query.OrderByDescending(s => s.DateCreated)
            };

            var page = Math.Max(1, parameters.Page);
            var pageSize = Math.Clamp(parameters.PageSize, 1, MaxPageSize);

            var items = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            var unprotectedItems = items.Select(UnprotectSubscription).ToList();
            return new PaginatedList<WebhookSubscription>(unprotectedItems, totalCount, page, pageSize);
        });
        scope.Complete();
        return result;
    }

    public async Task<IEnumerable<WebhookSubscription>> GetSubscriptionsForTopicAsync(
        string topic,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var subscriptions = await scope.ExecuteWithContextAsync(async db =>
            await db.WebhookSubscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Where(s => s.Topic == topic && s.IsActive)
                .ToListAsync(ct));
        scope.Complete();
        return subscriptions.Select(UnprotectSubscription).ToList();
    }

    #endregion

    #region Topics

    public Task<IEnumerable<WebhookTopic>> GetAvailableTopicsAsync(CancellationToken ct = default)
    {
        return Task.FromResult(topicRegistry.GetAllTopics());
    }

    public Task<IEnumerable<WebhookTopicCategoryDto>> GetTopicsByCategoryAsync(CancellationToken ct = default)
    {
        var topics = topicRegistry.GetAllTopics();
        var categories = topics
            .GroupBy(t => t.Category)
            .Select(g => new WebhookTopicCategoryDto
            {
                Name = g.Key,
                Topics = g.Select(t => new WebhookTopicDto
                {
                    Key = t.Key,
                    DisplayName = t.DisplayName,
                    Description = t.Description,
                    Category = t.Category,
                    SamplePayload = t.SamplePayload
                }).ToList()
            })
            .OrderBy(c => c.Name);

        return Task.FromResult<IEnumerable<WebhookTopicCategoryDto>>(categories);
    }

    #endregion

    #region Delivery

    public async Task<Guid> QueueDeliveryAsync(
        string topic,
        object payload,
        Guid? entityId = null,
        string? entityType = null,
        CancellationToken ct = default)
    {
        var subscriptions = (await GetSubscriptionsForTopicAsync(topic, ct)).ToList();
        if (subscriptions.Count == 0)
        {
            return Guid.Empty;
        }

        var maxPayloadBytes = Math.Max(1, _settings.MaxPayloadSizeBytes);
        var queuedDeliveries = new List<(OutboundDelivery Delivery, WebhookSubscription Subscription, bool IsRejected)>(subscriptions.Count);

        // Build all delivery rows first (evaluating FilterExpression per subscription before persisting)
        foreach (var subscription in subscriptions)
        {
            var envelope = new
            {
                id = GuidExtensions.NewSequentialGuid,
                topic,
                timestamp = DateTime.UtcNow,
                api_version = subscription.ApiVersion ?? "2024-01",
                data = payload
            };

            var requestBody = JsonSerializer.Serialize(envelope, WebhookJsonOptions);

            if (!string.IsNullOrWhiteSpace(subscription.FilterExpression))
            {
                var matches = WebhookFilterExpressionEvaluator.Evaluate(
                    subscription.FilterExpression,
                    requestBody,
                    out var parseError);

                if (parseError != null)
                {
                    // A stored filter that no longer parses (e.g. legacy free text) must never drop events silently:
                    // record a failed delivery so it shows in the delivery log and on the subscription's failure count.
                    queuedDeliveries.Add((
                        CreateRejectedWebhookDelivery(
                            subscription.Id,
                            topic,
                            subscription.TargetUrl,
                            requestBody,
                            $"Not delivered: the subscription's filter expression could not be parsed ({parseError}). Fix or clear the filter expression.",
                            entityId,
                            entityType,
                            subscription.StoreId ?? storeContext?.GetStampStoreId()),
                        subscription,
                        true));
                    continue;
                }

                if (!matches)
                {
                    continue;
                }
            }

            var payloadSizeBytes = Encoding.UTF8.GetByteCount(requestBody);
            var isPayloadTooLarge = payloadSizeBytes > maxPayloadBytes;

            var delivery = isPayloadTooLarge
                ? CreateRejectedWebhookDelivery(
                    subscription.Id,
                    topic,
                    subscription.TargetUrl,
                    requestBody,
                    $"Payload exceeds max size: {payloadSizeBytes} bytes > {maxPayloadBytes} bytes",
                    entityId,
                    entityType,
                    subscription.StoreId ?? storeContext?.GetStampStoreId())
                : CreatePendingWebhookDelivery(
                    subscription.Id,
                    topic,
                    subscription.TargetUrl,
                    requestBody,
                    entityId,
                    entityType,
                    subscription.StoreId ?? storeContext?.GetStampStoreId());

            queuedDeliveries.Add((delivery, subscription, isPayloadTooLarge));
        }

        if (queuedDeliveries.Count == 0)
        {
            return Guid.Empty;
        }

        // Persist ALL deliveries before attempting any outbound HTTP calls so slow/failing subscribers
        // or caller cancellation can never prevent other subscribers from receiving their queued rows.
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var subscriptionIds = queuedDeliveries.Select(x => x.Subscription.Id).Distinct().ToList();
                var dbSubscriptions = await db.WebhookSubscriptions
                    .Where(s => subscriptionIds.Contains(s.Id))
                    .ToDictionaryAsync(s => s.Id, ct);

                var now = DateTime.UtcNow;
                foreach (var (delivery, subscription, isRejected) in queuedDeliveries)
                {
                    db.OutboundDeliveries.Add(delivery);

                    if (dbSubscriptions.TryGetValue(subscription.Id, out var sub))
                    {
                        sub.LastTriggeredUtc = now;
                        sub.DateUpdated = now;
                        if (isRejected)
                        {
                            sub.FailureCount++;
                            sub.LastFailureUtc = now;
                            sub.LastErrorMessage = Truncate(delivery.ErrorMessage, MaxErrorMessageLength);
                        }
                    }
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        foreach (var (delivery, subscription, isRejected) in queuedDeliveries)
        {
            if (isRejected)
            {
                logger.LogWarning(
                    "Webhook delivery {DeliveryId} rejected for subscription {SubscriptionId}: {Error}",
                    delivery.Id,
                    subscription.Id,
                    delivery.ErrorMessage);
            }
        }

        // Attempt quick bounded immediate delivery with a shared inline budget so multiple slow
        // subscribers cannot stack latency onto the triggering HTTP request.
        var readyDeliveries = queuedDeliveries.Where(x => !x.IsRejected).ToList();
        if (readyDeliveries.Count > 0)
        {
            using var inlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            inlineCts.CancelAfter(TimeSpan.FromSeconds(InlineDeliveryTimeoutSeconds));

            if (readyDeliveries.Count == 1)
            {
                await TryDeliverInlineAsync(readyDeliveries[0].Delivery.Id, inlineCts.Token, ct);
            }
            else
            {
                // Capture the active store context BEFORE SuppressFlow(), since SuppressFlow() strips
                // AsyncLocal (both StoreContext.AmbientScope and IHttpContextAccessor.HttpContext).
                var hasStoreContext = storeContext != null;
                var capturedStoreId = storeContext?.CurrentStoreId ?? Guid.Empty;
                var capturedStoreKey = storeContext?.CurrentStoreKey;
                var capturedIsDefaultStore = storeContext?.IsDefaultStore ?? true;
                var capturedIsMultiStoreActive = storeContext?.IsMultiStoreActive ?? false;
                var capturedIsAllStoresScope = storeContext?.IsAllStoresScope ?? false;
                var capturedFilter = storeContext?.GetScopeFilter();
                var capturedAllowedStoreIds = capturedFilter?.AllowedStoreIds;
                var capturedAllowedIncludesDefault = capturedFilter?.AllowedIncludesDefault ?? false;

                using var semaphore = new SemaphoreSlim(MaxInlineConcurrency);
                List<Task> tasks;
                using (ExecutionContext.SuppressFlow())
                {
                    tasks = readyDeliveries.Select(item => Task.Run(async () =>
                    {
                        var acquired = false;
                        try
                        {
                            if (serviceScopeFactory != null)
                            {
                                using var workerDiScope = serviceScopeFactory.CreateScope();
                                var workerStoreContext = workerDiScope.ServiceProvider.GetService<IStoreContext>();
                                var workerWebhookService = workerDiScope.ServiceProvider.GetService<IWebhookService>() as WebhookService;
                                using var workerStoreScope = hasStoreContext && workerStoreContext != null
                                    ? (capturedIsAllStoresScope
                                        ? workerStoreContext.BeginAllStoresScope()
                                        : workerStoreContext.BeginScope(
                                            capturedStoreId,
                                            capturedStoreKey,
                                            capturedIsDefaultStore,
                                            capturedIsMultiStoreActive))
                                    : null;

                                if (capturedIsAllStoresScope &&
                                    workerStoreContext != null &&
                                    capturedAllowedStoreIds != null)
                                {
                                    workerStoreContext.SetAllowedStores(capturedAllowedStoreIds, capturedAllowedIncludesDefault);
                                }

                                await semaphore.WaitAsync(inlineCts.Token);
                                acquired = true;
                                await (workerWebhookService ?? this).TryDeliverInlineAsync(item.Delivery.Id, inlineCts.Token, ct);
                                return;
                            }

                            using var fallbackStoreScope = hasStoreContext
                                ? (capturedIsAllStoresScope
                                    ? storeContext!.BeginAllStoresScope()
                                    : storeContext!.BeginScope(
                                        capturedStoreId,
                                        capturedStoreKey,
                                        capturedIsDefaultStore,
                                        capturedIsMultiStoreActive))
                                : null;

                            if (capturedIsAllStoresScope &&
                                storeContext != null &&
                                capturedAllowedStoreIds != null)
                            {
                                storeContext.SetAllowedStores(capturedAllowedStoreIds, capturedAllowedIncludesDefault);
                            }

                            await semaphore.WaitAsync(inlineCts.Token);
                            acquired = true;
                            await TryDeliverInlineAsync(item.Delivery.Id, inlineCts.Token, ct);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            logger.LogWarning(
                                "Immediate webhook delivery {DeliveryId} exceeded {TimeoutSeconds}s inline budget; left queued for background job",
                                item.Delivery.Id,
                                InlineDeliveryTimeoutSeconds);
                        }
                        finally
                        {
                            if (acquired)
                            {
                                semaphore.Release();
                            }
                        }
                    })).ToList();
                }

                await Task.WhenAll(tasks);
            }
        }

        return queuedDeliveries[0].Delivery.Id;
    }

    private async Task TryDeliverInlineAsync(Guid deliveryId, CancellationToken inlineToken, CancellationToken callerToken)
    {
        try
        {
            await DeliverInternalAsync(
                deliveryId,
                allowExceedMaxRetries: false,
                isInlineAttempt: true,
                inlineToken);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Immediate webhook delivery {DeliveryId} exceeded {TimeoutSeconds}s inline budget; queued for background delivery",
                deliveryId,
                InlineDeliveryTimeoutSeconds);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Immediate webhook delivery failed for {DeliveryId}, will be retried by background job", deliveryId);
        }
    }

    public Task<OutboundDeliveryResult> DeliverAsync(Guid deliveryId, CancellationToken ct = default)
        => DeliverInternalAsync(deliveryId, allowExceedMaxRetries: false, isInlineAttempt: false, ct);

    private async Task<OutboundDeliveryResult> DeliverInternalAsync(
        Guid deliveryId,
        bool allowExceedMaxRetries,
        bool isInlineAttempt,
        CancellationToken ct)
    {
        var delivery = await TryMarkDeliveryAsSendingAsync(deliveryId, allowExceedMaxRetries, ct);
        if (delivery == null)
        {
            return new OutboundDeliveryResult
            {
                Success = false,
                ErrorMessage = "Delivery not found or not ready for processing",
                DeliveryId = deliveryId
            };
        }

        var subscription = await GetSubscriptionAsync(delivery.ConfigurationId, ct);
        if (subscription == null)
        {
            var missingSubscriptionResult = await MarkDeliveryAbandonedAsync(
                delivery.Id,
                "Subscription not found",
                ct);
            missingSubscriptionResult.DeliveryId = deliveryId;
            return missingSubscriptionResult;
        }

        var isTestPingDelivery = string.Equals(
            delivery.Topic,
            Constants.WebhookTopics.TestPing,
            StringComparison.Ordinal);
        if (!subscription.IsActive && !isTestPingDelivery && !allowExceedMaxRetries)
        {
            var inactiveResult = await MarkDeliveryAbandonedAsync(
                delivery.Id,
                "Subscription is inactive",
                ct);
            inactiveResult.DeliveryId = deliveryId;
            return inactiveResult;
        }

        OutboundDeliveryResult result;
        try
        {
            result = await dispatcher.SendAsync(delivery, subscription, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled error dispatching webhook delivery {DeliveryId}", deliveryId);
            result = new OutboundDeliveryResult
            {
                Success = false,
                ErrorMessage = ex.Message
            };
        }

        // If an inline delivery was canceled by our short inline budget before the subscription's own
        // timeout elapsed, requeue cleanly to Pending without burning an attempt or incrementing FailureCount
        // so OutboundDeliveryJob can execute it with the subscription's full configured timeout.
        if (isInlineAttempt &&
            ct.IsCancellationRequested &&
            !result.Success &&
            result.StatusCode == null &&
            subscription.TimeoutSeconds > InlineDeliveryTimeoutSeconds)
        {
            await RequeueAfterInlineTimeoutAsync(delivery.Id, CancellationToken.None);
            logger.LogWarning(
                "Inline webhook delivery {DeliveryId} exceeded {InlineBudget}s budget (subscription timeout is {SubscriptionTimeout}s); requeued as Pending for background job",
                deliveryId,
                InlineDeliveryTimeoutSeconds,
                subscription.TimeoutSeconds);
            result.DeliveryId = deliveryId;
            return result;
        }

        // Persist delivery result using CancellationToken.None if cancellation occurred during dispatch,
        // so the row never remains stranded in Sending state.
        var persistCt = ct.IsCancellationRequested ? CancellationToken.None : ct;
        await PersistDeliveryResultAsync(delivery, subscription, result, persistCt);
        result.DeliveryId = deliveryId;
        return result;
    }

    public async Task<OutboundDelivery?> GetDeliveryAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var delivery = await scope.ExecuteWithContextAsync(async db =>
            await db.OutboundDeliveries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .FirstOrDefaultAsync(d => d.Id == id && d.DeliveryType == OutboundDeliveryType.Webhook, ct));
        scope.Complete();
        return delivery;
    }

    public async Task<PaginatedList<OutboundDelivery>> QueryDeliveriesAsync(
        OutboundDeliveryQueryParameters parameters,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.OutboundDeliveries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId);

            if (parameters.ConfigurationId.HasValue)
                query = query.Where(d => d.ConfigurationId == parameters.ConfigurationId.Value);

            if (!string.IsNullOrWhiteSpace(parameters.Topic))
                query = query.Where(d => d.Topic == parameters.Topic);

            if (parameters.Statuses is { Count: > 0 })
            {
                var statuses = parameters.Statuses.Distinct().ToArray();
                query = query.Where(d => statuses.Contains(d.Status));
            }
            else if (parameters.Status.HasValue)
            {
                query = query.Where(d => d.Status == parameters.Status.Value);
            }

            if (parameters.EntityId.HasValue)
                query = query.Where(d => d.EntityId == parameters.EntityId.Value);

            if (parameters.DeliveryType.HasValue)
                query = query.Where(d => d.DeliveryType == parameters.DeliveryType.Value);

            if (parameters.FromDate.HasValue)
                query = query.Where(d => d.DateCreated >= parameters.FromDate.Value);

            if (parameters.ToDate.HasValue)
                query = query.Where(d => d.DateCreated <= parameters.ToDate.Value);

            var totalCount = await query.CountAsync(ct);

            query = parameters.SortBy?.ToLower() switch
            {
                "status" => parameters.SortDirection?.ToLower() == "desc"
                    ? query.OrderByDescending(d => d.Status)
                    : query.OrderBy(d => d.Status),
                "topic" => parameters.SortDirection?.ToLower() == "desc"
                    ? query.OrderByDescending(d => d.Topic)
                    : query.OrderBy(d => d.Topic),
                _ => query.OrderByDescending(d => d.DateCreated)
            };

            var page = Math.Max(1, parameters.Page);
            var pageSize = Math.Clamp(parameters.PageSize, 1, MaxPageSize);

            var items = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            return new PaginatedList<OutboundDelivery>(items, totalCount, page, pageSize);
        });
        scope.Complete();
        return result;
    }

    public async Task<IEnumerable<OutboundDelivery>> GetRecentDeliveriesAsync(
        Guid subscriptionId,
        int count = 10,
        CancellationToken ct = default)
    {
        var clampedCount = Math.Clamp(count, 1, MaxPageSize);
        using var scope = efCoreScopeProvider.CreateScope();
        var deliveries = await scope.ExecuteWithContextAsync(async db =>
            await db.OutboundDeliveries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .Where(d => d.ConfigurationId == subscriptionId && d.DeliveryType == OutboundDeliveryType.Webhook)
                .OrderByDescending(d => d.DateCreated)
                .Take(clampedCount)
                .ToListAsync(ct));
        scope.Complete();
        return deliveries;
    }

    #endregion

    #region Testing

    public async Task<OutboundDeliveryResult> SendTestAsync(Guid subscriptionId, CancellationToken ct = default)
    {
        var subscription = await GetSubscriptionAsync(subscriptionId, ct);
        if (subscription == null)
        {
            return new OutboundDeliveryResult
            {
                Success = false,
                ErrorMessage = "Subscription not found"
            };
        }

        var testPayload = new
        {
            id = GuidExtensions.NewSequentialGuid,
            topic = Constants.WebhookTopics.TestPing,
            timestamp = DateTime.UtcNow,
            api_version = subscription.ApiVersion ?? "2024-01",
            data = new
            {
                message = "This is a test webhook from Merchello",
                subscriptionId = subscription.Id,
                subscriptionName = subscription.Name
            }
        };

        var delivery = CreatePendingWebhookDelivery(
            subscription.Id,
            Constants.WebhookTopics.TestPing,
            subscription.TargetUrl,
            JsonSerializer.Serialize(testPayload, WebhookJsonOptions),
            storeId: subscription.StoreId ?? storeContext?.GetStampStoreId());

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                db.OutboundDeliveries.Add(delivery);

                var sub = await db.WebhookSubscriptions.FirstOrDefaultAsync(s => s.Id == subscription.Id, ct);
                if (sub != null)
                {
                    var now = DateTime.UtcNow;
                    sub.LastTriggeredUtc = now;
                    sub.DateUpdated = now;
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }

        return await DeliverAsync(delivery.Id, ct);
    }

    public async Task<OutboundDeliveryResult> PingAsync(string url, CancellationToken ct = default)
    {
        var trimmedUrl = url?.Trim() ?? string.Empty;
        if (!TryValidateWebhookUrl(trimmedUrl, out var urlError))
        {
            return new OutboundDeliveryResult
            {
                Success = false,
                ErrorMessage = $"Invalid URL: {urlError}"
            };
        }

        return await dispatcher.PingAsync(trimmedUrl, ct);
    }

    #endregion

    #region Retry

    public async Task RetryDeliveryAsync(Guid deliveryId, CancellationToken ct = default)
    {
        int transitioned;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            transitioned = await scope.ExecuteWriteWithContextAsync(async db =>
                await db.OutboundDeliveries
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Where(d => d.Id == deliveryId &&
                                d.DeliveryType == OutboundDeliveryType.Webhook &&
                                d.Status != OutboundDeliveryStatus.Sending)
                    .ExecuteUpdateAsync(setters => setters
                            .SetProperty(d => d.Status, OutboundDeliveryStatus.Pending)
                            .SetProperty(d => d.NextRetryUtc, _ => (DateTime?)null)
                            .SetProperty(d => d.DateCompleted, _ => (DateTime?)null)
                            .SetProperty(d => d.ErrorMessage, _ => (string?)null),
                        ct));
            scope.Complete();
        }

        if (transitioned == 0)
        {
            logger.LogDebug("Skipping manual retry for webhook delivery {DeliveryId}: not found, not a webhook, or already sending", deliveryId);
            return;
        }

        await DeliverInternalAsync(deliveryId, allowExceedMaxRetries: true, isInlineAttempt: false, ct);
    }

    public async Task ProcessPendingRetriesAsync(CancellationToken ct = default)
    {
        var utcNow = DateTime.UtcNow;
        var staleSendingCutoff = utcNow.AddSeconds(-(MaxTimeoutSeconds + SendingRecoveryGraceSeconds));
        var maxAttempts = Math.Max(1, _settings.MaxRetries);

        var (abandonedStaleSendingRows, recoveredStaleSendingRows, pendingDeliveries) =
            await Shared.Services.HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                var res = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    // Abandon stale Sending deliveries that have already reached/exceeded MaxRetries
                    var abandoned = await db.OutboundDeliveries
                        .ApplyStoreScope(storeContext, d => d.StoreId)
                        .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook &&
                                    d.Status == OutboundDeliveryStatus.Sending &&
                                    d.AttemptNumber >= maxAttempts &&
                                    (d.DateSent == null || d.DateSent <= staleSendingCutoff))
                        .ExecuteUpdateAsync(setters => setters
                                .SetProperty(d => d.Status, OutboundDeliveryStatus.Abandoned)
                                .SetProperty(d => d.DateCompleted, _ => (DateTime?)utcNow)
                                .SetProperty(d => d.NextRetryUtc, _ => (DateTime?)null)
                                .SetProperty(d => d.ErrorMessage, _ => "Delivery abandoned after timing out in Sending state at max retry limit."),
                            ct);

                    // Only requeue stale Sending deliveries that still have retry attempts remaining
                    var recovered = await db.OutboundDeliveries
                        .ApplyStoreScope(storeContext, d => d.StoreId)
                        .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook &&
                                    d.Status == OutboundDeliveryStatus.Sending &&
                                    d.AttemptNumber < maxAttempts &&
                                    (d.DateSent == null || d.DateSent <= staleSendingCutoff))
                        .ExecuteUpdateAsync(setters => setters
                                .SetProperty(d => d.Status, OutboundDeliveryStatus.Pending)
                                .SetProperty(d => d.NextRetryUtc, _ => (DateTime?)null),
                            ct);

                    var pending = await db.OutboundDeliveries
                        .ApplyStoreScope(storeContext, d => d.StoreId)
                        .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook &&
                                    d.AttemptNumber < maxAttempts &&
                                    (d.Status == OutboundDeliveryStatus.Pending ||
                                     (d.Status == OutboundDeliveryStatus.Retrying &&
                                      d.NextRetryUtc != null &&
                                      d.NextRetryUtc <= utcNow)))
                        .OrderBy(d => d.NextRetryUtc ?? d.DateCreated)
                        .Take(100)
                        .Select(d => d.Id)
                        .ToListAsync(ct);

                    return (abandoned, recovered, pending);
                });
                scope.Complete();
                return res;
            }, logger, "webhook pending retry discovery", ct);

        if (abandonedStaleSendingRows > 0)
        {
            logger.LogWarning(
                "Abandoned {Count} stale webhook deliveries stuck in Sending state at max retry limit ({MaxAttempts})",
                abandonedStaleSendingRows,
                maxAttempts);
        }

        if (recoveredStaleSendingRows > 0)
        {
            logger.LogWarning(
                "Recovered {Count} stale webhook deliveries stuck in Sending state (older than {StaleSeconds}s)",
                recoveredStaleSendingRows,
                MaxTimeoutSeconds + SendingRecoveryGraceSeconds);
        }

        foreach (var deliveryId in pendingDeliveries)
        {
            try
            {
                await DeliverAsync(deliveryId, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error retrying webhook delivery {DeliveryId}", deliveryId);
            }
        }
    }

    #endregion

    #region Statistics

    public async Task<WebhookStatsDto> GetStatsAsync(
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var stats = await scope.ExecuteWithContextAsync(async db =>
        {
            var subscriptionQuery = db.WebhookSubscriptions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId);
            var deliveryQuery = db.OutboundDeliveries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook);

            if (from.HasValue)
                deliveryQuery = deliveryQuery.Where(d => d.DateCreated >= from.Value);

            if (to.HasValue)
                deliveryQuery = deliveryQuery.Where(d => d.DateCreated <= to.Value);

            var totalSubscriptions = await subscriptionQuery.CountAsync(ct);
            var activeSubscriptions = await subscriptionQuery.CountAsync(s => s.IsActive, ct);

            var deliveryStats = await deliveryQuery
                .GroupBy(_ => 1)
                .Select(g => new
                {
                    Total = g.Count(),
                    Succeeded = g.Count(d => d.Status == OutboundDeliveryStatus.Succeeded),
                    Failed = g.Count(d => d.Status == OutboundDeliveryStatus.Failed),
                    Pending = g.Count(d => d.Status == OutboundDeliveryStatus.Pending ||
                                           d.Status == OutboundDeliveryStatus.Sending ||
                                           d.Status == OutboundDeliveryStatus.Retrying),
                    Abandoned = g.Count(d => d.Status == OutboundDeliveryStatus.Abandoned)
                })
                .SingleOrDefaultAsync(ct);

            var avgDuration = await deliveryQuery
                .Where(d => d.DateSent != null)
                .AverageAsync(d => (double?)d.DurationMs, ct) ?? 0;

            var lastDelivery = await deliveryQuery
                .OrderByDescending(d => d.DateCreated)
                .Select(d => d.DateCreated)
                .FirstOrDefaultAsync(ct);

            return new WebhookStatsDto
            {
                TotalSubscriptions = totalSubscriptions,
                ActiveSubscriptions = activeSubscriptions,
                TotalDeliveries = deliveryStats?.Total ?? 0,
                SuccessfulDeliveries = deliveryStats?.Succeeded ?? 0,
                FailedDeliveries = deliveryStats?.Failed ?? 0,
                PendingDeliveries = deliveryStats?.Pending ?? 0,
                AbandonedDeliveries = deliveryStats?.Abandoned ?? 0,
                SuccessRate = deliveryStats?.Total > 0
                    ? Math.Round((double)deliveryStats.Succeeded / deliveryStats.Total * 100, 2)
                    : 0,
                AverageResponseTimeMs = Math.Round(avgDuration, 2),
                LastDeliveryUtc = lastDelivery == default ? null : lastDelivery
            };
        });
        scope.Complete();
        return stats;
    }

    #endregion

    #region Utilities

    private static CrudResult<WebhookSubscription> AddError(CrudResult<WebhookSubscription> result, string message)
    {
        result.Messages.Add(new ResultMessage
        {
            ResultMessageType = ResultMessageType.Error,
            Message = message
        });
        return result;
    }

    private static bool TryValidateWebhookUrl(string url, out string error)
    {
        return UrlSecurityValidator.TryValidatePublicHttpUrl(
            url,
            requireHttps: false,
            out _,
            out error);
    }

    private static bool TryValidateAuthConfiguration(
        WebhookAuthType authType,
        string? authHeaderName,
        string? incomingAuthHeaderValue,
        string? existingAuthHeaderValue,
        bool isAuthTypeChanged,
        out string? normalizedAuthHeaderName,
        out string? effectiveAuthHeaderValue,
        out string error)
    {
        normalizedAuthHeaderName = null;
        effectiveAuthHeaderValue = null;
        error = string.Empty;

        switch (authType)
        {
            case WebhookAuthType.None:
            case WebhookAuthType.HmacSha256:
            case WebhookAuthType.HmacSha512:
                return true;

            case WebhookAuthType.BearerToken:
            case WebhookAuthType.BasicAuth:
                effectiveAuthHeaderValue = ResolveRequiredCredential(
                    incomingAuthHeaderValue,
                    existingAuthHeaderValue,
                    isAuthTypeChanged);

                if (string.IsNullOrWhiteSpace(effectiveAuthHeaderValue))
                {
                    error = authType == WebhookAuthType.BearerToken
                        ? "Bearer token value is required."
                        : "Basic auth credentials (username:password) are required.";
                    return false;
                }

                if (WebhookDispatcher.ContainsUnsafeHeaderValueChars(effectiveAuthHeaderValue))
                {
                    error = "Authentication value contains invalid control characters.";
                    return false;
                }

                return true;

            case WebhookAuthType.ApiKey:
                effectiveAuthHeaderValue = ResolveRequiredCredential(
                    incomingAuthHeaderValue,
                    existingAuthHeaderValue,
                    isAuthTypeChanged);

                if (string.IsNullOrWhiteSpace(effectiveAuthHeaderValue))
                {
                    error = "API key value is required.";
                    return false;
                }

                if (WebhookDispatcher.ContainsUnsafeHeaderValueChars(effectiveAuthHeaderValue))
                {
                    error = "API key value contains invalid control characters.";
                    return false;
                }

                var headerName = string.IsNullOrWhiteSpace(authHeaderName)
                    ? "X-Api-Key"
                    : authHeaderName.Trim();

                if (headerName.Length > MaxAuthHeaderNameLength)
                {
                    error = $"API key header name must be {MaxAuthHeaderNameLength} characters or fewer.";
                    return false;
                }

                if (!WebhookDispatcher.IsValidHeaderName(headerName))
                {
                    error = $"API key header name '{headerName}' contains invalid HTTP header characters.";
                    return false;
                }

                if (WebhookDispatcher.IsReservedHeader(headerName))
                {
                    error = $"API key header name '{headerName}' is reserved by Merchello.";
                    return false;
                }

                normalizedAuthHeaderName = headerName;
                return true;

            default:
                error = $"Invalid authentication type: {authType}.";
                return false;
        }
    }

    private static string? ResolveRequiredCredential(
        string? incomingValue,
        string? existingValue,
        bool isAuthTypeChanged)
    {
        if (!string.IsNullOrWhiteSpace(incomingValue))
        {
            return incomingValue;
        }

        if (isAuthTypeChanged)
        {
            return null;
        }

        return existingValue;
    }

    /// <summary>
    /// True when both URLs address the same recipient: scheme, host, port, path and query must match
    /// (scheme/host case, a trailing host dot and a trailing path slash are ignored). On path-routed
    /// multi-tenant hosts a different path or query is a different recipient.
    /// </summary>
    private static bool IsSameTargetUrl(string? firstUrl, string? secondUrl)
    {
        if (string.Equals(firstUrl?.Trim(), secondUrl?.Trim(), StringComparison.Ordinal))
        {
            return true;
        }

        if (!Uri.TryCreate(firstUrl?.Trim(), UriKind.Absolute, out var firstUri) ||
            !Uri.TryCreate(secondUrl?.Trim(), UriKind.Absolute, out var secondUri))
        {
            return false;
        }

        return string.Equals(firstUri.Scheme, secondUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(firstUri.DnsSafeHost.TrimEnd('.'), secondUri.DnsSafeHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) &&
               firstUri.Port == secondUri.Port &&
               string.Equals(firstUri.AbsolutePath.TrimEnd('/'), secondUri.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal) &&
               string.Equals(firstUri.Query, secondUri.Query, StringComparison.Ordinal);
    }

    private static bool TryValidateAndNormalizeHeaders(
        Dictionary<string, string>? headers,
        out Dictionary<string, string> normalized,
        out string error)
    {
        normalized = new Dictionary<string, string>();
        error = string.Empty;

        if (headers == null || headers.Count == 0)
        {
            return true;
        }

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kvp in headers)
        {
            var key = kvp.Key?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(key))
            {
                error = "Custom header names cannot be empty.";
                return false;
            }

            if (!WebhookDispatcher.IsValidHeaderName(key))
            {
                error = $"Custom header name '{key}' contains invalid HTTP header characters.";
                return false;
            }

            if (WebhookDispatcher.IsReservedHeader(key))
            {
                error = $"Custom header '{key}' is reserved and cannot be overridden.";
                return false;
            }

            if (!seenKeys.Add(key))
            {
                error = $"Duplicate custom header name '{key}'.";
                return false;
            }

            var value = kvp.Value ?? string.Empty;
            if (WebhookDispatcher.ContainsUnsafeHeaderValueChars(value))
            {
                error = $"Custom header '{key}' contains invalid control characters.";
                return false;
            }

            normalized[key] = value;
        }

        return true;
    }

    private static OutboundDelivery CreatePendingWebhookDelivery(
        Guid configurationId,
        string topic,
        string targetUrl,
        string requestBody,
        Guid? entityId = null,
        string? entityType = null,
        Guid? storeId = null)
    {
        return new OutboundDelivery
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            DeliveryType = OutboundDeliveryType.Webhook,
            ConfigurationId = configurationId,
            Topic = topic,
            EntityId = entityId,
            EntityType = entityType,
            TargetUrl = targetUrl,
            RequestBody = requestBody,
            RequestHeaders = "{}",
            Status = OutboundDeliveryStatus.Pending,
            AttemptNumber = 0,
            DateCreated = DateTime.UtcNow
        };
    }

    private static OutboundDelivery CreateRejectedWebhookDelivery(
        Guid configurationId,
        string topic,
        string targetUrl,
        string requestBody,
        string errorMessage,
        Guid? entityId = null,
        string? entityType = null,
        Guid? storeId = null)
    {
        var now = DateTime.UtcNow;
        return new OutboundDelivery
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            DeliveryType = OutboundDeliveryType.Webhook,
            ConfigurationId = configurationId,
            Topic = topic,
            EntityId = entityId,
            EntityType = entityType,
            TargetUrl = targetUrl,
            RequestBody = requestBody,
            RequestHeaders = "{}",
            Status = OutboundDeliveryStatus.Abandoned,
            ErrorMessage = Truncate(errorMessage, MaxErrorMessageLength),
            AttemptNumber = 0,
            DateCreated = now,
            DateCompleted = now
        };
    }

    private async Task<OutboundDelivery?> TryMarkDeliveryAsSendingAsync(
        Guid deliveryId,
        bool allowExceedMaxRetries,
        CancellationToken ct)
    {
        var utcNow = DateTime.UtcNow;
        var maxAttempts = Math.Max(1, _settings.MaxRetries);

        return await Shared.Services.HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var delivery = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var query = db.OutboundDeliveries
                    .Where(d => d.Id == deliveryId &&
                                d.DeliveryType == OutboundDeliveryType.Webhook &&
                                (d.Status == OutboundDeliveryStatus.Pending ||
                                 (d.Status == OutboundDeliveryStatus.Retrying &&
                                  (d.NextRetryUtc == null || d.NextRetryUtc <= utcNow))));

                if (!allowExceedMaxRetries)
                {
                    query = query.Where(d => d.AttemptNumber < maxAttempts);
                }

                var transitioned = await query
                    .ExecuteUpdateAsync(setters => setters
                            .SetProperty(d => d.Status, OutboundDeliveryStatus.Sending)
                            .SetProperty(
                                d => d.AttemptNumber,
                                d => d.DateSent == null && d.AttemptNumber == 1
                                    ? 1
                                    : d.AttemptNumber > 0
                                        ? d.AttemptNumber + 1
                                        : 1)
                            .SetProperty(d => d.DateSent, utcNow)
                            .SetProperty(d => d.NextRetryUtc, _ => (DateTime?)null)
                            .SetProperty(d => d.ErrorMessage, _ => (string?)null),
                        ct);

                if (transitioned == 0)
                {
                    return null;
                }

                return await db.OutboundDeliveries
                    .AsNoTracking()
                    .FirstOrDefaultAsync(d => d.Id == deliveryId, ct);
            });
            scope.Complete();

            return delivery;
        }, logger, $"claim webhook delivery {deliveryId}", ct);
    }

    private async Task RequeueAfterInlineTimeoutAsync(Guid deliveryId, CancellationToken ct)
    {
        await Shared.Services.HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
                await db.OutboundDeliveries
                    .Where(d => d.Id == deliveryId && d.Status == OutboundDeliveryStatus.Sending)
                    .ExecuteUpdateAsync(setters => setters
                            .SetProperty(d => d.Status, OutboundDeliveryStatus.Pending)
                            .SetProperty(d => d.AttemptNumber, 0)
                            .SetProperty(d => d.DateSent, _ => (DateTime?)null)
                            .SetProperty(d => d.NextRetryUtc, _ => (DateTime?)null)
                            .SetProperty(d => d.ErrorMessage, _ => (string?)null),
                        ct));
            scope.Complete();
        }, logger, $"requeue inline-timed-out webhook delivery {deliveryId}", ct);
    }

    private async Task<OutboundDeliveryResult> MarkDeliveryAbandonedAsync(
        Guid deliveryId,
        string errorMessage,
        CancellationToken ct)
    {
        var truncatedError = Truncate(errorMessage, MaxErrorMessageLength);
        await Shared.Services.HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var delivery = await db.OutboundDeliveries
                    .FirstOrDefaultAsync(d => d.Id == deliveryId, ct);

                if (delivery == null)
                {
                    return false;
                }

                var now = DateTime.UtcNow;
                delivery.Status = OutboundDeliveryStatus.Abandoned;
                delivery.ErrorMessage = truncatedError;
                delivery.DateCompleted = now;
                delivery.DateSent ??= now;
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }, logger, $"mark webhook delivery {deliveryId} abandoned", ct);

        return new OutboundDeliveryResult
        {
            Success = false,
            ErrorMessage = truncatedError
        };
    }

    private async Task PersistDeliveryResultAsync(
        OutboundDelivery delivery,
        WebhookSubscription runtimeSubscription,
        OutboundDeliveryResult result,
        CancellationToken ct)
    {
        var truncatedBody = Truncate(result.ResponseBody, MaxResponseBodyLength);
        var truncatedRequestHeaders = Truncate(result.RequestHeaders, MaxResponseHeadersLength);
        var truncatedResponseHeaders = Truncate(result.ResponseHeaders, MaxResponseHeadersLength);
        var truncatedError = Truncate(result.ErrorMessage, MaxErrorMessageLength);
        var maxAttempts = Math.Max(1, _settings.MaxRetries);

        await Shared.Services.HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var persistedDelivery = await db.OutboundDeliveries
                    .FirstOrDefaultAsync(d => d.Id == delivery.Id, ct);

                if (persistedDelivery == null)
                {
                    return false;
                }

                var subscription = await db.WebhookSubscriptions
                    .FirstOrDefaultAsync(s => s.Id == delivery.ConfigurationId, ct);

                persistedDelivery.TargetUrl = runtimeSubscription.TargetUrl;
                if (!string.IsNullOrEmpty(truncatedRequestHeaders))
                {
                    persistedDelivery.RequestHeaders = truncatedRequestHeaders;
                }

                persistedDelivery.DurationMs = result.DurationMs;
                persistedDelivery.ResponseStatusCode = result.StatusCode;
                persistedDelivery.ResponseBody = truncatedBody;
                persistedDelivery.ResponseHeaders = truncatedResponseHeaders;
                persistedDelivery.ErrorMessage = truncatedError;

                var now = DateTime.UtcNow;
                var isTestPing = string.Equals(
                    persistedDelivery.Topic,
                    Constants.WebhookTopics.TestPing,
                    StringComparison.Ordinal);

                if (result.Success)
                {
                    persistedDelivery.Status = OutboundDeliveryStatus.Succeeded;
                    persistedDelivery.DateCompleted = now;
                    persistedDelivery.NextRetryUtc = null;

                    if (subscription != null)
                    {
                        var subId = subscription.Id;
                        var wasActive = subscription.IsActive;
                        db.Entry(subscription).State = EntityState.Detached;

                        if (!isTestPing && wasActive)
                        {
                            await db.WebhookSubscriptions
                                .Where(s => s.Id == subId)
                                .ExecuteUpdateAsync(setters => setters
                                    .SetProperty(s => s.SuccessCount, s => s.SuccessCount + 1)
                                    .SetProperty(s => s.ConsecutiveFailures, 0)
                                    .SetProperty(s => s.AutoDisabledAtUtc, _ => (DateTime?)null)
                                    .SetProperty(s => s.AutoDisabledReason, _ => (string?)null)
                                    .SetProperty(s => s.LastSuccessUtc, _ => (DateTime?)now)
                                    .SetProperty(s => s.LastErrorMessage, _ => (string?)null)
                                    .SetProperty(s => s.DateUpdated, now), ct);
                        }
                        else
                        {
                            // Test pings on disabled/auto-disabled endpoints must not wipe AutoDisabled state or ConsecutiveFailures.
                            await db.WebhookSubscriptions
                                .Where(s => s.Id == subId)
                                .ExecuteUpdateAsync(setters => setters
                                    .SetProperty(s => s.SuccessCount, s => s.SuccessCount + 1)
                                    .SetProperty(s => s.LastSuccessUtc, _ => (DateTime?)now)
                                    .SetProperty(s => s.DateUpdated, now), ct);
                        }
                    }
                }
                else
                {
                    if (isTestPing)
                    {
                        // Never automatically retry manual test pings in the background
                        persistedDelivery.Status = OutboundDeliveryStatus.Failed;
                        persistedDelivery.DateCompleted = now;
                        persistedDelivery.NextRetryUtc = null;
                    }
                    else if (subscription != null && !subscription.IsActive)
                    {
                        // Subscription was already disabled (manually or by a concurrent circuit breaker trip) — abandon in-flight delivery.
                        persistedDelivery.Status = OutboundDeliveryStatus.Abandoned;
                        persistedDelivery.DateCompleted = now;
                        persistedDelivery.NextRetryUtc = null;
                    }
                    else if (persistedDelivery.AttemptNumber < maxAttempts)
                    {
                        var retryDelaySeconds = GetRetryDelaySeconds(persistedDelivery.AttemptNumber);
                        if (result.RetryAfterSeconds.HasValue)
                        {
                            retryDelaySeconds = Math.Clamp(
                                Math.Max(retryDelaySeconds, result.RetryAfterSeconds.Value),
                                1,
                                MaxRetryAfterSeconds);
                        }

                        persistedDelivery.Status = OutboundDeliveryStatus.Retrying;
                        persistedDelivery.NextRetryUtc = now.AddSeconds(retryDelaySeconds);
                    }
                    else
                    {
                        persistedDelivery.Status = OutboundDeliveryStatus.Abandoned;
                        persistedDelivery.DateCompleted = now;
                        persistedDelivery.NextRetryUtc = null;
                    }

                    if (subscription != null)
                    {
                        var subId = subscription.Id;
                        var subStoreId = subscription.StoreId;
                        var subName = subscription.Name;
                        var subTopic = subscription.Topic;
                        db.Entry(subscription).State = EntityState.Detached;

                        if (isTestPing)
                        {
                            await db.WebhookSubscriptions
                                .Where(s => s.Id == subId)
                                .ExecuteUpdateAsync(setters => setters
                                    .SetProperty(s => s.FailureCount, s => s.FailureCount + 1)
                                    .SetProperty(s => s.LastFailureUtc, _ => (DateTime?)now)
                                    .SetProperty(s => s.LastErrorMessage, _ => truncatedError)
                                    .SetProperty(s => s.DateUpdated, now), ct);
                        }
                        else
                        {
                            // Atomic SQL increment prevents lost failure counts under concurrent deliveries.
                            await db.WebhookSubscriptions
                                .Where(s => s.Id == subId)
                                .ExecuteUpdateAsync(setters => setters
                                    .SetProperty(s => s.FailureCount, s => s.FailureCount + 1)
                                    .SetProperty(s => s.ConsecutiveFailures, s => s.ConsecutiveFailures + 1)
                                    .SetProperty(s => s.LastFailureUtc, _ => (DateTime?)now)
                                    .SetProperty(s => s.LastErrorMessage, _ => truncatedError)
                                    .SetProperty(s => s.DateUpdated, now), ct);

                            var threshold = _settings.CircuitBreakerFailureThreshold;
                            if (threshold > 0)
                            {
                                var currentFailures = await db.WebhookSubscriptions
                                    .AsNoTracking()
                                    .Where(s => s.Id == subId)
                                    .Select(s => new { s.IsActive, s.ConsecutiveFailures })
                                    .FirstOrDefaultAsync(ct);

                                if (currentFailures != null &&
                                    currentFailures.IsActive &&
                                    currentFailures.ConsecutiveFailures >= threshold)
                                {
                                    var reason = Truncate(
                                        $"Automatically disabled after {currentFailures.ConsecutiveFailures} consecutive delivery failures. Last error: {truncatedError ?? "Unknown error"}",
                                        500);

                                    // Atomic CAS trip: only one concurrent failure transitions IsActive true -> false.
                                    var trippedRows = await db.WebhookSubscriptions
                                        .Where(s => s.Id == subId && s.IsActive && s.ConsecutiveFailures >= threshold)
                                        .ExecuteUpdateAsync(setters => setters
                                            .SetProperty(s => s.IsActive, false)
                                            .SetProperty(s => s.AutoDisabledAtUtc, _ => (DateTime?)now)
                                            .SetProperty(s => s.AutoDisabledReason, _ => reason)
                                            .SetProperty(s => s.DateUpdated, now), ct);

                                    if (persistedDelivery.Status == OutboundDeliveryStatus.Retrying)
                                    {
                                        persistedDelivery.Status = OutboundDeliveryStatus.Abandoned;
                                        persistedDelivery.DateCompleted = now;
                                        persistedDelivery.NextRetryUtc = null;
                                    }

                                    if (trippedRows == 1)
                                    {
                                        // Abandon other queued retries for this dead endpoint so background workers stop hammering it
                                        await db.OutboundDeliveries
                                            .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook &&
                                                        d.ConfigurationId == subId &&
                                                        d.Id != persistedDelivery.Id &&
                                                        (d.Status == OutboundDeliveryStatus.Pending ||
                                                         d.Status == OutboundDeliveryStatus.Retrying))
                                            .ExecuteUpdateAsync(setters => setters
                                                    .SetProperty(d => d.Status, OutboundDeliveryStatus.Abandoned)
                                                    .SetProperty(d => d.DateCompleted, _ => (DateTime?)now)
                                                    .SetProperty(d => d.NextRetryUtc, _ => (DateTime?)null)
                                                    .SetProperty(d => d.ErrorMessage, _ => "Subscription auto-disabled by circuit breaker"),
                                                ct);

                                        if (auditTrailEntryFactory != null)
                                        {
                                            db.AuditTrailEntries.Add(auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                                            {
                                                StoreId = subStoreId,
                                                EntityType = "WebhookSubscription",
                                                EntityId = subId,
                                                EntityReference = subName,
                                                Action = AuditAction.Deactivated,
                                                ActionDescription = reason,
                                                UserName = "System",
                                                Source = "System",
                                                ExtendedData = new Dictionary<string, object>
                                                {
                                                    ["topic"] = subTopic,
                                                    ["consecutiveFailures"] = currentFailures.ConsecutiveFailures,
                                                    ["threshold"] = threshold
                                                }
                                            }));
                                        }

                                        logger.LogWarning(
                                            "Webhook circuit breaker auto-disabled subscription {SubscriptionId} ('{Name}', topic {Topic}) after {Failures} consecutive failures.",
                                            subId,
                                            subName,
                                            subTopic,
                                            currentFailures.ConsecutiveFailures);
                                    }
                                }
                                else if (currentFailures is { IsActive: false } &&
                                         persistedDelivery.Status == OutboundDeliveryStatus.Retrying)
                                {
                                    persistedDelivery.Status = OutboundDeliveryStatus.Abandoned;
                                    persistedDelivery.DateCompleted = now;
                                    persistedDelivery.NextRetryUtc = null;
                                }
                            }
                        }
                    }
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }, logger, $"persist webhook delivery result {delivery.Id}", ct);
    }

    private int ClampTimeoutSeconds(int timeoutSeconds)
    {
        if (timeoutSeconds <= 0)
        {
            timeoutSeconds = _settings.DefaultTimeoutSeconds;
        }

        return Math.Clamp(timeoutSeconds, MinTimeoutSeconds, MaxTimeoutSeconds);
    }

    private int GetRetryDelaySeconds(int attemptNumber)
    {
        if (_settings.RetryDelaysSeconds.Length == 0)
        {
            return 60;
        }

        var index = Math.Clamp(attemptNumber - 1, 0, _settings.RetryDelaysSeconds.Length - 1);
        return Math.Max(1, _settings.RetryDelaysSeconds[index]);
    }

    public string GenerateSecret()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes);
    }

    public async Task<string?> RegenerateSecretAsync(Guid subscriptionId, CancellationToken ct = default)
    {
        var newSecret = GenerateSecret();

        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var subscription = await db.WebhookSubscriptions
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
            if (subscription == null) return false;

            subscription.Secret = ProtectString(newSecret) ?? newSecret;
            subscription.DateUpdated = DateTime.UtcNow;

            if (auditTrailEntryFactory != null)
            {
                db.AuditTrailEntries.Add(auditTrailEntryFactory.Create(new CreateAuditTrailEntryParameters
                {
                    StoreId = subscription.StoreId,
                    EntityType = "WebhookSubscription",
                    EntityId = subscription.Id,
                    EntityReference = subscription.Name,
                    Action = AuditAction.Updated,
                    ActionDescription = $"Regenerated signing secret for webhook subscription '{subscription.Name}'.",
                    Source = "Backoffice"
                }));
            }

            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        if (updated)
        {
            logger.LogInformation("Regenerated secret for webhook subscription {SubscriptionId}", subscriptionId);
            return newSecret;
        }

        return null;
    }

    private string? ProtectString(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return _settingsProtector.IsProtected(value)
            ? value
            : _settingsProtector.Protect(value);
    }

    private string? UnprotectString(string? value)
    {
        if (string.IsNullOrEmpty(value) || !_settingsProtector.IsProtected(value))
        {
            return value;
        }

        try
        {
            return _settingsProtector.Unprotect(value);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to decrypt protected webhook credential. Ensure ASP.NET Core Data Protection keys are persisted.");
            return string.Empty;
        }
    }

    private Dictionary<string, string> ProtectHeaders(Dictionary<string, string>? headers)
    {
        var result = new Dictionary<string, string>();
        if (headers == null)
        {
            return result;
        }

        foreach (var kvp in headers)
        {
            result[kvp.Key] = ProtectString(kvp.Value) ?? string.Empty;
        }

        return result;
    }

    private Dictionary<string, string> UnprotectHeaders(Dictionary<string, string>? headers)
    {
        var result = new Dictionary<string, string>();
        if (headers == null)
        {
            return result;
        }

        foreach (var kvp in headers)
        {
            result[kvp.Key] = UnprotectString(kvp.Value) ?? string.Empty;
        }

        return result;
    }

    private WebhookSubscription UnprotectSubscription(WebhookSubscription subscription)
    {
        return CloneUnprotected(
            subscription,
            UnprotectString(subscription.Secret) ?? string.Empty,
            UnprotectString(subscription.AuthHeaderValue),
            UnprotectHeaders(subscription.Headers));
    }

    private static WebhookSubscription CloneUnprotected(
        WebhookSubscription source,
        string secret,
        string? authHeaderValue,
        Dictionary<string, string> headers)
    {
        return new WebhookSubscription
        {
            Id = source.Id,
            StoreId = source.StoreId,
            Name = source.Name,
            Topic = source.Topic,
            TargetUrl = source.TargetUrl,
            Secret = secret,
            IsActive = source.IsActive,
            AuthType = source.AuthType,
            AuthHeaderName = source.AuthHeaderName,
            AuthHeaderValue = authHeaderValue,
            Format = source.Format,
            ApiVersion = source.ApiVersion,
            TimeoutSeconds = source.TimeoutSeconds,
            FilterExpression = source.FilterExpression,
            Headers = headers,
            SuccessCount = source.SuccessCount,
            FailureCount = source.FailureCount,
            LastTriggeredUtc = source.LastTriggeredUtc,
            LastSuccessUtc = source.LastSuccessUtc,
            LastFailureUtc = source.LastFailureUtc,
            LastErrorMessage = source.LastErrorMessage,
            ConsecutiveFailures = source.ConsecutiveFailures,
            AutoDisabledAtUtc = source.AutoDisabledAtUtc,
            AutoDisabledReason = source.AutoDisabledReason,
            DateCreated = source.DateCreated,
            DateUpdated = source.DateUpdated,
            ExtendedData = new Dictionary<string, object>(source.ExtendedData)
        };
    }

    private static string? Truncate(string? value, int maxLength) =>
        value is { Length: > 0 } && value.Length > maxLength
            ? value[..maxLength]
            : value;

    #endregion
}
