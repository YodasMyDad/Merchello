using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Notifications;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Protocols.UCP.Services;

/// <summary>
/// Sends UCP order events from the outbound delivery table, so that a slow agent cannot hold up a request and an event
/// is not lost when the application stops. Each attempt is signed when it is sent; no key or signature is stored.
/// </summary>
public class UcpWebhookDeliveryService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IUcpHttpMessageSigner httpMessageSigner,
    ISigningKeyStore signingKeyStore,
    IHttpClientFactory httpClientFactory,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<ProtocolSettings> protocolSettings,
    IOptions<MerchelloSettings> merchelloSettings,
    IOptions<WebhookSettings> webhookSettings,
    ILogger<UcpWebhookDeliveryService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IServiceScopeFactory? serviceScopeFactory = null,
    IHttpContextAccessor? httpContextAccessor = null) : IUcpWebhookDeliveryService
{
    /// <summary>
    /// After this many failed attempts an event gives way to a later event of the same order, which has the newer state.
    /// </summary>
    private const int AttemptsBeforeGivingWay = 3;
    private const int MinStaleSendingSeconds = 300;
    private const int StaleSendingGraceSeconds = 60;
    private const int BatchSize = 100;
    private const int MaxErrorMessageLength = 2_000;

    private const string InvoiceType = "Invoice";

    private readonly WebhookSettings _webhookSettings = webhookSettings.Value;

    /// <inheritdoc />
    public async Task<DateTime> GetPositionAsync(Guid invoiceId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var position = await scope.ExecuteWithContextAsync(async db => await GetPositionAsync(db, invoiceId, ct));
        scope.Complete();
        return position;
    }

    /// <inheritdoc />
    public async Task<bool> QueueAsync(
        Guid deliveryId,
        Invoice invoice,
        string eventType,
        string targetUrl,
        string payload,
        DateTime? readAtPosition = null,
        CancellationToken ct = default)
    {
        bool isStored;
        List<WaitingUcpEvent> waiting;
        try
        {
            (isStored, waiting) = await StoreAsync(deliveryId, invoice, eventType, targetUrl, payload, readAtPosition, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !HostedServiceRuntimeGate.IsTransientSqliteLockException(ex))
        {
            // Usually other servers that store events of this order for longer than we may hold up the caller.
            await new UcpKeptEvents(efCoreScopeProvider, storeContext, logger).KeepAsync(
                deliveryId,
                new UcpEventSource(eventType, InvoiceId: invoice.Id),
                invoice.StoreId ?? storeContext?.GetStampStoreId(),
                ct);
            logger.LogWarning(ex, "UCP webhook {DeliveryId} for order {InvoiceId} is kept; the background job adds its content and sends it", deliveryId, invoice.Id);
            return true;
        }
        if (!isStored)
        {
            return false;
        }

        await GiveWayAsync(waiting, ct);

        try
        {
            var delivery = InlineDelivery.Create<IUcpWebhookDeliveryService>(
                OutboundDeliveryType.UcpWebhook,
                deliveryId,
                this,
                worker => worker.DeliverAsync(deliveryId, CancellationToken.None),
                serviceScopeFactory,
                storeContext,
                logger);
            await InlineDeliveryQueue.SendOrDeferAsync([delivery], InlineDeliveryBudget.ForCurrentRequest(httpContextAccessor), ct);
        }
        catch (Exception ex)
        {
            // An error here would make the caller store the event a second time.
            logger.LogWarning(ex, "UCP webhook {DeliveryId} is stored but could not be sent now; the background job sends it", deliveryId);
        }

        return true;
    }

    private async Task<(bool IsStored, List<WaitingUcpEvent> Waiting)> StoreAsync(
        Guid deliveryId,
        Invoice invoice,
        string eventType,
        string targetUrl,
        string payload,
        DateTime? readAtPosition,
        CancellationToken ct)
    {
        var isStored = false;
        List<WaitingUcpEvent> waiting = [];
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            isStored = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                // An earlier try can have been stored although it reported an error, or without its content. Nobody else uses
                // this ID, so a new event is looked for before the lock, and other events of the order do not wait for that.
                await LimitWaitForLocksAsync(db, ct);
                var isKnown = await db.OutboundDeliveries.AnyAsync(d => d.Id == deliveryId, ct);
                await LockEventsOfOrderAsync(db, invoice.Id, ct);

                // The jobs of two servers can complete the same event.
                var earlierTry = isKnown ? await db.OutboundDeliveries.FirstOrDefaultAsync(d => d.Id == deliveryId, ct) : null;
                if (earlierTry?.EntityType == InvoiceType)
                {
                    return true;
                }

                var lastPosition = await GetPositionAsync(db, invoice.Id, ct);
                if (lastPosition > readAtPosition)
                {
                    return false;
                }

                waiting = await GetWaitingAsync(EventsOfOrder(db, invoice.Id), ct);

                // The clock of this server can be behind the server that stored the last event.
                var now = DateTime.UtcNow;
                var delivery = earlierTry ?? db.OutboundDeliveries.Add(new OutboundDelivery { Id = deliveryId }).Entity;
                delivery.StoreId = invoice.StoreId ?? storeContext?.GetStampStoreId();
                delivery.DeliveryType = OutboundDeliveryType.UcpWebhook;
                delivery.ConfigurationId = Guid.Empty;
                delivery.Topic = eventType;
                delivery.EntityId = invoice.Id;
                delivery.EntityType = InvoiceType;
                delivery.TargetUrl = targetUrl;
                delivery.RequestBody = payload;
                delivery.Status = OutboundDeliveryStatus.Pending;
                delivery.AttemptNumber = 0;
                delivery.DateCreated = lastPosition >= now ? lastPosition.AddTicks(1) : now;

                // The write comes last. Reading after it would make this transaction wait for others that wait for it.
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }, logger, $"Storing UCP webhook {deliveryId}", ct);
        return (isStored, waiting);
    }

    /// <inheritdoc />
    public async Task<bool> DeliverAsync(Guid deliveryId, CancellationToken ct = default)
    {
        var (delivery, isOvertaken) = await ClaimAsync(deliveryId, ct);
        if (delivery == null)
        {
            return false;
        }

        var stopwatch = Stopwatch.StartNew();
        int? statusCode = null;
        string? errorMessage;
        var canRetry = true;

        try
        {
            (statusCode, errorMessage, canRetry) = isOvertaken
                ? (null, "A later event of this order was already sent.", false)
                : await SendAsync(delivery, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The application is stopping: give the row back without counting the attempt.
            await UpdateAsync(delivery, s => s
                .SetProperty(d => d.Status, OutboundDeliveryStatus.Pending)
                .SetProperty(d => d.AttemptNumber, delivery.AttemptNumber - 1));
            throw;
        }
        catch (Exception ex)
        {
            errorMessage = ex is OperationCanceledException ? "The agent did not answer in time." : ex.Message;
            logger.LogWarning(ex, "UCP webhook {DeliveryId} for order {InvoiceId} failed", deliveryId, delivery.EntityId);
        }

        await RecordResultAsync(delivery, statusCode, errorMessage, canRetry, (int)stopwatch.ElapsedMilliseconds);
        return errorMessage == null;
    }

    /// <inheritdoc />
    public async Task ProcessPendingAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var timeoutSeconds = (await GetSettingsAsync(ct)).Ucp.WebhookTimeoutSeconds;
        var staleCutoff = now.AddSeconds(-(Math.Max(MinStaleSendingSeconds, timeoutSeconds) + StaleSendingGraceSeconds));

        var waiting = await FindWaitingAsync(ct);

        // Attempts that were cut off when a process stopped.
        for (var i = 0; i < waiting.Count; i++)
        {
            if (waiting[i].Status == OutboundDeliveryStatus.Sending &&
                waiting[i].DateSent <= staleCutoff &&
                await ReleaseCutOffAsync(waiting[i], now, ct))
            {
                waiting[i] = waiting[i] with { Status = OutboundDeliveryStatus.Retrying, NextRetryUtc = now };
            }
        }

        List<WaitingUcpEvent> due = [];
        foreach (var order in waiting.GroupBy(e => e.InvoiceId))
        {
            var overtaken = FindOvertaken([.. order]);
            foreach (var old in overtaken)
            {
                await GiveUpAsync(old, ct);
            }

            // An event waits behind an earlier event of the same order that is not due yet.
            due.AddRange(order
                .Except(overtaken)
                .TakeWhile(e => e.Status == OutboundDeliveryStatus.Pending ||
                                (e.Status == OutboundDeliveryStatus.Retrying && e.NextRetryUtc <= now)));
        }

        var passStarted = Stopwatch.GetTimestamp();
        foreach (var deliveryId in due.OrderBy(e => e.Position).Select(e => e.Id).Take(BatchSize))
        {
            if (Stopwatch.GetElapsedTime(passStarted) >= OutboundDeliveryJob.MaxPassDuration)
            {
                logger.LogInformation("Pausing pending UCP webhooks so that other deliveries are not held up; the rest follow in the next run");
                break;
            }

            try
            {
                await DeliverAsync(deliveryId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error sending UCP webhook {DeliveryId}", deliveryId);
            }
        }
    }

    /// <summary>
    /// Lets only one server at a time store an event of an order, until the transaction ends, so that each event gets a
    /// later position than the one before. Payments and other changes to the order do not wait for this lock, and an event
    /// that has to wait too long fails instead of holding up the request. On SQLite the write scope already lets only one in.
    /// </summary>
    private static async Task LockEventsOfOrderAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken ct)
    {
        if (OrderRowLock.IsSqlServer(db))
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                DECLARE @result int, @resource nvarchar(255) = {$"merchello:ucp-events:{invoiceId:N}"};
                EXEC @result = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
                IF @result < 0 THROW 51000, 'Another server is still storing an event of this order.', 1;
                """, ct);
        }
    }

    /// <summary>
    /// Limits every wait of the transaction that follows, the insert too. The connection pool resets it.
    /// </summary>
    private static async Task LimitWaitForLocksAsync(MerchelloDbContext db, CancellationToken ct)
    {
        if (OrderRowLock.IsSqlServer(db))
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 5000", ct);
        }
    }

    /// <summary>
    /// The position of the last stored event of an order. Positions only go up, whatever the clocks of the servers say.
    /// </summary>
    private static async Task<DateTime> GetPositionAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken ct) =>
        await EventsOfOrder(db, invoiceId)
            .OrderByDescending(d => d.DateCreated)
            .Select(d => d.DateCreated)
            .FirstOrDefaultAsync(ct);

    private static IQueryable<OutboundDelivery> EventsOfOrder(MerchelloDbContext db, Guid invoiceId) =>
        OutboundDeliveryRows.ForInvoice(db, invoiceId).Where(d => d.DeliveryType == OutboundDeliveryType.UcpWebhook);

    private static async Task<List<WaitingUcpEvent>> GetWaitingAsync(IQueryable<OutboundDelivery> rows, CancellationToken ct) =>
        await rows
            .Where(d => d.Status == OutboundDeliveryStatus.Pending ||
                        d.Status == OutboundDeliveryStatus.Retrying ||
                        d.Status == OutboundDeliveryStatus.Sending)
            .OrderBy(d => d.DateCreated)
            .Select(d => new WaitingUcpEvent(
                d.Id, d.EntityId, d.DateCreated, d.Status, d.AttemptNumber, d.NextRetryUtc, d.DateSent))
            .ToListAsync(ct);

    /// <summary>
    /// The events of the current store that are not finished, in their stored order.
    /// </summary>
    private async Task<List<WaitingUcpEvent>> FindWaitingAsync(CancellationToken ct)
    {
        List<WaitingUcpEvent> waiting = [];
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            waiting = await scope.ExecuteWithContextAsync(async db => await GetWaitingAsync(
                OutboundDeliveryRows.NotBeingWritten(db)
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Where(d => d.DeliveryType == OutboundDeliveryType.UcpWebhook && d.EntityType == InvoiceType), ct));
            scope.Complete();
        }, logger, "Finding UCP webhooks to send", ct);
        return waiting;
    }

    private async Task<bool> ReleaseCutOffAsync(WaitingUcpEvent cutOff, DateTime now, CancellationToken ct)
    {
        var released = 0;
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            released = await scope.ExecuteWriteWithContextAsync(async db =>
                await db.OutboundDeliveries
                    .Where(d => d.Id == cutOff.Id &&
                                d.Status == OutboundDeliveryStatus.Sending &&
                                d.AttemptNumber == cutOff.AttemptNumber)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.Status, OutboundDeliveryStatus.Retrying)
                        .SetProperty(d => d.NextRetryUtc, now), ct));
            scope.Complete();
        }, logger, $"Releasing UCP webhook {cutOff.Id}", ct);
        return released > 0;
    }

    /// <summary>
    /// The events of one order that keep failing while a later event is waiting. They are given up, so that the agent gets
    /// the current state without waiting for the next attempt of an old one. The last event is never among them.
    /// </summary>
    private static List<WaitingUcpEvent> FindOvertaken(List<WaitingUcpEvent> eventsOfOrder) =>
        [.. eventsOfOrder.Where(e => e.Status != OutboundDeliveryStatus.Sending).SkipLast(1).Where(KeepsFailing)];

    private static bool KeepsFailing(WaitingUcpEvent waiting) =>
        waiting.Status == OutboundDeliveryStatus.Retrying && waiting.AttemptNumber >= AttemptsBeforeGivingWay;

    /// <summary>
    /// Gives up the events before a new one that keep failing. Runs after the new event is stored. When it fails, the new
    /// event stays stored and the job does this instead.
    /// </summary>
    private async Task GiveWayAsync(List<WaitingUcpEvent> earlierEvents, CancellationToken ct)
    {
        try
        {
            foreach (var old in earlierEvents.Where(KeepsFailing))
            {
                await GiveUpAsync(old, ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not give up the old UCP webhooks of order {InvoiceId} yet; the background job does it", earlierEvents[0].InvoiceId);
        }
    }

    private async Task GiveUpAsync(WaitingUcpEvent overtaken, CancellationToken ct)
    {
        OutboundDelivery? givenUp = null;
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            givenUp = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var delivery = await db.OutboundDeliveries.AsNoTracking().FirstOrDefaultAsync(d => d.Id == overtaken.Id, ct);
                if (delivery == null)
                {
                    return null;
                }

                delivery.ErrorMessage = Truncate($"Given up, because a later event of this order has the newer state. Last error: {delivery.ErrorMessage}");
                var updated = await db.OutboundDeliveries
                    .Where(d => d.Id == overtaken.Id &&
                                d.Status == OutboundDeliveryStatus.Retrying &&
                                d.AttemptNumber == overtaken.AttemptNumber)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.Status, OutboundDeliveryStatus.Abandoned)
                        .SetProperty(d => d.DateCompleted, DateTime.UtcNow)
                        .SetProperty(d => d.NextRetryUtc, (DateTime?)null)
                        .SetProperty(d => d.ErrorMessage, delivery.ErrorMessage), ct);
                return updated > 0 ? delivery : null;
            });
            scope.Complete();
        }, logger, $"Giving up UCP webhook {overtaken.Id}", ct);

        if (givenUp != null)
        {
            logger.LogWarning(
                "UCP webhook {EventType} for order {InvoiceId} was given up after attempt {Attempt}, because a later event has the newer state",
                givenUp.Topic, givenUp.EntityId, givenUp.AttemptNumber);
            await PublishFinishedAsync(givenUp, givenUp.ResponseStatusCode, givenUp.ErrorMessage);
        }
    }

    /// <summary>
    /// Takes the row for one attempt. Only one server can take it, and never ahead of an earlier event of the same order.
    /// It is overtaken when the agent already accepted a later event.
    /// </summary>
    private async Task<(OutboundDelivery? Delivery, bool IsOvertaken)> ClaimAsync(Guid deliveryId, CancellationToken ct)
    {
        (OutboundDelivery? Delivery, bool IsOvertaken) claimed = default;
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            claimed = await scope.ExecuteWriteWithContextAsync<(OutboundDelivery?, bool)>(async db =>
            {
                var now = DateTime.UtcNow;
                var stored = await db.OutboundDeliveries
                    .Where(d => d.Id == deliveryId &&
                                d.DeliveryType == OutboundDeliveryType.UcpWebhook &&
                                d.EntityType == InvoiceType &&
                                (d.Status == OutboundDeliveryStatus.Pending ||
                                 (d.Status == OutboundDeliveryStatus.Retrying && d.NextRetryUtc <= now)))
                    .Select(d => new { d.EntityId, d.DateCreated, d.Status, d.AttemptNumber })
                    .FirstOrDefaultAsync(ct);
                if (stored?.EntityId is not { } invoiceId)
                {
                    return (null, false);
                }

                var others = await EventsOfOrder(db, invoiceId)
                    .Where(d => d.Id != deliveryId &&
                                (d.Status == OutboundDeliveryStatus.Pending ||
                                 d.Status == OutboundDeliveryStatus.Retrying ||
                                 d.Status == OutboundDeliveryStatus.Sending ||
                                 d.Status == OutboundDeliveryStatus.Succeeded))
                    .Select(d => new { d.DateCreated, d.Status })
                    .ToListAsync(ct);

                // New events only come after this one, and a finished event stays finished. So once no earlier event is
                // waiting, that cannot change before the update below. A later event cannot be sent while this one waits.
                if (others.Any(o => o.DateCreated < stored.DateCreated && o.Status != OutboundDeliveryStatus.Succeeded))
                {
                    return (null, false);
                }

                var taken = await db.OutboundDeliveries
                    .Where(d => d.Id == deliveryId && d.Status == stored.Status && d.AttemptNumber == stored.AttemptNumber)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.Status, OutboundDeliveryStatus.Sending)
                        .SetProperty(d => d.AttemptNumber, d => d.AttemptNumber + 1)
                        .SetProperty(d => d.DateSent, now)
                        .SetProperty(d => d.NextRetryUtc, (DateTime?)null), ct);

                return taken == 0
                    ? (null, false)
                    : (await db.OutboundDeliveries.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deliveryId, ct),
                        others.Any(o => o.DateCreated > stored.DateCreated && o.Status == OutboundDeliveryStatus.Succeeded));
            });
            scope.Complete();
        }, logger, $"Claiming UCP webhook {deliveryId}", ct);
        return claimed;
    }

    private async Task<(int? StatusCode, string? ErrorMessage, bool CanRetry)> SendAsync(OutboundDelivery delivery, CancellationToken ct)
    {
        var (ucp, publicBaseUrl) = await GetSettingsAsync(ct);
        if (!ucp.Capabilities.Order)
        {
            return (null, "UCP order events were switched off before this event was sent.", false);
        }

        // Personal data erasure replaces the stored body.
        if (delivery.RequestBody?.StartsWith('{') != true)
        {
            return (null, "The event is no longer stored.", false);
        }

        if (!UrlSecurityValidator.TryValidatePublicHttpUrl(delivery.TargetUrl, requireHttps: true, out var targetUri, out var urlError) ||
            targetUri == null)
        {
            return (null, $"The webhook URL is not allowed: {urlError}", false);
        }

        var payloadBytes = Encoding.UTF8.GetBytes(delivery.RequestBody);
        using var request = new HttpRequestMessage(HttpMethod.Post, targetUri);
        request.Content = new ByteArrayContent(payloadBytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        // Standard Webhooks + UCP v2026-08-25 headers
        request.Headers.TryAddWithoutValidation(ProtocolHeaders.UcpAgent, $"profile=\"{publicBaseUrl.TrimEnd('/')}{ProtocolWellKnownPaths.Ucp}\"");
        request.Headers.TryAddWithoutValidation(ProtocolHeaders.WebhookId, delivery.Id.ToString());
        request.Headers.TryAddWithoutValidation(
            ProtocolHeaders.WebhookTimestamp,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("User-Agent", $"Merchello-UCP/{ucp.Version}");

        // RFC 9421 signature + RFC 9530 Content-Digest over the exact bytes, with the key that is current now
        var keyId = await signingKeyStore.GetCurrentKeyIdAsync(ct);
        await httpMessageSigner.SignRequestAsync(request, payloadBytes, keyId, ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, ucp.WebhookTimeoutSeconds)));

        var client = httpClientFactory.CreateClient("UcpWebhooks");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        var statusCode = (int)response.StatusCode;
        return response.IsSuccessStatusCode
            ? (statusCode, null, false)
            : (statusCode, $"HTTP {statusCode}", statusCode is >= 500 or 408 or 429);
    }

    private async Task RecordResultAsync(OutboundDelivery delivery, int? statusCode, string? errorMessage, bool canRetry, int durationMs)
    {
        var now = DateTime.UtcNow;
        var error = Truncate(errorMessage);

        if (error != null && canRetry && delivery.AttemptNumber < Math.Max(1, _webhookSettings.MaxRetries))
        {
            var delays = _webhookSettings.RetryDelaysSeconds;
            var delaySeconds = delays is { Length: > 0 } ? delays[Math.Min(delivery.AttemptNumber - 1, delays.Length - 1)] : 60;
            var nextRetryUtc = now.AddSeconds(Math.Max(1, delaySeconds));

            await UpdateAsync(delivery, s => s
                .SetProperty(d => d.Status, OutboundDeliveryStatus.Retrying)
                .SetProperty(d => d.NextRetryUtc, nextRetryUtc)
                .SetProperty(d => d.ResponseStatusCode, statusCode)
                .SetProperty(d => d.DurationMs, durationMs)
                .SetProperty(d => d.ErrorMessage, error));
            logger.LogWarning(
                "UCP webhook {EventType} for order {InvoiceId} failed on attempt {Attempt} ({Error}); next attempt at {NextRetryUtc}",
                delivery.Topic, delivery.EntityId, delivery.AttemptNumber, error, nextRetryUtc);
            return;
        }

        await UpdateAsync(delivery, s => s
            .SetProperty(d => d.Status, error == null ? OutboundDeliveryStatus.Succeeded : OutboundDeliveryStatus.Abandoned)
            .SetProperty(d => d.DateCompleted, now)
            .SetProperty(d => d.ResponseStatusCode, statusCode)
            .SetProperty(d => d.DurationMs, durationMs)
            .SetProperty(d => d.ErrorMessage, error));

        if (error == null)
        {
            logger.LogInformation(
                "Sent UCP webhook {EventType} for order {InvoiceId} (Status: {StatusCode}, Attempt: {Attempt})",
                delivery.Topic, delivery.EntityId, statusCode, delivery.AttemptNumber);
        }
        else
        {
            logger.LogError(
                "UCP webhook {EventType} for order {InvoiceId} was given up after attempt {Attempt}: {Error}",
                delivery.Topic, delivery.EntityId, delivery.AttemptNumber, error);
        }

        await PublishFinishedAsync(delivery, statusCode, error);
    }

    private Task PublishFinishedAsync(OutboundDelivery delivery, int? statusCode, string? error) =>
        notificationPublisher.PublishAsync(
            new ProtocolWebhookSentNotification(
                delivery.RequestBody ?? string.Empty,
                delivery.TargetUrl ?? string.Empty,
                delivery.Topic,
                ProtocolAliases.Ucp,
                error == null,
                statusCode,
                error),
            CancellationToken.None);

    private static string? Truncate(string? error) =>
        error?.Length > MaxErrorMessageLength ? error[..MaxErrorMessageLength] : error;

    /// <summary>
    /// Records the outcome of this attempt. Never cancelled, and ignored when the row has moved on.
    /// </summary>
    private async Task UpdateAsync(
        OutboundDelivery delivery,
        Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<OutboundDelivery>> setters)
    {
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync(async db =>
                await db.OutboundDeliveries
                    .Where(d => d.Id == delivery.Id &&
                                d.Status == OutboundDeliveryStatus.Sending &&
                                d.AttemptNumber == delivery.AttemptNumber)
                    .ExecuteUpdateAsync(setters, CancellationToken.None));
            scope.Complete();
        }, logger, $"Recording the result of UCP webhook {delivery.Id}", CancellationToken.None);
    }

    private async Task<(UcpSettings Ucp, string PublicBaseUrl)> GetSettingsAsync(CancellationToken ct)
    {
        // When the store settings cannot be read the attempt fails and is retried; it must not go out with other settings.
        var runtime = storeSettingsService == null ? null : await storeSettingsService.GetRuntimeSettingsAsync(ct);
        return (
            UcpOrderWebhookHandler.BuildEffectiveUcpSettings(runtime, protocolSettings.Value),
            UcpOrderWebhookHandler.ResolvePublicBaseUrl(runtime, protocolSettings.Value, merchelloSettings.Value));
    }
}
