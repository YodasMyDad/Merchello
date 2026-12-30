using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Dtos;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Reviews;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Service for sending and managing email deliveries.
/// </summary>
public class EmailService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IEmailConfigurationService configurationService,
    IEmailTokenResolver tokenResolver,
    IEmailAttachmentResolver attachmentResolver,
    IEmailAttachmentStorageService attachmentStorageService,
    IEmailTemplateRenderer templateRenderer,
    IEmailSender emailSender,
    ISampleNotificationFactory sampleNotificationFactory,
    IOptions<EmailSettings> emailSettings,
    IOptions<MerchelloSettings> merchelloSettings,
    ILogger<EmailService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IOptionsMonitor<GlobalSettings>? globalSettings = null,
    ICatalogLocalizationService? catalogLocalizationService = null,
    IStoreContext? storeContext = null,
    IMjmlCompiler? mjmlCompiler = null,
    IDataProtectionProvider? dataProtectionProvider = null,
    IReviewProviderManager? reviewProviderManager = null,
    ICustomEmailCopyRenderer? customEmailCopyRenderer = null,
    IServiceScopeFactory? serviceScopeFactory = null,
    IHttpContextAccessor? httpContextAccessor = null) : IEmailService
{
    public const string RedactedBodyPlaceholder = "[Redacted after delivery for security]";

    private const string ProtectedBodyPrefix = "dp::email::v1::";
    private const string ListUnsubscribeUrlExtendedDataKey = "listUnsubscribeUrl";
    private const int SendingRecoveryGraceSeconds = 600;
    private const int MaxErrorMessageLength = 2000;
    private const int MaxRecipientsLength = 2000;
    private const int MaxSubjectLength = 500;
    private const int MaxFromLength = 500;

    private const string NotConfiguredMessage = "Umbraco SMTP is not configured (Umbraco:CMS:Global:Smtp).";

    /// <summary>How long an email waits for a mail server. After that it fails like any other email.</summary>
    private static readonly TimeSpan MaxWaitForMailServer = TimeSpan.FromDays(7);
    private static readonly TimeSpan MailServerCheckInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a caller waits for a send, unless its request already has a limit.
    /// </summary>
    internal TimeSpan InlineDeliveryTimeout { get; set; } = InlineDeliveryBudget.DefaultLimit;

    private static readonly HashSet<string> SensitiveBodyTopics = new(StringComparer.OrdinalIgnoreCase)
    {
        Constants.EmailTopics.CustomerPasswordReset,
        Constants.EmailTopics.CustomerMarketingConfirmation,
        Constants.EmailTopics.CustomerAccountActivation,
        Constants.EmailTopics.DigitalProductDelivered,
        Constants.EmailTopics.CheckoutAbandoned,
        Constants.EmailTopics.CheckoutAbandonedFirst,
        Constants.EmailTopics.CheckoutAbandonedReminder,
        Constants.EmailTopics.CheckoutAbandonedFinal,
        Constants.EmailTopics.GiftCardDelivered,
        Constants.EmailTopics.GiftCardExpiring,
        Constants.EmailTopics.ReturnRefunded,
        Constants.EmailTopics.DraftOrderPaymentLink,
        Constants.EmailTopics.ReviewRequest,
        Constants.EmailTopics.ReviewReminder,
        Constants.EmailTopics.InventoryBackInStock
    };

    internal static bool IsSensitiveBodyTopic(string? topic) =>
        !string.IsNullOrWhiteSpace(topic) && SensitiveBodyTopics.Contains(topic);

    /// <summary>
    /// Topics whose stored body is encrypted until it is sent and removed afterwards.
    /// </summary>
    internal static IReadOnlyCollection<string> SensitiveTopics => SensitiveBodyTopics;

    /// <summary>
    /// True when the stored body holds a secret, because of its topic or because its subject line uses one.
    /// </summary>
    internal static bool HasSensitiveBody(OutboundDelivery delivery) =>
        IsSensitiveBodyTopic(delivery.Topic) ||
        (delivery.EmailBody is { } body &&
         (body.StartsWith(ProtectedBodyPrefix, StringComparison.Ordinal) || EmailSecretTokens.CarriesSubject(body)));

    private readonly EmailSettings _settings = emailSettings.Value;
    private readonly StoreSettings _store = merchelloSettings.Value.Store;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly IDataProtector? _bodyProtector = dataProtectionProvider?.CreateProtector(
        "Merchello",
        "Email",
        "SensitiveBody");
    private static readonly MethodInfo ResolveTokensGenericMethod =
        typeof(IEmailTokenResolver).GetMethod(nameof(IEmailTokenResolver.ResolveTokens))
        ?? throw new InvalidOperationException("Could not locate ResolveTokens<TNotification> method");
    private static readonly MethodInfo ResolveTokenGenericMethod =
        typeof(IEmailTokenResolver).GetMethod(nameof(IEmailTokenResolver.ResolveToken))
        ?? throw new InvalidOperationException("Could not locate ResolveToken<TNotification> method");
    private static readonly Regex InlineTokenRegex = new(
        @"\{\{([a-zA-Z0-9_.]+)(?:\s*\|\s*([^}]+))?\}\}",
        RegexOptions.Compiled);
    private static readonly MethodInfo GenerateAttachmentsGenericMethod =
        typeof(IEmailAttachmentResolver).GetMethod(nameof(IEmailAttachmentResolver.GenerateAttachmentsAsync))
        ?? throw new InvalidOperationException("Could not locate GenerateAttachmentsAsync<TNotification> method");

    public Task<OutboundDelivery> QueueDeliveryAsync<TNotification>(
        EmailConfiguration config,
        TNotification notification,
        Guid? entityId = null,
        string? entityType = null,
        CancellationToken ct = default) where TNotification : MerchelloNotification =>
        QueueDeliveryAsync(
            config,
            notification,
            new QueueEmailDeliveryOptions
            {
                EntityId = entityId,
                EntityType = entityType
            },
            ct);

    public Task<OutboundDelivery> QueueDeliveryAsync<TNotification>(
        EmailConfiguration config,
        TNotification notification,
        Guid? entityId,
        string? entityType,
        string? toOverride,
        bool suppressReviewAfs,
        CancellationToken ct = default) where TNotification : MerchelloNotification =>
        QueueDeliveryAsync(
            config,
            notification,
            new QueueEmailDeliveryOptions
            {
                EntityId = entityId,
                EntityType = entityType,
                ToOverride = toOverride,
                SuppressReviewAfs = suppressReviewAfs
            },
            ct);

    public async Task<OutboundDelivery> QueueDeliveryAsync<TNotification>(
        EmailConfiguration config,
        TNotification notification,
        QueueEmailDeliveryOptions options,
        CancellationToken ct = default) where TNotification : MerchelloNotification
    {
        ArgumentNullException.ThrowIfNull(options);

        var context = await CreateRuntimeEmailContextAsync(config, notification, ct);
        var hasToOverride = !string.IsNullOrWhiteSpace(options.ToOverride);
        var resolved = await ResolveEmailFieldsAsync(
            config,
            context,
            toOverride: hasToOverride ? options.ToOverride!.Trim() : null,
            includeCcBcc: !hasToOverride,
            ct: ct);

        // Validate recipient email(s), subject, and optional Cc/Bcc/ReplyTo upfront so broken expressions fail immediately
        var validationError = ValidateEmailFields(resolved);

        // Render the template only when recipients are valid (skip when empty plain-text body mode is requested)
        string? body = null;
        string? failureError = validationError;
        var useEmptyPlainTextBody = options.UseEmptyPlainTextBody;
        if (failureError == null)
        {
            if (useEmptyPlainTextBody)
            {
                body = string.Empty;
            }
            else
            {
                try
                {
                    body = await RenderTemplateRuntimeAsync(config, context, ct, resolved.Subject);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to render email template {TemplatePath}", config.TemplatePath);
                    failureError = $"Template render failed: {ex.Message}";
                }
            }
        }

        // Enrich order/shipment emails with Automatic Feedback Service (e.g., Trustpilot AFS BCC + JSON-LD) when active
        var effectiveBcc = resolved.Bcc;
        if (failureError == null && !useEmptyPlainTextBody && !options.SuppressReviewAfs && reviewProviderManager != null)
        {
            (effectiveBcc, body) = await TryApplyReviewProviderAfsAsync(notification, effectiveBcc, body, ct);
        }

        // Generate delivery ID upfront so we can use it for attachment storage
        var deliveryId = GuidExtensions.NewSequentialGuid;

        // Generate and/or attach files - save to temp files
        var requestedAdditionalAttachments = options.AdditionalAttachments is { Count: > 0 }
            ? options.AdditionalAttachments
            : null;
        var hasAttachmentsToProcess = config.AttachmentAliases.Count > 0 || requestedAdditionalAttachments != null;

        List<StoredAttachmentReference>? storedAttachments = null;
        List<string> failedAttachments = [];
        if (hasAttachmentsToProcess && failureError == null)
        {
            try
            {
                var combinedAttachments = new List<EmailAttachmentResult>();
                long totalSizeBytes = 0;

                if (config.AttachmentAliases.Count > 0)
                {
                    var generatedAttachments = await GenerateAttachmentResultsRuntimeAsync(config, context, ct);
                    foreach (var generated in generatedAttachments)
                    {
                        combinedAttachments.Add(generated);
                        totalSizeBytes += generated.Content.Length;
                    }

                    if (generatedAttachments is GeneratedEmailAttachments { FailedNames: var failedNames })
                    {
                        failedAttachments.AddRange(failedNames);
                    }
                }

                if (requestedAdditionalAttachments != null)
                {
                    var effectiveSettings = await GetEffectiveEmailSettingsAsync(ct);
                    var maxSingleBytes = effectiveSettings.MaxAttachmentSizeBytes > 0
                        ? effectiveSettings.MaxAttachmentSizeBytes
                        : _settings.MaxAttachmentSizeBytes;
                    var maxTotalBytes = effectiveSettings.MaxTotalAttachmentSizeBytes > 0
                        ? effectiveSettings.MaxTotalAttachmentSizeBytes
                        : _settings.MaxTotalAttachmentSizeBytes;

                    foreach (var additional in requestedAdditionalAttachments)
                    {
                        if (additional == null)
                        {
                            if (options.FailOnAttachmentError)
                            {
                                throw new InvalidOperationException("Email attachment entry cannot be null.");
                            }

                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(additional.FileName))
                        {
                            if (options.FailOnAttachmentError)
                            {
                                throw new InvalidOperationException("Email attachment filename cannot be empty.");
                            }

                            continue;
                        }

                        var size = additional.Content?.LongLength ?? 0;
                        if (size > maxSingleBytes)
                        {
                            if (options.FailOnAttachmentError)
                            {
                                throw new InvalidOperationException(
                                    $"Attachment '{additional.FileName}' exceeds maximum size limit ({size} bytes > {maxSingleBytes} bytes).");
                            }

                            failedAttachments.Add(additional.FileName);
                            logger.LogWarning(
                                "Attachment {FileName} exceeds size limit ({Size} bytes > {Limit} bytes), skipping",
                                additional.FileName, size, maxSingleBytes);
                            continue;
                        }

                        if (totalSizeBytes + size > maxTotalBytes)
                        {
                            if (options.FailOnAttachmentError)
                            {
                                throw new InvalidOperationException(
                                    $"Attachment '{additional.FileName}' exceeds maximum total attachment size limit ({totalSizeBytes} + {size} > {maxTotalBytes} bytes).");
                            }

                            failedAttachments.Add(additional.FileName);
                            logger.LogWarning(
                                "Attachment {FileName} would exceed total size limit ({CurrentTotal} + {Size} > {Limit} bytes), skipping",
                                additional.FileName, totalSizeBytes, size, maxTotalBytes);
                            continue;
                        }

                        totalSizeBytes += size;
                        combinedAttachments.Add(additional);
                    }
                }

                if (combinedAttachments.Count > 0)
                {
                    storedAttachments = await SaveAttachmentResultsAsync(deliveryId, combinedAttachments, ct);

                    logger.LogDebug(
                        "Saved {Count} attachments to temp storage for email configuration {ConfigurationId}",
                        storedAttachments.Count, config.Id);
                }

                if (options.FailOnAttachmentError &&
                    requestedAdditionalAttachments != null &&
                    (storedAttachments == null || storedAttachments.Count == 0))
                {
                    throw new InvalidOperationException("Required email attachments were not stored.");
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to generate or store attachments for email configuration {ConfigurationId}", config.Id);
                attachmentStorageService.DeleteDeliveryAttachments(deliveryId);
                storedAttachments = null;
                failedAttachments =
                [
                    .. config.AttachmentAliases.Select(alias => attachmentResolver.GetAttachment(alias)?.DisplayName ?? alias),
                    .. (requestedAdditionalAttachments ?? []).Where(a => !string.IsNullOrWhiteSpace(a?.FileName)).Select(a => a.FileName)
                ];

                if (options.FailOnAttachmentError)
                {
                    failureError = $"Attachment error: {ex.Message}";
                }
                // Otherwise continue without attachments - don't fail the email. The delivery says what is missing.
            }
        }

        var extendedData = new Dictionary<string, object>
        {
            ["cc"] = resolved.Cc ?? string.Empty,
            ["bcc"] = effectiveBcc ?? string.Empty
        };

        if (!string.IsNullOrWhiteSpace(resolved.ReplyTo))
        {
            extendedData["replyTo"] = resolved.ReplyTo;
        }

        if (GetNotificationUnsubscribeLink(notification) is { } rawUnsubscribe &&
            TryGetSafeUnsubscribeUrl(rawUnsubscribe) is { } safeUnsubscribeUrl)
        {
            extendedData[ListUnsubscribeUrlExtendedDataKey] = safeUnsubscribeUrl;
        }

        if (useEmptyPlainTextBody)
        {
            extendedData["allowEmptyBody"] = true;
            extendedData["isPlainText"] = true;
        }

        if (storedAttachments is { Count: > 0 } || failedAttachments.Count > 0)
        {
            // An attachment that could not be created is listed without a path, so that the delivery can say it is missing.
            extendedData["attachments"] = JsonSerializer.Serialize<IEnumerable<StoredAttachmentReference>>(
            [
                .. storedAttachments ?? [],
                .. failedAttachments.Select(name => new StoredAttachmentReference { StoragePath = string.Empty, FileName = name, ContentType = string.Empty })
            ]);
            extendedData["attachmentNames"] = (storedAttachments ?? []).Select(a => a.FileName).ToList();

            if (options.FailOnAttachmentError && storedAttachments is { Count: > 0 })
            {
                extendedData["requireAttachments"] = true;
            }
        }

        var now = DateTime.UtcNow;
        var isFailed = failureError != null;
        var isSubjectHidden = !string.Equals(resolved.StoredSubject, resolved.Subject, StringComparison.Ordinal);
        var storedBody = body;
        if (isSubjectHidden || IsSensitiveBodyTopic(config.Topic))
        {
            storedBody = isFailed
                ? RedactedBodyPlaceholder
                : ProtectSensitiveBody(isSubjectHidden ? EmailSecretTokens.AddSubject(resolved.Subject, body ?? string.Empty) : body ?? string.Empty);
        }

        var delivery = new OutboundDelivery
        {
            Id = deliveryId,
            StoreId = config.StoreId ?? storeContext?.GetStampStoreId(),
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = config.Id,
            Topic = config.Topic,
            EntityId = options.EntityId,
            EntityType = options.EntityType,
            Status = isFailed ? OutboundDeliveryStatus.Failed : OutboundDeliveryStatus.Pending,
            ErrorMessage = Truncate(failureError, MaxErrorMessageLength),
            EmailRecipients = Truncate(resolved.To, MaxRecipientsLength),
            EmailSubject = Truncate(resolved.StoredSubject, MaxSubjectLength),
            EmailFrom = Truncate(resolved.From, MaxFromLength),
            EmailBody = storedBody,
            DateCreated = now,
            DateCompleted = isFailed ? now : null,
            AttemptNumber = 0,
            ExtendedData = extendedData
        };

        try
        {
            await TransientDatabaseRetry.ExecuteAsync(async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    db.OutboundDeliveries.Add(delivery);
                    await db.SaveChangesAsync(ct);
                    return true;
                });
                scope.Complete();
            }, logger, $"store email delivery {deliveryId}", ct);
        }
        catch
        {
            if (storedAttachments is { Count: > 0 })
            {
                attachmentStorageService.DeleteDeliveryAttachments(deliveryId);
            }
            throw;
        }

        if (isFailed)
        {
            await configurationService.IncrementFailedCountAsync(config.Id, ct);
            logger.LogWarning(
                "Created failed email delivery {DeliveryId} for configuration {ConfigurationId}: {Error}",
                delivery.Id, config.Id, failureError);
        }
        else
        {
            logger.LogInformation(
                "Queued email delivery {DeliveryId} for configuration {ConfigurationId} to {Recipients}",
                delivery.Id, config.Id, resolved.To);
        }

        return delivery;
    }

    public async Task<bool> TryDeliverInlineAsync(Guid deliveryId, CancellationToken ct = default)
    {
        var delivery = InlineDelivery.Create<IEmailService>(
            OutboundDeliveryType.Email,
            deliveryId,
            this,
            worker => worker.DeliverAsync(deliveryId, CancellationToken.None),
            serviceScopeFactory,
            storeContext,
            logger);

        await InlineDeliveryQueue.SendOrDeferAsync(
            [delivery],
            InlineDeliveryBudget.ForCurrentRequest(httpContextAccessor, InlineDeliveryTimeout),
            ct);

        return delivery.HasSucceeded;
    }

    public async Task<bool> SendImmediateAsync<TNotification>(
        EmailConfiguration config,
        TNotification notification,
        CancellationToken ct = default) where TNotification : MerchelloNotification
    {
        var context = await CreateRuntimeEmailContextAsync(config, notification, ct);
        List<MemoryStream> attachmentStreams = [];

        try
        {
            var resolved = await ResolveEmailFieldsAsync(config, context, ct: ct);
            var recipientError = ValidateEmailFields(resolved);
            if (recipientError != null)
            {
                logger.LogWarning("Immediate email for configuration {ConfigurationId} failed validation: {Error}", config.Id, recipientError);
                await configurationService.IncrementFailedCountAsync(config.Id, ct);
                return false;
            }

            var body = await RenderTemplateRuntimeAsync(config, context, ct, resolved.Subject);

            IEnumerable<EmailMessageAttachment>? emailAttachments = null;
            if (config.AttachmentAliases.Count > 0)
            {
                try
                {
                    var attachmentResults = await GenerateAttachmentResultsRuntimeAsync(config, context, ct);
                    emailAttachments = ToEmailMessageAttachments(attachmentResults, attachmentStreams);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to generate attachments for immediate email configuration {ConfigurationId}, continuing without attachments",
                        config.Id);
                }
            }

            var message = new EmailMessage(
                resolved.From,
                SplitAddresses(resolved.To),
                SplitAddressesOrNull(resolved.Cc),
                SplitAddressesOrNull(resolved.Bcc),
                SplitAddressesOrNull(resolved.ReplyTo),
                resolved.Subject,
                body,
                true,
                emailAttachments);

            var unsubscribeUrl = GetNotificationUnsubscribeLink(notification) is { } immediateUnsubscribe
                ? TryGetSafeUnsubscribeUrl(immediateUnsubscribe)
                : null;
            using (MerchelloEmailHeadersContext.BeginScope(BuildUnsubscribeHeaders(unsubscribeUrl)))
            {
                await SendAsync(message, "MerchelloEmail");
            }

            await configurationService.IncrementSentCountAsync(config.Id, ct);

            logger.LogInformation(
                "Sent immediate email for configuration {ConfigurationId} to {Recipients}",
                config.Id, resolved.To);

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send immediate email for configuration {ConfigurationId}", config.Id);
            await configurationService.IncrementFailedCountAsync(config.Id, ct);
            return false;
        }
        finally
        {
            DisposeStreams(attachmentStreams);
        }
    }

    /// <summary>Umbraco drops an email without an error when it cannot send any.</summary>
    private Task SendAsync(EmailMessage message, string emailType) =>
        emailSender.CanSendRequiredEmail()
            ? emailSender.SendAsync(message, emailType, enableNotification: true, expires: null)
            : throw new InvalidOperationException(NotConfiguredMessage);

    /// <summary>
    /// Puts an email off while there is no mail server. That uses up no attempt, so the codes and links in the email are
    /// still there when the settings are repaired. False when the email is not due or has waited too long.
    /// </summary>
    private async Task<bool> TryWaitForMailServerAsync(Guid deliveryId)
    {
        var now = DateTime.UtcNow;
        var createdAfter = now - MaxWaitForMailServer;
        var isWaiting = await UpdateDeliveryAsync(
            deliveryId,
            query => query.Where(x =>
                x.DeliveryType == OutboundDeliveryType.Email &&
                x.DateCreated > createdAfter &&
                (x.Status == OutboundDeliveryStatus.Pending ||
                 (x.Status == OutboundDeliveryStatus.Retrying && (!x.NextRetryUtc.HasValue || x.NextRetryUtc <= now)))),
            s => s
                .SetProperty(x => x.Status, OutboundDeliveryStatus.Retrying)
                .SetProperty(x => x.NextRetryUtc, now + MailServerCheckInterval)
                .SetProperty(x => x.ErrorMessage, NotConfiguredMessage),
            removeBody: false);
        if (isWaiting)
        {
            logger.LogDebug("Email delivery {DeliveryId} waits: {Reason}", deliveryId, NotConfiguredMessage);
        }

        return isWaiting;
    }

    public async Task<bool> DeliverAsync(Guid deliveryId, CancellationToken ct = default)
    {
        if (!emailSender.CanSendRequiredEmail() && await TryWaitForMailServerAsync(deliveryId))
        {
            return false;
        }

        // Step 1: Atomically claim eligible delivery (Pending or due Retrying -> Sending) in a short DB scope
        var claimTime = DateTime.UtcNow;
        OutboundDelivery? delivery = null;
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var claimScope = efCoreScopeProvider.CreateScope();
            delivery = await claimScope.ExecuteWriteWithContextAsync(async db =>
            {
                var claimedRows = await db.OutboundDeliveries
                    .Where(x => x.Id == deliveryId &&
                                x.DeliveryType == OutboundDeliveryType.Email &&
                                (x.Status == OutboundDeliveryStatus.Pending ||
                                 (x.Status == OutboundDeliveryStatus.Retrying &&
                                  (!x.NextRetryUtc.HasValue || x.NextRetryUtc <= claimTime))))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Status, OutboundDeliveryStatus.Sending)
                        .SetProperty(x => x.AttemptNumber, x => x.AttemptNumber + 1)
                        .SetProperty(x => x.DateSent, claimTime), ct);

                if (claimedRows == 0)
                {
                    return null;
                }

                return await db.OutboundDeliveries
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == deliveryId, ct);
            });

            claimScope.Complete();
        }, logger, $"claim email delivery {deliveryId}", ct);

        if (delivery == null)
        {
            logger.LogDebug(
                "Email delivery {DeliveryId} was not claimed (not found, non-email, already sending/completed, or not yet due)",
                deliveryId);
            return false;
        }

        // Step 2: Perform attachment I/O and SMTP SendAsync OUTSIDE any EFCoreScope
        List<MemoryStream> attachmentStreams = [];
        var succeeded = false;
        int? durationMs = null;
        string? errorMessage = null;
        List<string> missingAttachments = [];

        try
        {
            var recipientError = ValidateRecipientAddresses(delivery.EmailRecipients);
            if (recipientError != null)
            {
                throw new InvalidOperationException(recipientError);
            }

            if (ValidateFromAddress(delivery.EmailFrom) is { } fromError)
            {
                throw new InvalidOperationException(fromError);
            }

            if (!string.IsNullOrEmpty(delivery.EmailSubject) &&
                (delivery.EmailSubject.Contains('\r') || delivery.EmailSubject.Contains('\n')))
            {
                throw new InvalidOperationException("Email subject contains invalid line break characters.");
            }

            var allowEmptyBody = GetExtendedDataBool(delivery.ExtendedData, "allowEmptyBody");
            var isPlainText = GetExtendedDataBool(delivery.ExtendedData, "isPlainText");
            var requireAttachments = GetExtendedDataBool(delivery.ExtendedData, "requireAttachments");

            string plainBody;
            if (allowEmptyBody)
            {
                if (string.Equals(delivery.EmailBody, RedactedBodyPlaceholder, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Email body has been redacted");
                }

                var rawBody = string.IsNullOrEmpty(delivery.EmailBody)
                    ? string.Empty
                    : UnprotectSensitiveBody(delivery.EmailBody);
                // Umbraco's EmailMessage constructor enforces body.Length > 0 (ArgumentIsNotNullOrEmpty).
                // Pass a single space with isBodyHtml: false so EmailSender sends a clean plain-text message.
                plainBody = string.IsNullOrEmpty(rawBody) ? " " : rawBody;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(delivery.EmailBody) ||
                    string.Equals(delivery.EmailBody, RedactedBodyPlaceholder, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Email body not rendered or has been redacted");
                }

                plainBody = UnprotectSensitiveBody(delivery.EmailBody);
                if (string.IsNullOrWhiteSpace(plainBody) ||
                    string.Equals(plainBody, RedactedBodyPlaceholder, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Email body not rendered or has been redacted");
                }
            }

            (var subject, plainBody) = EmailSecretTokens.TakeSubject(delivery.EmailSubject, plainBody);
            if (plainBody.Length == 0)
            {
                plainBody = " ";
            }

            var ccAddress = GetExtendedDataString(delivery.ExtendedData, "cc");
            var bccAddress = GetExtendedDataString(delivery.ExtendedData, "bcc");
            var replyToAddress = GetExtendedDataString(delivery.ExtendedData, "replyTo");

            if (ValidateOptionalAddresses(ccAddress, "CC") is { } ccError)
            {
                throw new InvalidOperationException(ccError);
            }

            if (ValidateOptionalAddresses(bccAddress, "BCC") is { } bccError)
            {
                throw new InvalidOperationException(bccError);
            }

            if (ValidateOptionalAddresses(replyToAddress, "Reply-To") is { } replyToError)
            {
                throw new InvalidOperationException(replyToError);
            }

            var unsubscribeUrl = TryGetSafeUnsubscribeUrl(
                GetExtendedDataString(delivery.ExtendedData, ListUnsubscribeUrlExtendedDataKey));

            // Load attachments from temp file storage
            var storedAttachments = GetStoredAttachments(delivery.ExtendedData);
            if (requireAttachments && storedAttachments.Count == 0)
            {
                throw new InvalidOperationException("Required email attachments metadata is missing.");
            }

            var loadedAttachments = new List<EmailMessageAttachment>();
            foreach (var attachment in storedAttachments)
            {
                if (attachment.StoragePath.Length == 0)
                {
                    missingAttachments.Add(attachment.FileName);
                    continue;
                }

                byte[]? content = null;
                try
                {
                    content = await attachmentStorageService.LoadAttachmentAsync(attachment.StoragePath, ct);
                }
                catch (Exception ex) when (!requireAttachments && !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Failed to load attachment {StoragePath} for delivery {DeliveryId}", attachment.StoragePath, deliveryId);
                }

                if (content != null)
                {
                    var stream = new MemoryStream(content);
                    attachmentStreams.Add(stream);
                    loadedAttachments.Add(new EmailMessageAttachment(stream, attachment.FileName));
                }
                else if (requireAttachments)
                {
                    throw new InvalidOperationException($"Required attachment file not found: {attachment.StoragePath}");
                }
                else
                {
                    missingAttachments.Add(attachment.FileName);
                }
            }

            IEnumerable<EmailMessageAttachment>? emailAttachments = loadedAttachments.Count > 0 ? loadedAttachments : null;

            var message = new EmailMessage(
                delivery.EmailFrom,
                SplitAddresses(delivery.EmailRecipients!),
                SplitAddressesOrNull(ccAddress),
                SplitAddressesOrNull(bccAddress),
                SplitAddressesOrNull(replyToAddress),
                subject,
                plainBody,
                !isPlainText,
                emailAttachments);

            var startTime = DateTime.UtcNow;
            using (MerchelloEmailHeadersContext.BeginScope(BuildUnsubscribeHeaders(unsubscribeUrl)))
            {
                await SendAsync(message, "MerchelloEmail");
            }
            durationMs = (int)(DateTime.UtcNow - startTime).TotalMilliseconds;
            succeeded = true;
        }
        catch (Exception ex)
        {
            errorMessage = Truncate(ex.Message, MaxErrorMessageLength);
            logger.LogWarning(ex, "Email delivery {DeliveryId} attempt {Attempt} encountered an error", deliveryId, delivery.AttemptNumber);
        }
        finally
        {
            DisposeStreams(attachmentStreams);
        }

        // Step 3: Record the result. Never cancelled, so a row is not left in Sending and a sent email is not sent again.
        var completedAt = DateTime.UtcNow;
        if (succeeded)
        {
            if (missingAttachments.Count > 0)
            {
                errorMessage = Truncate(
                    $"Sent without attachment(s): {string.Join(", ", missingAttachments)}. The file could not be created or is no longer stored.",
                    MaxErrorMessageLength);
                logger.LogWarning("Email delivery {DeliveryId} was sent without {Count} stored attachment(s)", deliveryId, missingAttachments.Count);
            }

            var recorded = await UpdateDeliveryAsync(
                deliveryId,
                query => query.Where(x => x.Status != OutboundDeliveryStatus.Succeeded),
                s => s
                    .SetProperty(x => x.Status, OutboundDeliveryStatus.Succeeded)
                    .SetProperty(x => x.DateCompleted, completedAt)
                    .SetProperty(x => x.DurationMs, durationMs ?? 0)
                    .SetProperty(x => x.ResponseStatusCode, 200)
                    .SetProperty(x => x.ErrorMessage, errorMessage)
                    .SetProperty(x => x.NextRetryUtc, (DateTime?)null),
                removeBody: HasSensitiveBody(delivery));

            attachmentStorageService.DeleteDeliveryAttachments(deliveryId);
            if (recorded)
            {
                await CountResultAsync(delivery, succeeded: true);
            }

            logger.LogInformation(
                "Delivered email {DeliveryId} to {Recipients}",
                deliveryId, delivery.EmailRecipients);

            return true;
        }

        var effectiveSettings = await GetEffectiveEmailSettingsAsync(CancellationToken.None);
        var maxRetries = Math.Max(1, effectiveSettings.MaxRetries);

        if (delivery.AttemptNumber < maxRetries)
        {
            var retryDelays = effectiveSettings.RetryDelaysSeconds;
            var delaySeconds = retryDelays is { Length: > 0 }
                ? retryDelays[Math.Min(Math.Max(0, delivery.AttemptNumber - 1), retryDelays.Length - 1)]
                : 60;
            var nextRetryUtc = completedAt.AddSeconds(Math.Max(1, delaySeconds));

            await UpdateDeliveryAsync(
                deliveryId,
                IsStillThisAttempt,
                s => s
                    .SetProperty(x => x.Status, OutboundDeliveryStatus.Retrying)
                    .SetProperty(x => x.NextRetryUtc, nextRetryUtc)
                    .SetProperty(x => x.ErrorMessage, errorMessage),
                removeBody: false);

            logger.LogWarning(
                "Email delivery {DeliveryId} failed (attempt {Attempt}/{MaxAttempts}), will retry at {NextRetry}",
                deliveryId, delivery.AttemptNumber, maxRetries, nextRetryUtc);
            return false;
        }

        var failed = await UpdateDeliveryAsync(
            deliveryId,
            IsStillThisAttempt,
            s => s
                .SetProperty(x => x.Status, OutboundDeliveryStatus.Failed)
                .SetProperty(x => x.DateCompleted, completedAt)
                .SetProperty(x => x.NextRetryUtc, (DateTime?)null)
                .SetProperty(x => x.ErrorMessage, errorMessage),
            removeBody: HasSensitiveBody(delivery));
        if (failed)
        {
            DeleteAttachmentsUnlessRetryable(deliveryId, HasSensitiveBody(delivery));
            await CountResultAsync(delivery, succeeded: false);
        }

        logger.LogError(
            "Email delivery {DeliveryId} failed permanently after {Attempts} attempts: {Error}",
            deliveryId, delivery.AttemptNumber, errorMessage);
        return false;

        // A failure that arrives late must not overwrite a newer attempt or its result.
        IQueryable<OutboundDelivery> IsStillThisAttempt(IQueryable<OutboundDelivery> query) =>
            query.Where(x => x.Status == OutboundDeliveryStatus.Sending && x.AttemptNumber == delivery.AttemptNumber);
    }

    private async Task<bool> UpdateDeliveryAsync(
        Guid deliveryId,
        Func<IQueryable<OutboundDelivery>, IQueryable<OutboundDelivery>> onlyWhen,
        Action<UpdateSettersBuilder<OutboundDelivery>> setters,
        bool removeBody)
    {
        // The email is already out: when the save loses to another write, only the save is done again.
        var updated = 0;
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            updated = await scope.ExecuteWriteWithContextAsync(async db =>
                await onlyWhen(db.OutboundDeliveries.Where(x => x.Id == deliveryId))
                    .ExecuteUpdateAsync(s =>
                    {
                        setters(s);
                        if (removeBody)
                        {
                            s.SetProperty(x => x.EmailBody, RedactedBodyPlaceholder);
                        }
                    }, CancellationToken.None));
            scope.Complete();
        }, logger, $"Recording the result of email delivery {deliveryId}", CancellationToken.None);
        return updated > 0;
    }

    /// <summary>
    /// Staff can retry a failed email, so its files are kept until <see cref="EmailAttachmentCleanupJob"/> removes them.
    /// An email whose body was removed cannot be retried.
    /// </summary>
    private void DeleteAttachmentsUnlessRetryable(Guid deliveryId, bool isBodyRemoved)
    {
        if (isBodyRemoved)
        {
            attachmentStorageService.DeleteDeliveryAttachments(deliveryId);
        }
    }

    private async Task CountResultAsync(OutboundDelivery delivery, bool succeeded)
    {
        try
        {
            await TransientDatabaseRetry.ExecuteAsync(
                () => succeeded
                    ? configurationService.IncrementSentCountAsync(delivery.ConfigurationId, CancellationToken.None)
                    : configurationService.IncrementFailedCountAsync(delivery.ConfigurationId, CancellationToken.None),
                logger,
                $"count result for email config {delivery.ConfigurationId}",
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to count the result of email delivery {DeliveryId} for configuration {ConfigurationId}", delivery.Id, delivery.ConfigurationId);
        }
    }

    public async Task<string> RenderTemplateAsync<TNotification>(
        string templatePath,
        EmailModel<TNotification> model,
        CancellationToken ct = default) where TNotification : MerchelloNotification
    {
        return await templateRenderer.RenderAsync(templatePath, model, ct);
    }

    public async Task<EmailSendTestResultDto> SendTestEmailAsync(
        Guid configurationId,
        string testRecipient,
        CancellationToken ct = default)
    {
        var result = new EmailSendTestResultDto { Recipient = testRecipient };

        var loaded = await LoadSampleContextAsync(configurationId, ct);
        if (loaded.Error != null || loaded.Config == null || loaded.Context == null)
        {
            result.ErrorMessage = loaded.Error ?? "Failed to load email configuration";
            return result;
        }
        var config = loaded.Config;
        var context = loaded.Context;
        List<MemoryStream> attachmentStreams = [];

        try
        {
            var resolved = await ResolveEmailFieldsAsync(
                config,
                context,
                toOverride: testRecipient,
                includeCcBcc: false,
                subjectPrefix: "[TEST] ",
                ct: ct);

            var validationError = ValidateEmailFields(resolved);
            if (validationError != null)
            {
                result.ErrorMessage = validationError;
                return result;
            }

            var body = await RenderTemplateRuntimeAsync(config, context, ct, resolved.Subject);

            IEnumerable<EmailMessageAttachment>? emailAttachments = null;
            if (config.AttachmentAliases.Count > 0)
            {
                try
                {
                    var attachmentResults = await GenerateAttachmentResultsRuntimeAsync(config, context, ct);
                    emailAttachments = ToEmailMessageAttachments(attachmentResults, attachmentStreams);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to generate attachments for test email, continuing without attachments");
                }
            }

            var message = new EmailMessage(
                resolved.From,
                SplitAddresses(resolved.To),
                null,
                null,
                SplitAddressesOrNull(resolved.ReplyTo),
                resolved.Subject,
                body,
                true,
                emailAttachments);

            await SendAsync(message, "MerchelloEmailTest");

            result.Success = true;
            logger.LogInformation("Sent test email for configuration {ConfigurationId} to {Recipient}",
                configurationId, testRecipient);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send test email for configuration {ConfigurationId}", configurationId);
            result.ErrorMessage = ex.Message;
        }
        finally
        {
            DisposeStreams(attachmentStreams);
        }

        return result;
    }

    public async Task<EmailPreviewDto> PreviewAsync(Guid configurationId, CancellationToken ct = default)
    {
        var loaded = await LoadSampleContextAsync(configurationId, ct);
        if (loaded.Error != null || loaded.Config == null || loaded.Context == null)
        {
            return new EmailPreviewDto
            {
                ErrorMessage = loaded.Error ?? "Failed to load email configuration"
            };
        }

        return await RenderPreviewCoreAsync(loaded.Config, loaded.Context, ct);
    }

    public async Task<EmailPreviewDto> PreviewDraftAsync(
        PreviewEmailDraftParameters parameters,
        CancellationToken ct = default)
    {
        var fieldLengthErrors = ValidatePreviewDraftFieldLimits(parameters);
        if (fieldLengthErrors.Count > 0)
        {
            return new EmailPreviewDto
            {
                ErrorMessage = string.Join(" ", fieldLengthErrors)
            };
        }

        var sampleNotification = sampleNotificationFactory.CreateSampleNotification(parameters.Topic);
        if (sampleNotification == null)
        {
            return new EmailPreviewDto
            {
                ErrorMessage = $"Cannot create sample notification for topic: {parameters.Topic}"
            };
        }

        var draftConfig = new EmailConfiguration
        {
            Id = Guid.Empty,
            Name = "Draft Preview",
            Topic = parameters.Topic,
            TemplatePath = parameters.TemplatePath,
            ToExpression = parameters.ToExpression,
            SubjectExpression = parameters.SubjectExpression,
            CcExpression = parameters.CcExpression,
            BccExpression = parameters.BccExpression,
            FromExpression = parameters.FromExpression,
            ReplyToExpression = parameters.ReplyToExpression,
            AttachmentAliases = parameters.AttachmentAliases ?? [],
            UseCustomCopy = parameters.UseCustomCopy,
            HeadingExpression = parameters.HeadingExpression,
            BodyContent = parameters.BodyContent,
            CtaLabelExpression = parameters.CtaLabelExpression,
            CtaUrlExpression = parameters.CtaUrlExpression,
            FooterCopyExpression = parameters.FooterCopyExpression,
            IncludeOrderSummary = parameters.IncludeOrderSummary
        };

        var context = await CreateRuntimeEmailContextAsync(draftConfig, sampleNotification, ct);
        return await RenderPreviewCoreAsync(draftConfig, context, ct);
    }

    private static List<string> ValidatePreviewDraftFieldLimits(PreviewEmailDraftParameters parameters)
    {
        List<string> errors = [];

        EmailConfigurationService.ValidateCustomCopyFieldLimits(
            parameters.HeadingExpression,
            parameters.BodyContent,
            parameters.CtaLabelExpression,
            parameters.CtaUrlExpression,
            parameters.FooterCopyExpression,
            errors.Add);

        if (parameters.SubjectExpression != null && parameters.SubjectExpression.Length > MaxSubjectLength)
        {
            errors.Add($"Subject expression must be {MaxSubjectLength} characters or fewer.");
        }

        if (parameters.ToExpression != null && parameters.ToExpression.Length > MaxRecipientsLength)
        {
            errors.Add($"To expression must be {MaxRecipientsLength} characters or fewer.");
        }

        if (parameters.CcExpression != null && parameters.CcExpression.Length > MaxRecipientsLength)
        {
            errors.Add($"CC expression must be {MaxRecipientsLength} characters or fewer.");
        }

        if (parameters.BccExpression != null && parameters.BccExpression.Length > MaxRecipientsLength)
        {
            errors.Add($"BCC expression must be {MaxRecipientsLength} characters or fewer.");
        }

        if (parameters.FromExpression != null && parameters.FromExpression.Length > MaxFromLength)
        {
            errors.Add($"From expression must be {MaxFromLength} characters or fewer.");
        }

        if (parameters.ReplyToExpression != null && parameters.ReplyToExpression.Length > MaxFromLength)
        {
            errors.Add($"Reply-To expression must be {MaxFromLength} characters or fewer.");
        }

        return errors;
    }

    public async Task<EmailDeliveryPageDto> GetDeliveriesAsync(
        EmailDeliveryQueryParameters parameters,
        CancellationToken ct = default)
    {
        var clampedPage = Math.Max(1, parameters.Page);
        var clampedPageSize = Math.Clamp(parameters.PageSize, 1, 200);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.OutboundDeliveries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .Where(d => d.DeliveryType == OutboundDeliveryType.Email);

            if (parameters.ConfigurationId.HasValue)
            {
                query = query.Where(d => d.ConfigurationId == parameters.ConfigurationId.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Topic))
            {
                query = query.Where(d => d.Topic == parameters.Topic);
            }

            if (parameters.Status.HasValue)
            {
                query = query.Where(d => d.Status == parameters.Status.Value);
            }
            else if (parameters.Statuses is { Count: > 0 })
            {
                query = query.Where(d => parameters.Statuses.Contains(d.Status));
            }

            var totalCount = await query.CountAsync(ct);

            var deliveries = await query
                .OrderByDescending(d => d.DateCreated)
                .Skip((clampedPage - 1) * clampedPageSize)
                .Take(clampedPageSize)
                .ToListAsync(ct);

            var configIds = deliveries.Select(d => d.ConfigurationId).Distinct().ToList();
            var configNames = configIds.Count > 0
                ? await db.EmailConfigurations
                    .AsNoTracking()
                    .Where(c => configIds.Contains(c.Id))
                    .ToDictionaryAsync(c => c.Id, c => c.Name, ct)
                : [];

            var items = deliveries
                .Select(d => MapToDeliveryDto(d, configNames.GetValueOrDefault(d.ConfigurationId)))
                .ToList();

            return new EmailDeliveryPageDto(items, totalCount, clampedPage, clampedPageSize);
        });
        scope.Complete();

        return result;
    }

    public async Task<EmailDeliveryDetailDto?> GetDeliveryDetailAsync(Guid deliveryId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var detail = await scope.ExecuteWithContextAsync(async db =>
        {
            var delivery = await db.OutboundDeliveries
                .AsNoTracking()
                .ApplyStoreScope(storeContext, d => d.StoreId)
                .FirstOrDefaultAsync(
                    d => d.Id == deliveryId && d.DeliveryType == OutboundDeliveryType.Email,
                    ct);

            if (delivery == null)
            {
                return null;
            }

            var configName = await db.EmailConfigurations
                .AsNoTracking()
                .Where(c => c.Id == delivery.ConfigurationId)
                .Select(c => c.Name)
                .FirstOrDefaultAsync(ct);

            return MapToDeliveryDetailDto(delivery, configName);
        });
        scope.Complete();

        return detail;
    }

    public async Task<IReadOnlyDictionary<Guid, Guid>> GetActiveDeliveriesAsync(
        string topic,
        Guid entityId,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var deliveries = await scope.ExecuteWithContextAsync(async db =>
            await db.OutboundDeliveries
                .AsNoTracking()
                .Where(d => d.EntityId == entityId &&
                            d.Topic == topic &&
                            d.DeliveryType == OutboundDeliveryType.Email &&
                            d.Status != OutboundDeliveryStatus.Failed &&
                            d.Status != OutboundDeliveryStatus.Abandoned)
                .Select(d => new { d.ConfigurationId, d.Id, d.DateCreated })
                .ToListAsync(ct));
        scope.Complete();

        return deliveries
            .GroupBy(d => d.ConfigurationId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.DateCreated).First().Id);
    }

    public async Task<CrudResult<EmailDeliveryDto>> RetryDeliveryAsync(Guid deliveryId, CancellationToken ct = default)
    {
        var result = new CrudResult<EmailDeliveryDto>();

        OutboundDelivery? existing;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            existing = await scope.ExecuteWithContextAsync(async db =>
                await db.OutboundDeliveries
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .FirstOrDefaultAsync(d => d.Id == deliveryId && d.DeliveryType == OutboundDeliveryType.Email, ct));
            scope.Complete();
        }

        if (GetRetryBlocker(existing) is { } blocker)
        {
            result.AddErrorMessage(blocker);
            return result;
        }

        bool reset;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            // Only when nothing else picked the row up since it was read.
            reset = await scope.ExecuteWriteWithContextAsync(async db =>
                await db.OutboundDeliveries
                    .ApplyStoreScope(storeContext, d => d.StoreId)
                    .Where(d => d.Id == deliveryId &&
                                d.DeliveryType == OutboundDeliveryType.Email &&
                                d.Status == existing!.Status &&
                                d.AttemptNumber == existing.AttemptNumber)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(d => d.Status, OutboundDeliveryStatus.Pending)
                        .SetProperty(d => d.NextRetryUtc, (DateTime?)null)
                        .SetProperty(d => d.DateCompleted, (DateTime?)null)
                        .SetProperty(d => d.ErrorMessage, (string?)null)
                        .SetProperty(d => d.AttemptNumber, 0), ct) > 0);
            scope.Complete();
        }

        if (!reset)
        {
            result.AddErrorMessage("Delivery is currently being sent.");
            return result;
        }

        await TryDeliverInlineAsync(deliveryId, ct);

        var updated = await GetDeliveryDetailAsync(deliveryId, ct);
        if (updated != null)
        {
            result.ResultObject = updated;
        }

        return result;
    }

    private string? GetRetryBlocker(OutboundDelivery? delivery)
    {
        if (delivery == null)
        {
            return "Email delivery not found.";
        }

        if (delivery.Status == OutboundDeliveryStatus.Sending)
        {
            return "Delivery is currently being sent.";
        }

        if (delivery.EmailRecipients == ErasedDelivery.Content)
        {
            return $"Cannot retry this delivery. {ErasedDelivery.Reason}";
        }

        var allowEmptyBody = GetExtendedDataBool(delivery.ExtendedData, "allowEmptyBody");
        if ((!allowEmptyBody && string.IsNullOrWhiteSpace(delivery.EmailBody)) ||
            string.Equals(delivery.EmailBody, RedactedBodyPlaceholder, StringComparison.Ordinal))
        {
            return "Cannot retry this delivery because its email body was not rendered or has been redacted for security. Send the email again from the order, gift card or customer it belongs to.";
        }

        var missing = GetStoredAttachments(delivery.ExtendedData)
            .Where(a => a.StoragePath.Length > 0 && !attachmentStorageService.FileExists(a.StoragePath))
            .Select(a => a.FileName)
            .ToList();
        return missing.Count > 0
            ? $"Cannot retry this delivery because its attachments are no longer stored: {string.Join(", ", missing)}. Send the email again from the order it belongs to."
            : null;
    }

    public async Task ProcessPendingRetriesAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var staleSendingCutoff = now.AddSeconds(-SendingRecoveryGraceSeconds);
        var effectiveSettings = await GetEffectiveEmailSettingsAsync(ct);
        var maxRetries = Math.Max(1, effectiveSettings.MaxRetries);
        List<(Guid Id, Guid ConfigurationId, bool IsBodyRemoved)> permanentlyFailedStaleDeliveries = [];

        List<Guid> staleSendingIds = [];
        List<Guid> pendingDeliveryIds = [];
        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            (staleSendingIds, pendingDeliveryIds) = await scope.ExecuteWithContextAsync(async db =>
            {
                var rows = OutboundDeliveryRows.NotBeingWritten(db)
                    .ApplyStoreScope(storeContext, x => x.StoreId)
                    .Where(x => x.DeliveryType == OutboundDeliveryType.Email);

                var stale = await rows
                    .Where(x => x.Status == OutboundDeliveryStatus.Sending &&
                                x.DateSent.HasValue &&
                                x.DateSent.Value < staleSendingCutoff)
                    .OrderBy(x => x.DateCreated)
                    .Select(x => x.Id)
                    .Take(50)
                    .ToListAsync(ct);

                var pending = await rows
                    .Where(x => x.Status == OutboundDeliveryStatus.Pending ||
                                (x.Status == OutboundDeliveryStatus.Retrying && (!x.NextRetryUtc.HasValue || x.NextRetryUtc <= now)))
                    .OrderBy(x => x.DateCreated)
                    .Select(x => x.Id)
                    .Take(50)
                    .ToListAsync(ct);

                return (stale, pending);
            });
            scope.Complete();
        }, logger, "email pending retry discovery", ct);

        if (staleSendingIds.Count > 0)
        {
            await TransientDatabaseRetry.ExecuteAsync(async () =>
            {
                List<(Guid Id, Guid ConfigurationId, bool IsBodyRemoved)> attemptFailedStale = [];
                using var scope = efCoreScopeProvider.CreateScope();
                await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                {
                    var stale = db.OutboundDeliveries
                        .Where(x => staleSendingIds.Contains(x.Id) &&
                                    x.Status == OutboundDeliveryStatus.Sending &&
                                    x.DateSent.HasValue &&
                                    x.DateSent.Value < staleSendingCutoff);

                    // Recover stale Sending deliveries abandoned after a process crash/restart only if retries remain
                    var recoveredCount = await stale
                        .Where(x => x.AttemptNumber < maxRetries)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, OutboundDeliveryStatus.Retrying)
                            .SetProperty(x => x.NextRetryUtc, now)
                            .SetProperty(x => x.ErrorMessage, "Recovered stale sending delivery after worker interruption"), ct);

                    if (recoveredCount > 0)
                    {
                        logger.LogWarning("Recovered {Count} stale email delivery row(s) stuck in Sending state.", recoveredCount);
                    }

                    // Permanently fail stale Sending deliveries that have already reached MaxRetries so they cannot retry infinitely
                    var exhaustedStale = await stale.Where(x => x.AttemptNumber >= maxRetries).ToListAsync(ct);
                    if (exhaustedStale.Count > 0)
                    {
                        foreach (var row in exhaustedStale)
                        {
                            row.Status = OutboundDeliveryStatus.Failed;
                            row.DateCompleted = now;
                            row.NextRetryUtc = null;
                            row.ErrorMessage = "Delivery permanently failed after reaching maximum retry attempts following worker interruption";
                            var isBodyRemoved = HasSensitiveBody(row);
                            if (isBodyRemoved)
                            {
                                row.EmailBody = RedactedBodyPlaceholder;
                            }

                            attemptFailedStale.Add((row.Id, row.ConfigurationId, isBodyRemoved));
                        }

                        await db.SaveChangesAsync(ct);
                        logger.LogError(
                            "Permanently failed {Count} stale email delivery row(s) that exceeded maximum retry limit ({MaxRetries}).",
                            exhaustedStale.Count, maxRetries);
                    }

                    return true;
                });
                scope.Complete();
                permanentlyFailedStaleDeliveries = attemptFailedStale;
            }, logger, "stale email recovery", ct);

            // Claiming skips the ones that failed for good.
            pendingDeliveryIds = [.. staleSendingIds, .. pendingDeliveryIds];
        }

        foreach (var (failedDeliveryId, configurationId, isBodyRemoved) in permanentlyFailedStaleDeliveries)
        {
            DeleteAttachmentsUnlessRetryable(failedDeliveryId, isBodyRemoved);
            try
            {
                await Shared.Services.HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                    () => configurationService.IncrementFailedCountAsync(configurationId, ct),
                    logger,
                    $"increment stale failed count for email config {configurationId}",
                    ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to increment failed count for stale email delivery {DeliveryId}", failedDeliveryId);
            }
        }

        var passStarted = Stopwatch.GetTimestamp();
        foreach (var deliveryId in pendingDeliveryIds)
        {
            if (Stopwatch.GetElapsedTime(passStarted) >= OutboundDeliveryJob.MaxPassDuration)
            {
                logger.LogInformation("Pausing pending email deliveries so that other deliveries are not held up; the rest follow in the next run");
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
                logger.LogError(ex, "Error retrying email delivery {DeliveryId}", deliveryId);
            }
        }

        if (pendingDeliveryIds.Count > 0)
        {
            logger.LogInformation("Processed {Count} pending email deliveries", pendingDeliveryIds.Count);
        }
    }

    public EmailStoreContext GetStoreContext()
    {
        if (_storeSettingsService != null)
        {
            var runtime = _storeSettingsService.GetCachedOrReadRuntimeSettings();
            return BuildStoreContext(runtime.Merchello, runtime.Returns?.ReturnAddressOverride, runtime.Email);
        }

        return BuildStoreContext(merchelloSettings.Value, returnAddressOverride: null, emailConfig: _settings);
    }

    public EmailSmtpStatusDto GetSmtpStatus()
    {
        var global = globalSettings?.CurrentValue;
        if (global == null)
        {
            return new EmailSmtpStatusDto
            {
                IsConfigured = emailSender.CanSendRequiredEmail(),
                Message = "SMTP status unavailable."
            };
        }

        var smtp = global.Smtp;
        var isSmtpConfigured = global.IsSmtpServerConfigured || global.IsPickupDirectoryLocationConfigured;
        var canSend = emailSender.CanSendRequiredEmail();
        var deliveryMethod = smtp?.DeliveryMethod.ToString();

        return new EmailSmtpStatusDto
        {
            IsConfigured = canSend,
            Host = smtp?.Host,
            Port = smtp?.Port,
            FromAddress = smtp?.From,
            DeliveryMethod = deliveryMethod,
            Message = (canSend, isSmtpConfigured) switch
            {
                (false, _) => $"{NotConfiguredMessage} Emails wait up to {MaxWaitForMailServer.Days} days until SMTP or a pickup directory is configured in appsettings.json.",
                (true, false) => "This site sends emails its own way, without Umbraco SMTP settings.",
                _ when global.IsPickupDirectoryLocationConfigured && !global.IsSmtpServerConfigured =>
                    "Emails are configured to write to a local pickup directory.",
                _ => $"SMTP configured ({smtp?.Host}:{smtp?.Port})."
            }
        };
    }

    private async Task<EmailPreviewDto> RenderPreviewCoreAsync(
        EmailConfiguration config,
        RuntimeEmailContext context,
        CancellationToken ct)
    {
        var result = new EmailPreviewDto();

        try
        {
            var resolved = await ResolveEmailFieldsAsync(config, context, ct: ct);
            result.To = resolved.To;
            result.Cc = resolved.Cc;
            result.Bcc = resolved.Bcc;
            result.From = resolved.From ?? string.Empty;
            result.ReplyTo = resolved.ReplyTo;
            result.Subject = resolved.Subject;

            var recipientError = ValidateRecipientAddresses(resolved.To);
            if (recipientError != null)
            {
                result.Warnings.Add(recipientError);
            }

            if (ValidateFromAddress(resolved.From) is { } fromWarning)
            {
                result.Warnings.Add(fromWarning);
            }

            if (tokenResolver.HasUnresolvedTokens(resolved.Subject))
            {
                result.Warnings.Add("Subject line contains unresolved tokens.");
            }

            try
            {
                var (html, renderWarnings) = await RenderTemplateWithWarningsRuntimeAsync(config, context, resolved.Subject, ct);
                result.Body = html;
                foreach (var warning in renderWarnings)
                {
                    result.Warnings.Add(warning.StartsWith("MJML:", StringComparison.OrdinalIgnoreCase)
                        ? warning
                        : warning);
                }
            }
            catch (FileNotFoundException)
            {
                var encodedPath = WebUtility.HtmlEncode(config.TemplatePath);
                result.Warnings.Add($"Template not found: {config.TemplatePath}");
                result.Body = $"<p style='color: red;'>Template not found: {encodedPath}</p>";
            }
            catch (Exception ex)
            {
                var encodedError = WebUtility.HtmlEncode(ex.Message);
                result.Warnings.Add($"Template render error: {ex.Message}");
                result.Body = $"<p style='color: red;'>Template render error: {encodedError}</p>";
            }

            result.Success = true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to preview email for topic {Topic}", config.Topic);
            result.ErrorMessage = ex.Message;
        }

        return result;
    }

    private async Task<EmailStoreContext> GetStoreContextAsync(CancellationToken ct)
    {
        if (_storeSettingsService != null)
        {
            var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
            return BuildStoreContext(runtime.Merchello, runtime.Returns?.ReturnAddressOverride, runtime.Email);
        }

        return BuildStoreContext(merchelloSettings.Value, returnAddressOverride: null, emailConfig: _settings);
    }

    private EmailStoreContext BuildStoreContext(
        MerchelloSettings merchello,
        string? returnAddressOverride = null,
        EmailSettings? emailConfig = null)
    {
        var store = merchello.Store ?? _store;
        var effectiveEmail = emailConfig ?? _settings;
        var resolvedReturnAddress = !string.IsNullOrWhiteSpace(returnAddressOverride)
            ? returnAddressOverride.Trim()
            : (!string.IsNullOrWhiteSpace(store.Address) ? store.Address.Trim() : null);

        var effectiveLogoUrl = !string.IsNullOrWhiteSpace(effectiveEmail.HeaderLogoUrl)
            ? effectiveEmail.HeaderLogoUrl
            : store.LogoUrl;

        return new EmailStoreContext
        {
            Name = store.Name ?? string.Empty,
            Email = store.Email ?? string.Empty,
            LogoUrl = effectiveLogoUrl,
            WebsiteUrl = store.WebsiteUrl,
            Phone = store.Phone,
            Address = ParseStoreAddress(store.Address),
            ReturnAddress = resolvedReturnAddress,
            CurrencyCode = merchello.StoreCurrencyCode,
            CurrencySymbol = merchello.CurrencySymbol,
            HeaderBackgroundColor = effectiveEmail.HeaderBackgroundColor,
            LogoMaxWidth = effectiveEmail.LogoMaxWidth > 0 ? effectiveEmail.LogoMaxWidth : 150,
            FooterText = effectiveEmail.DefaultFooterText,
            SocialLinks = effectiveEmail.SocialLinks is { Count: > 0 }
                ? effectiveEmail.SocialLinks.Select(s => new EmailSocialLink
                {
                    Platform = s.Platform,
                    Label = s.Label,
                    Url = s.Url
                }).ToList()
                : []
        };
    }

    private static Address? ParseStoreAddress(string? rawAddress)
    {
        if (string.IsNullOrWhiteSpace(rawAddress))
        {
            return null;
        }

        var lines = rawAddress
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToArray();

        if (lines.Length == 0)
        {
            return null;
        }

        return new Address
        {
            AddressOne = string.Join(", ", lines)
        };
    }

    private async Task<RuntimeEmailContext> CreateRuntimeEmailContextAsync(
        EmailConfiguration config,
        MerchelloNotification notification,
        CancellationToken ct)
    {
        var storeContext = await GetStoreContextAsync(ct);
        return new RuntimeEmailContext
        {
            StoreContext = storeContext,
            NotificationType = notification.GetType(),
            EmailModel = CreateRuntimeEmailModel(notification, storeContext, config)
        };
    }

    private static object CreateRuntimeEmailModel(
        MerchelloNotification notification,
        EmailStoreContext storeContext,
        EmailConfiguration config)
    {
        var emailModelType = typeof(EmailModel<>).MakeGenericType(notification.GetType());
        var emailModel = Activator.CreateInstance(emailModelType)
            ?? throw new InvalidOperationException($"Failed to create EmailModel for {notification.GetType().Name}");
        emailModelType.GetProperty(nameof(EmailModel.Notification))!.SetValue(emailModel, notification);
        emailModelType.GetProperty(nameof(EmailModel.Store))!.SetValue(emailModel, storeContext);
        emailModelType.GetProperty(nameof(EmailModel.Configuration))!.SetValue(emailModel, config);
        return emailModel;
    }

    private async Task<ResolvedEmailFields> ResolveEmailFieldsAsync(
        EmailConfiguration config,
        RuntimeEmailContext context,
        string? toOverride = null,
        bool includeCcBcc = true,
        string? subjectPrefix = null,
        CancellationToken ct = default)
    {
        var to = toOverride ?? ResolveTokensRuntime(config.ToExpression, context.EmailModel, context.NotificationType);
        var cc = includeCcBcc && !string.IsNullOrWhiteSpace(config.CcExpression)
            ? ResolveTokensRuntime(config.CcExpression, context.EmailModel, context.NotificationType)
            : null;
        var bcc = includeCcBcc && !string.IsNullOrWhiteSpace(config.BccExpression)
            ? ResolveTokensRuntime(config.BccExpression, context.EmailModel, context.NotificationType)
            : null;
        var effectiveEmail = await GetEffectiveEmailSettingsAsync(ct);
        var from = ResolveFromAddress(config, context, effectiveEmail);
        var replyTo = ResolveReplyToAddress(config, context, effectiveEmail);
        var effectiveSubjectExpression = config.SubjectExpression;
        if (catalogLocalizationService != null && config.Id != Guid.Empty)
        {
            var targetCulture = ExtractNotificationCulture(context.EmailModel);
            if (!string.IsNullOrWhiteSpace(targetCulture))
            {
                var emailTranslation = await catalogLocalizationService.GetEmailTranslationAsync(config.Id, targetCulture, ct);
                if (!string.IsNullOrWhiteSpace(emailTranslation?.SubjectExpression))
                {
                    effectiveSubjectExpression = emailTranslation.SubjectExpression;
                }
            }
        }

        var subject = ResolveTokensRuntime(effectiveSubjectExpression, context.EmailModel, context.NotificationType);
        if (!string.IsNullOrWhiteSpace(subjectPrefix))
        {
            subject = $"{subjectPrefix}{subject}";
        }

        var storedSubjectExpression = EmailSecretTokens.Hide(effectiveSubjectExpression);
        return new ResolvedEmailFields
        {
            To = to,
            Cc = cc,
            Bcc = bcc,
            From = from,
            ReplyTo = replyTo,
            Subject = subject,
            StoredSubject = storedSubjectExpression == effectiveSubjectExpression
                ? subject
                : ResolveTokensRuntime(storedSubjectExpression, context.EmailModel, context.NotificationType)
        };
    }

    private string? ResolveFromAddress(
        EmailConfiguration config,
        RuntimeEmailContext context,
        EmailSettings effectiveEmail)
    {
        if (!string.IsNullOrWhiteSpace(config.FromExpression))
        {
            var resolved = ResolveTokensRuntime(config.FromExpression, context.EmailModel, context.NotificationType);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                // Return raw resolved value (including any unresolved tokens or CR/LF) so ValidateEmailFields
                // rejects malformed explicit From expressions rather than silently falling back to default.
                return resolved.Trim();
            }
        }

        var defaultAddress = !string.IsNullOrWhiteSpace(effectiveEmail.DefaultFromAddress)
            ? effectiveEmail.DefaultFromAddress.Trim()
            : !string.IsNullOrWhiteSpace(context.StoreContext.Email)
                ? context.StoreContext.Email.Trim()
                : null;

        if (string.IsNullOrWhiteSpace(defaultAddress))
        {
            return null;
        }

        if (defaultAddress.Contains('<') || string.IsNullOrWhiteSpace(effectiveEmail.DefaultFromName))
        {
            return defaultAddress;
        }

        var displayName = effectiveEmail.DefaultFromName.Replace("\r", " ").Replace("\n", " ").Trim();
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return defaultAddress;
        }

        try
        {
            return new MailAddress(defaultAddress, displayName).ToString();
        }
        catch
        {
            return defaultAddress;
        }
    }

    private string? ResolveReplyToAddress(
        EmailConfiguration config,
        RuntimeEmailContext context,
        EmailSettings effectiveEmail)
    {
        if (!string.IsNullOrWhiteSpace(config.ReplyToExpression))
        {
            var resolved = ResolveTokensRuntime(config.ReplyToExpression, context.EmailModel, context.NotificationType);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved.Trim();
            }
        }

        return !string.IsNullOrWhiteSpace(effectiveEmail.DefaultReplyToAddress)
            ? effectiveEmail.DefaultReplyToAddress.Trim()
            : null;
    }

    private string? ValidateEmailFields(ResolvedEmailFields resolved)
    {
        var recipientError = ValidateRecipientAddresses(resolved.To);
        if (recipientError != null)
        {
            return recipientError;
        }

        if (!string.IsNullOrEmpty(resolved.Subject))
        {
            if (tokenResolver.HasUnresolvedTokens(resolved.Subject))
            {
                return $"Email subject expression contains unresolved tokens: {resolved.StoredSubject}";
            }

            if (resolved.Subject.Contains('\r') || resolved.Subject.Contains('\n'))
            {
                return "Email subject contains invalid line break characters.";
            }
        }

        if (ValidateFromAddress(resolved.From) is { } fromError)
        {
            return fromError;
        }

        if (ValidateOptionalAddresses(resolved.Cc, "CC") is { } ccError)
        {
            return ccError;
        }

        if (ValidateOptionalAddresses(resolved.Bcc, "BCC") is { } bccError)
        {
            return bccError;
        }

        if (ValidateOptionalAddresses(resolved.ReplyTo, "Reply-To") is { } replyToError)
        {
            return replyToError;
        }

        return null;
    }

    private string? ValidateFromAddress(string? fromAddress)
    {
        if (string.IsNullOrWhiteSpace(fromAddress))
        {
            return null;
        }

        if (tokenResolver.HasUnresolvedTokens(fromAddress))
        {
            return $"From email expression contains unresolved tokens: {fromAddress}";
        }

        if (fromAddress.Contains('\r') || fromAddress.Contains('\n'))
        {
            return "From email address contains invalid line break characters.";
        }

        if (HasUnquotedAddressDelimiter(fromAddress) || !MailAddress.TryCreate(fromAddress, out _))
        {
            return $"Invalid From email address: {fromAddress}";
        }

        return null;
    }

    private static bool HasUnquotedAddressDelimiter(string value)
    {
        var inQuotes = false;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '\\' && inQuotes && i + 1 < value.Length)
            {
                i++;
                continue;
            }

            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes && ch is ',' or ';')
            {
                return true;
            }
        }

        return false;
    }

    private string? ValidateOptionalAddresses(string? addressesInput, string fieldLabel)
    {
        if (string.IsNullOrWhiteSpace(addressesInput))
        {
            return null;
        }

        if (tokenResolver.HasUnresolvedTokens(addressesInput))
        {
            return $"{fieldLabel} email expression contains unresolved tokens: {addressesInput}";
        }

        if (addressesInput.Contains('\r') || addressesInput.Contains('\n'))
        {
            return $"{fieldLabel} email address contains invalid line break characters.";
        }

        var addresses = SplitAddresses(addressesInput);
        foreach (var address in addresses)
        {
            if (address.Contains('\r') || address.Contains('\n') || !MailAddress.TryCreate(address, out _))
            {
                return $"Invalid {fieldLabel} email address: {address}";
            }
        }

        return null;
    }

    private string? ValidateRecipientAddresses(string? recipients)
    {
        if (string.IsNullOrWhiteSpace(recipients))
        {
            return "No recipient email address resolved.";
        }

        if (tokenResolver.HasUnresolvedTokens(recipients))
        {
            return $"Recipient email expression contains unresolved tokens: {recipients}";
        }

        var addresses = SplitAddresses(recipients);
        if (addresses.Length == 0)
        {
            return "No valid recipient email address resolved.";
        }

        foreach (var address in addresses)
        {
            if (address.Contains('\r') || address.Contains('\n') || !MailAddress.TryCreate(address, out _))
            {
                return $"Invalid recipient email address: {address}";
            }
        }

        return null;
    }

    private string ResolveTokensRuntime(string template, object emailModel, Type notificationType)
    {
        if (string.IsNullOrEmpty(template))
            return template;

        var method = ResolveTokensGenericMethod.MakeGenericMethod(notificationType);
        var resolved = method.Invoke(tokenResolver, [template, emailModel]) as string;
        return resolved ?? template;
    }

    private string ResolveTokensHtmlEncodedRuntime(string template, object emailModel, Type notificationType)
    {
        if (string.IsNullOrEmpty(template))
            return template;

        var method = ResolveTokenGenericMethod.MakeGenericMethod(notificationType);
        return InlineTokenRegex.Replace(template, match =>
        {
            var path = match.Groups[1].Value;
            var fallbackGroup = match.Groups[2];
            var value = method.Invoke(tokenResolver, [path, emailModel]) as string;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return WebUtility.HtmlEncode(value);
            }

            if (fallbackGroup.Success)
            {
                return WebUtility.HtmlEncode(fallbackGroup.Value.Trim());
            }

            return value != null ? WebUtility.HtmlEncode(value) : match.Value;
        });
    }

    private async Task<string> RenderTemplateRuntimeAsync(
        EmailConfiguration config,
        RuntimeEmailContext context,
        CancellationToken ct,
        string? resolvedSubject = null)
    {
        var (inlineBody, effectiveTemplatePath, hasLocalizedTemplateOverride) =
            await ResolveLocalizedTemplateAsync(config, context, ct);
        if (inlineBody != null)
        {
            return inlineBody;
        }

        if (config.UseCustomCopy && !hasLocalizedTemplateOverride)
        {
            var (html, _) = await RenderCustomCopyAsync(config, context, resolvedSubject, ct);
            return html;
        }

        return await templateRenderer.RenderAsync(effectiveTemplatePath, context.EmailModel, ct);
    }

    private async Task<(string Html, IReadOnlyList<string> Warnings)> RenderTemplateWithWarningsRuntimeAsync(
        EmailConfiguration config,
        RuntimeEmailContext context,
        string? resolvedSubject,
        CancellationToken ct)
    {
        var (inlineBody, effectiveTemplatePath, hasLocalizedTemplateOverride) =
            await ResolveLocalizedTemplateAsync(config, context, ct);
        if (inlineBody != null)
        {
            return (inlineBody, []);
        }

        if (config.UseCustomCopy && !hasLocalizedTemplateOverride)
        {
            return await RenderCustomCopyAsync(config, context, resolvedSubject, ct);
        }

        return await templateRenderer.RenderWithWarningsAsync(effectiveTemplatePath, context.EmailModel, ct);
    }

    private async Task<(string Html, IReadOnlyList<string> Warnings)> RenderCustomCopyAsync(
        EmailConfiguration config,
        RuntimeEmailContext context,
        string? resolvedSubject,
        CancellationToken ct)
    {
        var effectiveEmail = await GetEffectiveEmailSettingsAsync(ct);
        var renderer = customEmailCopyRenderer
            ?? (mjmlCompiler != null
                ? new CustomEmailCopyRenderer(tokenResolver, new EmailContentSanitizer(), mjmlCompiler)
                : null);
        if (renderer == null)
        {
            throw new InvalidOperationException("Custom email copy renderer is unavailable because IMjmlCompiler is not registered.");
        }

        var notification = context.EmailModel.GetType()
            .GetProperty(nameof(EmailModel.Notification))?
            .GetValue(context.EmailModel) as MerchelloNotification;
        var unsubscribeUrl = notification != null ? GetNotificationUnsubscribeLink(notification) : null;

        return renderer.Render(
            config,
            context.EmailModel,
            context.NotificationType,
            context.StoreContext,
            effectiveEmail.Theme ?? new EmailThemeSettings(),
            resolvedSubject,
            unsubscribeUrl);
    }

    private async Task<(string? InlineBody, string EffectiveTemplatePath, bool HasLocalizedTemplateOverride)> ResolveLocalizedTemplateAsync(
        EmailConfiguration config,
        RuntimeEmailContext context,
        CancellationToken ct)
    {
        var effectiveTemplatePath = config.TemplatePath;
        if (catalogLocalizationService != null && config.Id != Guid.Empty)
        {
            var targetCulture = ExtractNotificationCulture(context.EmailModel);
            if (!string.IsNullOrWhiteSpace(targetCulture))
            {
                var emailTranslation = await catalogLocalizationService.GetEmailTranslationAsync(config.Id, targetCulture, ct);
                if (!string.IsNullOrWhiteSpace(emailTranslation?.BodyTemplate))
                {
                    var renderedInline = ResolveTokensHtmlEncodedRuntime(
                        emailTranslation.BodyTemplate,
                        context.EmailModel,
                        context.NotificationType);

                    if (mjmlCompiler != null && mjmlCompiler.IsMjml(renderedInline))
                    {
                        var compileResult = mjmlCompiler.Compile(renderedInline);
                        if (!compileResult.Success)
                        {
                            throw new InvalidOperationException(
                                $"Localized MJML email template failed to compile: {string.Join("; ", compileResult.Errors)}");
                        }

                        return (compileResult.Html, effectiveTemplatePath, true);
                    }

                    return (renderedInline, effectiveTemplatePath, true);
                }

                if (!string.IsNullOrWhiteSpace(emailTranslation?.TemplatePath))
                {
                    effectiveTemplatePath = emailTranslation.TemplatePath;
                    return (null, effectiveTemplatePath, true);
                }
            }
        }

        return (null, effectiveTemplatePath, false);
    }

    private static string? ExtractNotificationCulture(object? emailModel)
    {
        var notification = emailModel as MerchelloNotification
            ?? emailModel?.GetType().GetProperty(nameof(EmailModel.Notification))?.GetValue(emailModel) as MerchelloNotification;
        if (notification == null)
        {
            return null;
        }

        var type = notification.GetType();
        foreach (var propName in new[] { "Culture", "PreferredCulture" })
        {
            if (type.GetProperty(propName)?.GetValue(notification) is string direct && !string.IsNullOrWhiteSpace(direct))
            {
                return direct.Trim();
            }
        }

        foreach (var nestedName in new[] { "Invoice", "Order", "Return", "AbandonedCheckout", "Basket", "Customer" })
        {
            var nested = type.GetProperty(nestedName)?.GetValue(notification);
            if (nested == null)
            {
                continue;
            }

            var nestedType = nested.GetType();
            if (nestedType.GetProperty("Culture")?.GetValue(nested) is string c && !string.IsNullOrWhiteSpace(c))
            {
                return c.Trim();
            }

            if (nestedType.GetProperty("PreferredCulture")?.GetValue(nested) is string pc && !string.IsNullOrWhiteSpace(pc))
            {
                return pc.Trim();
            }

            if (nestedType.GetProperty("Invoice")?.GetValue(nested) is { } orderInvoice &&
                orderInvoice.GetType().GetProperty("Culture")?.GetValue(orderInvoice) is string ic &&
                !string.IsNullOrWhiteSpace(ic))
            {
                return ic.Trim();
            }
        }

        var uiCulture = CultureInfo.CurrentUICulture.Name;
        return string.IsNullOrWhiteSpace(uiCulture) ? null : uiCulture;
    }

    private async Task<IReadOnlyList<EmailAttachmentResult>> GenerateAttachmentResultsRuntimeAsync(
        EmailConfiguration config,
        RuntimeEmailContext context,
        CancellationToken ct)
    {
        if (config.AttachmentAliases.Count == 0)
        {
            return [];
        }

        var method = GenerateAttachmentsGenericMethod.MakeGenericMethod(context.NotificationType);
        var task = (Task)method.Invoke(attachmentResolver, [context.EmailModel, config.AttachmentAliases, ct])!;
        await task;

        var resultProperty = task.GetType().GetProperty("Result")
            ?? throw new InvalidOperationException("Could not access attachment generation result");
        var attachmentResults = resultProperty.GetValue(task) as IReadOnlyList<EmailAttachmentResult>;

        return attachmentResults ?? [];
    }

    private async Task<List<StoredAttachmentReference>> SaveAttachmentResultsAsync(
        Guid deliveryId,
        IReadOnlyList<EmailAttachmentResult> attachmentResults,
        CancellationToken ct)
    {
        var attachmentRefs = new List<StoredAttachmentReference>(attachmentResults.Count);
        foreach (var attachmentResult in attachmentResults)
        {
            var reference = await attachmentStorageService.SaveAttachmentAsync(
                deliveryId, attachmentResult, ct)
                ?? throw new InvalidOperationException(
                    $"Attachment storage returned null reference for '{attachmentResult.FileName}'.");
            attachmentRefs.Add(reference);
        }

        return attachmentRefs;
    }

    private static IEnumerable<EmailMessageAttachment>? ToEmailMessageAttachments(
        IReadOnlyList<EmailAttachmentResult> attachmentResults,
        List<MemoryStream> streamsToDispose)
    {
        if (attachmentResults.Count == 0)
        {
            return null;
        }

        var attachments = new List<EmailMessageAttachment>(attachmentResults.Count);
        foreach (var attachment in attachmentResults)
        {
            var stream = new MemoryStream(attachment.Content);
            streamsToDispose.Add(stream);
            attachments.Add(new EmailMessageAttachment(stream, attachment.FileName));
        }

        return attachments;
    }

    private static void DisposeStreams(List<MemoryStream> streams)
    {
        foreach (var stream in streams)
        {
            try
            {
                stream.Dispose();
            }
            catch
            {
                // Ignore disposal errors
            }
        }
        streams.Clear();
    }

    private static string[] SplitAddresses(string addresses)
    {
        return addresses.Split([',', ';'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string[]? SplitAddressesOrNull(string? addresses)
    {
        if (string.IsNullOrWhiteSpace(addresses))
        {
            return null;
        }

        return SplitAddresses(addresses);
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength];
    }

    private static string? GetExtendedDataString(Dictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var val) || val == null)
        {
            return null;
        }

        var str = val.UnwrapJsonElement()?.ToString();
        return string.IsNullOrWhiteSpace(str) ? null : str;
    }

    private static bool GetExtendedDataBool(Dictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var val) || val == null)
        {
            return false;
        }

        var unwrapped = val.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s => bool.TryParse(s, out var parsed) && parsed,
            _ => false
        };
    }

    private List<StoredAttachmentReference> GetStoredAttachments(Dictionary<string, object> extendedData)
    {
        var json = GetExtendedDataString(extendedData, "attachments");
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<StoredAttachmentReference>>(json) ?? [];
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Stored attachment list could not be read");
            return [];
        }
    }

    private static List<string> ExtractAttachmentNames(Dictionary<string, object> extendedData)
    {
        if (extendedData.TryGetValue("attachmentNames", out var namesObj) && namesObj != null)
        {
            if (namesObj is JsonElement { ValueKind: JsonValueKind.Array } arr)
            {
                return arr.EnumerateArray()
                    .Select(e => e.GetString())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Cast<string>()
                    .ToList();
            }

            if (namesObj is IEnumerable<string> strings)
            {
                return strings.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            }
        }

        var attachmentsJson = GetExtendedDataString(extendedData, "attachments");
        if (!string.IsNullOrWhiteSpace(attachmentsJson))
        {
            try
            {
                var refs = JsonSerializer.Deserialize<List<StoredAttachmentReference>>(attachmentsJson);
                if (refs is { Count: > 0 })
                {
                    return refs.Select(r => r.FileName).ToList();
                }
            }
            catch (JsonException)
            {
                // Ignore malformed metadata
            }
        }

        return [];
    }

    private static EmailDeliveryDto MapToDeliveryDto(OutboundDelivery delivery, string? configurationName)
    {
        var attachmentNames = ExtractAttachmentNames(delivery.ExtendedData);
        return new EmailDeliveryDto
        {
            Id = delivery.Id,
            ConfigurationId = delivery.ConfigurationId,
            ConfigurationName = configurationName,
            Topic = delivery.Topic,
            EntityId = delivery.EntityId,
            EntityType = delivery.EntityType,
            Status = delivery.Status,
            StatusDisplay = delivery.Status.ToString(),
            StatusCssClass = delivery.Status switch
            {
                OutboundDeliveryStatus.Succeeded => "badge-positive",
                OutboundDeliveryStatus.Pending or OutboundDeliveryStatus.Sending => "badge-info",
                OutboundDeliveryStatus.Retrying => "badge-warning",
                OutboundDeliveryStatus.Failed or OutboundDeliveryStatus.Abandoned => "badge-danger",
                _ => "badge-default"
            },
            EmailRecipients = delivery.EmailRecipients,
            EmailSubject = delivery.EmailSubject,
            EmailFrom = delivery.EmailFrom,
            ErrorMessage = delivery.ErrorMessage,
            DateCreated = delivery.DateCreated,
            DateSent = delivery.DateSent,
            DateCompleted = delivery.DateCompleted,
            NextRetryUtc = delivery.NextRetryUtc,
            DurationMs = delivery.DurationMs,
            AttemptNumber = delivery.AttemptNumber,
            AttachmentCount = attachmentNames.Count
        };
    }

    private string ProtectSensitiveBody(string body)
    {
        if (_bodyProtector == null || string.IsNullOrEmpty(body) || body.StartsWith(ProtectedBodyPrefix, StringComparison.Ordinal))
        {
            return body;
        }

        return ProtectedBodyPrefix + _bodyProtector.Protect(body);
    }

    private string UnprotectSensitiveBody(string storedBody)
    {
        if (string.IsNullOrEmpty(storedBody) || !storedBody.StartsWith(ProtectedBodyPrefix, StringComparison.Ordinal))
        {
            return storedBody;
        }

        if (_bodyProtector == null)
        {
            throw new InvalidOperationException("Cannot decrypt protected email body because IDataProtectionProvider is unavailable.");
        }

        return _bodyProtector.Unprotect(storedBody[ProtectedBodyPrefix.Length..]);
    }

    private static string? TryGetSafeUnsubscribeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        if (trimmed.Contains('\r') || trimmed.Contains('\n') || trimmed.Contains('<') || trimmed.Contains('>'))
        {
            return null;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        return uri.AbsoluteUri;
    }

    private static IReadOnlyDictionary<string, string>? BuildUnsubscribeHeaders(string? safeUnsubscribeUrl)
    {
        if (string.IsNullOrWhiteSpace(safeUnsubscribeUrl))
        {
            return null;
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["List-Unsubscribe"] = $"<{safeUnsubscribeUrl}>",
            ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click"
        };
    }

    private static EmailDeliveryDetailDto MapToDeliveryDetailDto(OutboundDelivery delivery, string? configurationName)
    {
        var baseDto = MapToDeliveryDto(delivery, configurationName);
        var attachmentNames = ExtractAttachmentNames(delivery.ExtendedData);
        var isBodyRedacted = HasSensitiveBody(delivery) ||
                             string.Equals(delivery.EmailBody, RedactedBodyPlaceholder, StringComparison.Ordinal);

        return new EmailDeliveryDetailDto
        {
            Id = baseDto.Id,
            ConfigurationId = baseDto.ConfigurationId,
            ConfigurationName = baseDto.ConfigurationName,
            Topic = baseDto.Topic,
            EntityId = baseDto.EntityId,
            EntityType = baseDto.EntityType,
            Status = baseDto.Status,
            StatusDisplay = baseDto.StatusDisplay,
            StatusCssClass = baseDto.StatusCssClass,
            EmailRecipients = baseDto.EmailRecipients,
            EmailSubject = baseDto.EmailSubject,
            EmailFrom = baseDto.EmailFrom,
            ErrorMessage = baseDto.ErrorMessage,
            DateCreated = baseDto.DateCreated,
            DateSent = baseDto.DateSent,
            DateCompleted = baseDto.DateCompleted,
            NextRetryUtc = baseDto.NextRetryUtc,
            DurationMs = baseDto.DurationMs,
            AttemptNumber = baseDto.AttemptNumber,
            AttachmentCount = attachmentNames.Count,
            EmailBody = isBodyRedacted ? RedactedBodyPlaceholder : delivery.EmailBody,
            Cc = GetExtendedDataString(delivery.ExtendedData, "cc"),
            Bcc = GetExtendedDataString(delivery.ExtendedData, "bcc"),
            ReplyTo = GetExtendedDataString(delivery.ExtendedData, "replyTo"),
            AttachmentNames = attachmentNames,
            IsBodyRedacted = isBodyRedacted
        };
    }

    private async Task<(EmailConfiguration? Config, RuntimeEmailContext? Context, string? Error)> LoadSampleContextAsync(
        Guid configurationId,
        CancellationToken ct)
    {
        var config = await configurationService.GetByIdAsync(configurationId, ct);
        if (config == null)
        {
            return (null, null, "Email configuration not found");
        }

        var sampleNotification = sampleNotificationFactory.CreateSampleNotification(config.Topic);
        if (sampleNotification == null)
        {
            return (config, null, $"Cannot create sample notification for topic: {config.Topic}");
        }

        var context = await CreateRuntimeEmailContextAsync(config, sampleNotification, ct);
        return (config, context, null);
    }

    private async Task<EmailSettings> GetEffectiveEmailSettingsAsync(CancellationToken ct)
    {
        return _storeSettingsService == null
            ? _settings
            : (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Email;
    }

    private async Task<MerchelloSettings> GetEffectiveMerchelloSettingsAsync(CancellationToken ct)
    {
        return _storeSettingsService == null
            ? merchelloSettings.Value
            : (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello;
    }

    private MerchelloSettings GetEffectiveMerchelloSettingsSync()
    {
        return _storeSettingsService?.GetCachedOrReadRuntimeSettings().Merchello ?? merchelloSettings.Value;
    }

    private static string? GetNotificationUnsubscribeLink(MerchelloNotification notification) => notification switch
    {
        CheckoutAbandonedNotificationBase abandoned => abandoned.UnsubscribeLink,
        ReviewInvitationEmailNotification reviewInvitation => reviewInvitation.UnsubscribeUrl,
        Notifications.Inventory.BackInStockNotification backInStock => backInStock.UnsubscribeUrl,
        _ => null
    };

    private async Task<(string? Bcc, string? Body)> TryApplyReviewProviderAfsAsync(
        MerchelloNotification notification,
        string? existingBcc,
        string? body,
        CancellationToken ct)
    {
        if (reviewProviderManager == null)
        {
            return (existingBcc, body);
        }

        string? referenceId = null;
        string? recipientName = null;
        string? recipientEmail = null;
        Guid? entityStoreId = null;
        List<ReviewInvitationProductItem> items = [];

        if (notification is InvoiceSavedNotification invoiceSaved)
        {
            var inv = invoiceSaved.Invoice;
            if (inv.IsCancelled || inv.IsDeleted ||
                string.Equals(inv.Source?.Type, Constants.InvoiceSources.Import, StringComparison.OrdinalIgnoreCase))
            {
                return (existingBcc, body);
            }

            entityStoreId = inv.StoreId;
            referenceId = string.IsNullOrWhiteSpace(inv.InvoiceNumber) ? inv.Id.ToString("N") : inv.InvoiceNumber;
            recipientName = inv.BillingAddress?.Name ?? "Customer";
            recipientEmail = inv.BillingAddress?.Email;
            foreach (var li in (inv.Orders ?? []).SelectMany(o => o.LineItems ?? []))
            {
                if (li.LineItemType == Accounting.Models.LineItemType.Product)
                {
                    items.Add(new ReviewInvitationProductItem
                    {
                        ProductRootId = li.ProductId ?? Guid.Empty,
                        ProductId = li.ProductId,
                        ProductName = li.Name ?? "Product",
                        Sku = li.Sku
                    });
                }
            }
        }
        else if (notification is ShipmentStatusChangedNotification shipmentChanged &&
                 shipmentChanged.NewStatus == Shipping.Models.ShipmentStatus.Shipped)
        {
            entityStoreId = shipmentChanged.Shipment.Order?.Invoice?.StoreId;
            referenceId = shipmentChanged.Shipment.TrackingNumber ?? shipmentChanged.Shipment.Id.ToString("N");
            recipientName = shipmentChanged.Shipment.Address?.Name ?? "Customer";
            recipientEmail = shipmentChanged.Shipment.Address?.Email;
        }
        else
        {
            return (existingBcc, body);
        }

        if (string.IsNullOrWhiteSpace(recipientEmail))
        {
            return (existingBcc, body);
        }

        try
        {
            (Guid Id, string StoreKey, bool IsDefault)? resolvedStore = null;
            if (storeContext != null &&
                (entityStoreId.HasValue || storeContext.IsAllStoresScope))
            {
                using var storeLookupScope = efCoreScopeProvider.CreateScope();
                resolvedStore = await storeLookupScope.ExecuteWithContextAsync(async db =>
                {
                    if (entityStoreId.HasValue && entityStoreId.Value != Guid.Empty)
                    {
                        var matched = await db.MerchelloStores
                            .AsNoTracking()
                            .Where(s => s.Id == entityStoreId.Value)
                            .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                            .FirstOrDefaultAsync(ct);
                        return matched != null ? (matched.Id, matched.StoreKey, matched.IsDefault) : ((Guid, string, bool)?)null;
                    }

                    var defaultStore = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.IsDefault)
                        .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                        .FirstOrDefaultAsync(ct);
                    return defaultStore != null ? (defaultStore.Id, defaultStore.StoreKey, defaultStore.IsDefault) : ((Guid, string, bool)?)null;
                });
                storeLookupScope.Complete();
            }

            using var afsStoreScope = resolvedStore.HasValue && storeContext != null
                ? storeContext.BeginScope(
                    resolvedStore.Value.Id,
                    resolvedStore.Value.StoreKey,
                    resolvedStore.Value.IsDefault,
                    isMultiStoreActive: !resolvedStore.Value.IsDefault)
                : null;

            var activeProvider = await reviewProviderManager.GetActiveProviderAsync(ct);
            var afsBcc = activeProvider?.Provider.GetAfsBccAddress();
            if (string.IsNullOrWhiteSpace(afsBcc) || ValidateOptionalAddresses(afsBcc, "BCC") != null)
            {
                return (existingBcc, body);
            }

            var mergedBcc = string.IsNullOrWhiteSpace(existingBcc)
                ? afsBcc
                : $"{existingBcc},{afsBcc}";

            var effectiveBody = body;
            var snippet = activeProvider!.Provider.BuildAfsEmailSnippet(
                referenceId ?? string.Empty,
                recipientName ?? "Customer",
                recipientEmail,
                items);

            if (!string.IsNullOrWhiteSpace(snippet) && !string.IsNullOrWhiteSpace(effectiveBody))
            {
                var bodyCloseIdx = effectiveBody.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
                effectiveBody = bodyCloseIdx >= 0
                    ? effectiveBody.Insert(bodyCloseIdx, snippet)
                    : effectiveBody + snippet;
            }

            return (mergedBcc, effectiveBody);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed applying review provider AFS enrichment to email.");
            return (existingBcc, body);
        }
    }
}
