using System.Net.Mail;
using System.Reflection;
using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Dtos;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
    IMerchelloStoreSettingsService? storeSettingsService = null) : IEmailService
{
    private readonly EmailSettings _settings = emailSettings.Value;
    private readonly StoreSettings _store = merchelloSettings.Value.Store;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private static readonly MethodInfo ResolveTokensGenericMethod =
        typeof(IEmailTokenResolver).GetMethod(nameof(IEmailTokenResolver.ResolveTokens))
        ?? throw new InvalidOperationException("Could not locate ResolveTokens<TNotification> method");
    private static readonly MethodInfo GenerateAttachmentsGenericMethod =
        typeof(IEmailAttachmentResolver).GetMethod(nameof(IEmailAttachmentResolver.GenerateAttachmentsAsync))
        ?? throw new InvalidOperationException("Could not locate GenerateAttachmentsAsync<TNotification> method");

    public async Task<OutboundDelivery> QueueDeliveryAsync<TNotification>(
        EmailConfiguration config,
        TNotification notification,
        Guid? entityId = null,
        string? entityType = null,
        CancellationToken ct = default) where TNotification : MerchelloNotification
    {
        var context = await CreateRuntimeEmailContextAsync(config, notification, ct);
        var resolved = await ResolveEmailFieldsAsync(config, context, ct: ct);

        // Render the template
        string? body = null;
        string? templateError = null;
        try
        {
            body = await RenderTemplateRuntimeAsync(config, context, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to render email template {TemplatePath}", config.TemplatePath);
            templateError = $"Template render failed: {ex.Message}";
        }

        // Generate delivery ID upfront so we can use it for attachment storage
        var deliveryId = GuidExtensions.NewSequentialGuid;

        // Generate attachments if configured - save to temp files
        List<StoredAttachmentReference>? storedAttachments = null;
        if (config.AttachmentAliases.Count > 0 && templateError == null)
        {
            try
            {
                var attachmentResults = await GenerateAttachmentResultsRuntimeAsync(config, context, ct);

                if (attachmentResults.Count > 0)
                {
                    storedAttachments = await SaveAttachmentResultsAsync(deliveryId, attachmentResults, ct);

                    logger.LogDebug(
                        "Saved {Count} attachments to temp storage for email configuration {ConfigurationId}",
                        storedAttachments.Count, config.Id);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to generate attachments for email configuration {ConfigurationId}", config.Id);
                // Clean up any partially saved attachments
                attachmentStorageService.DeleteDeliveryAttachments(deliveryId);
                // Continue without attachments - don't fail the email
            }
        }

        // Create the delivery record - mark as failed if template couldn't render
        var extendedData = new Dictionary<string, object>
        {
            ["cc"] = resolved.Cc ?? string.Empty,
            ["bcc"] = resolved.Bcc ?? string.Empty
        };

        if (storedAttachments != null && storedAttachments.Count > 0)
        {
            extendedData["attachments"] = JsonSerializer.Serialize(storedAttachments);
        }

        var delivery = new OutboundDelivery
        {
            Id = deliveryId,
            DeliveryType = OutboundDeliveryType.Email,
            ConfigurationId = config.Id,
            Topic = config.Topic,
            EntityId = entityId,
            EntityType = entityType,
            Status = templateError != null ? OutboundDeliveryStatus.Failed : OutboundDeliveryStatus.Pending,
            ErrorMessage = templateError,
            EmailRecipients = resolved.To,
            EmailSubject = resolved.Subject,
            EmailFrom = resolved.From,
            EmailBody = body,
            DateCreated = DateTime.UtcNow,
            AttemptNumber = 0,
            ExtendedData = extendedData
        };

        try
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                db.OutboundDeliveries.Add(delivery);
                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
        }
        catch
        {
            // Clean up any stored temp attachment files if DB persistence fails
            if (storedAttachments is { Count: > 0 })
            {
                attachmentStorageService.DeleteDeliveryAttachments(deliveryId);
            }
            throw;
        }

        if (templateError != null)
        {
            logger.LogWarning(
                "Created failed email delivery {DeliveryId} for configuration {ConfigurationId}: {Error}",
                delivery.Id, config.Id, templateError);
        }
        else
        {
            logger.LogInformation(
                "Queued email delivery {DeliveryId} for configuration {ConfigurationId} to {Recipients}",
                delivery.Id, config.Id, resolved.To);
        }

        return delivery;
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

            // Render the template
            var body = await RenderTemplateRuntimeAsync(config, context, ct);

            // Generate attachments if configured
            IEnumerable<EmailMessageAttachment>? emailAttachments = null;
            if (config.AttachmentAliases.Count > 0)
            {
                try
                {
                    var attachmentResults = await GenerateAttachmentResultsRuntimeAsync(config, context, ct);
                    emailAttachments = ToEmailMessageAttachments(attachmentResults, attachmentStreams);

                    if (attachmentResults.Count > 0)
                    {
                        logger.LogDebug("Generated {Count} attachments for immediate email", attachmentResults.Count);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "Failed to generate attachments for immediate email configuration {ConfigurationId}, continuing without attachments",
                        config.Id);
                }
            }

            // Send the email
            var message = new EmailMessage(
                resolved.From,
                SplitAddresses(resolved.To),
                SplitAddressesOrNull(resolved.Cc),
                SplitAddressesOrNull(resolved.Bcc),
                null, // replyTo
                resolved.Subject,
                body,
                true, // isBodyHtml
                emailAttachments
            );

            await emailSender.SendAsync(message, "MerchelloEmail", enableNotification: true, expires: null);

            // Update configuration stats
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

    public async Task<bool> DeliverAsync(Guid deliveryId, CancellationToken ct = default)
    {
        // Step 1: Atomically claim eligible delivery (Pending or due Retrying -> Sending) in a short DB scope
        OutboundDelivery? delivery;
        var claimTime = DateTime.UtcNow;

        using (var claimScope = efCoreScopeProvider.CreateScope())
        {
            var claimedRows = await claimScope.ExecuteWithContextAsync(async db =>
                await db.OutboundDeliveries
                    .Where(x => x.Id == deliveryId &&
                                x.DeliveryType == OutboundDeliveryType.Email &&
                                (x.Status == OutboundDeliveryStatus.Pending ||
                                 (x.Status == OutboundDeliveryStatus.Retrying &&
                                  (!x.NextRetryUtc.HasValue || x.NextRetryUtc <= claimTime))))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Status, OutboundDeliveryStatus.Sending)
                        .SetProperty(x => x.AttemptNumber, x => x.AttemptNumber + 1)
                        .SetProperty(x => x.DateSent, claimTime), ct));

            if (claimedRows == 0)
            {
                claimScope.Complete();
                logger.LogDebug(
                    "Email delivery {DeliveryId} was not claimed (not found, non-email, already sending/completed, or not yet due)",
                    deliveryId);
                return false;
            }

            delivery = await claimScope.ExecuteWithContextAsync(async db =>
                await db.OutboundDeliveries
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == deliveryId, ct));

            claimScope.Complete();
        }

        if (delivery == null)
        {
            return false;
        }

        // Step 2: Perform attachment I/O and SMTP SendAsync OUTSIDE any EFCoreScope
        List<MemoryStream> attachmentStreams = [];
        var succeeded = false;
        int? durationMs = null;
        string? errorMessage = null;

        try
        {
            if (string.IsNullOrWhiteSpace(delivery.EmailRecipients))
            {
                throw new InvalidOperationException("Email recipients not set");
            }

            if (string.IsNullOrWhiteSpace(delivery.EmailBody))
            {
                throw new InvalidOperationException("Email body not rendered");
            }

            var ccAddress = delivery.ExtendedData.TryGetValue("cc", out var cc)
                ? cc.UnwrapJsonElement()?.ToString()
                : null;
            var bccAddress = delivery.ExtendedData.TryGetValue("bcc", out var bcc)
                ? bcc.UnwrapJsonElement()?.ToString()
                : null;

            // Load attachments from temp file storage
            IEnumerable<EmailMessageAttachment>? emailAttachments = null;
            var attachmentsStr = delivery.ExtendedData.TryGetValue("attachments", out var attachmentsJson)
                ? attachmentsJson.UnwrapJsonElement()?.ToString()
                : null;
            if (!string.IsNullOrWhiteSpace(attachmentsStr))
            {
                try
                {
                    var attachmentRefs = JsonSerializer.Deserialize<List<StoredAttachmentReference>>(attachmentsStr);
                    if (attachmentRefs != null && attachmentRefs.Count > 0)
                    {
                        var loadedAttachments = new List<EmailMessageAttachment>();
                        foreach (var attachment in attachmentRefs)
                        {
                            var content = await attachmentStorageService.LoadAttachmentAsync(
                                attachment.StoragePath, ct);
                            if (content != null)
                            {
                                var stream = new MemoryStream(content);
                                attachmentStreams.Add(stream);
                                loadedAttachments.Add(new EmailMessageAttachment(stream, attachment.FileName));
                            }
                            else
                            {
                                logger.LogWarning(
                                    "Attachment file not found: {StoragePath} for delivery {DeliveryId}",
                                    attachment.StoragePath, deliveryId);
                            }
                        }

                        if (loadedAttachments.Count > 0)
                        {
                            emailAttachments = loadedAttachments;
                            logger.LogDebug(
                                "Loaded {Count} attachments from temp storage for delivery {DeliveryId}",
                                loadedAttachments.Count, deliveryId);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to load attachments for delivery {DeliveryId}", deliveryId);
                    // Continue without attachments
                }
            }

            var message = new EmailMessage(
                delivery.EmailFrom,
                SplitAddresses(delivery.EmailRecipients),
                SplitAddressesOrNull(ccAddress),
                SplitAddressesOrNull(bccAddress),
                null, // replyTo
                delivery.EmailSubject,
                delivery.EmailBody,
                true, // isBodyHtml
                emailAttachments
            );

            var startTime = DateTime.UtcNow;
            await emailSender.SendAsync(message, "MerchelloEmail", enableNotification: true, expires: null);
            durationMs = (int)(DateTime.UtcNow - startTime).TotalMilliseconds;
            succeeded = true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            logger.LogWarning(ex, "Email delivery {DeliveryId} attempt {Attempt} encountered an error", deliveryId, delivery.AttemptNumber);
        }
        finally
        {
            DisposeStreams(attachmentStreams);
        }

        // Step 3: Persist final delivery state in a short DB scope, then update stats outside the scope
        if (succeeded)
        {
            var completedAt = DateTime.UtcNow;
            using (var updateScope = efCoreScopeProvider.CreateScope())
            {
                await updateScope.ExecuteWithContextAsync(async db =>
                    await db.OutboundDeliveries
                        .Where(x => x.Id == deliveryId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, OutboundDeliveryStatus.Succeeded)
                            .SetProperty(x => x.DateCompleted, completedAt)
                            .SetProperty(x => x.DurationMs, durationMs)
                            .SetProperty(x => x.ResponseStatusCode, 200)
                            .SetProperty(x => x.ErrorMessage, (string?)null)
                            .SetProperty(x => x.NextRetryUtc, (DateTime?)null), ct));
                updateScope.Complete();
            }

            attachmentStorageService.DeleteDeliveryAttachments(deliveryId);
            await configurationService.IncrementSentCountAsync(delivery.ConfigurationId, ct);

            logger.LogInformation(
                "Delivered email {DeliveryId} to {Recipients}",
                deliveryId, delivery.EmailRecipients);

            return true;
        }

        var effectiveSettings = await GetEffectiveEmailSettingsAsync(ct);
        var maxRetries = Math.Max(1, effectiveSettings.MaxRetries);
        var shouldRetry = delivery.AttemptNumber < maxRetries;

        if (shouldRetry)
        {
            var retryDelays = effectiveSettings.RetryDelaysSeconds;
            var delaySeconds = retryDelays is { Length: > 0 }
                ? retryDelays[Math.Min(Math.Max(0, delivery.AttemptNumber - 1), retryDelays.Length - 1)]
                : 60;
            var nextRetryUtc = DateTime.UtcNow.AddSeconds(Math.Max(1, delaySeconds));

            using (var updateScope = efCoreScopeProvider.CreateScope())
            {
                await updateScope.ExecuteWithContextAsync(async db =>
                    await db.OutboundDeliveries
                        .Where(x => x.Id == deliveryId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, OutboundDeliveryStatus.Retrying)
                            .SetProperty(x => x.NextRetryUtc, nextRetryUtc)
                            .SetProperty(x => x.ErrorMessage, errorMessage), ct));
                updateScope.Complete();
            }

            logger.LogWarning(
                "Email delivery {DeliveryId} failed (attempt {Attempt}/{MaxAttempts}), will retry at {NextRetry}",
                deliveryId, delivery.AttemptNumber, maxRetries, nextRetryUtc);
        }
        else
        {
            var completedAt = DateTime.UtcNow;
            using (var updateScope = efCoreScopeProvider.CreateScope())
            {
                await updateScope.ExecuteWithContextAsync(async db =>
                    await db.OutboundDeliveries
                        .Where(x => x.Id == deliveryId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, OutboundDeliveryStatus.Failed)
                            .SetProperty(x => x.DateCompleted, completedAt)
                            .SetProperty(x => x.NextRetryUtc, (DateTime?)null)
                            .SetProperty(x => x.ErrorMessage, errorMessage), ct));
                updateScope.Complete();
            }

            attachmentStorageService.DeleteDeliveryAttachments(deliveryId);
            await configurationService.IncrementFailedCountAsync(delivery.ConfigurationId, ct);

            logger.LogError(
                "Email delivery {DeliveryId} failed permanently after {Attempts} attempts: {Error}",
                deliveryId, delivery.AttemptNumber, errorMessage);
        }

        return false;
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

            // Render the template
            var body = await RenderTemplateRuntimeAsync(config, context, ct);

            // Generate attachments if configured
            IEnumerable<EmailMessageAttachment>? emailAttachments = null;
            if (config.AttachmentAliases.Count > 0)
            {
                try
                {
                    var attachmentResults = await GenerateAttachmentResultsRuntimeAsync(config, context, ct);
                    emailAttachments = ToEmailMessageAttachments(attachmentResults, attachmentStreams);

                    if (attachmentResults.Count > 0)
                    {
                        logger.LogDebug("Generated {Count} attachments for test email", attachmentResults.Count);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to generate attachments for test email, continuing without attachments");
                    // Continue without attachments - don't fail the test email
                }
            }

            // Send to test recipient
            var message = new EmailMessage(
                resolved.From,
                SplitAddresses(resolved.To),
                null,
                null,
                null,
                resolved.Subject,
                body,
                true,
                emailAttachments
            );

            await emailSender.SendAsync(message, "MerchelloEmailTest", enableNotification: true, expires: null);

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
        var result = new EmailPreviewDto();

        var loaded = await LoadSampleContextAsync(configurationId, ct);
        if (loaded.Error != null || loaded.Config == null || loaded.Context == null)
        {
            result.ErrorMessage = loaded.Error ?? "Failed to load email configuration";
            return result;
        }
        var config = loaded.Config;
        var context = loaded.Context;

        try
        {
            var resolved = await ResolveEmailFieldsAsync(config, context, ct: ct);
            result.To = resolved.To;
            result.Cc = resolved.Cc;
            result.Bcc = resolved.Bcc;
            result.From = resolved.From ?? string.Empty;
            result.Subject = resolved.Subject;

            // Render the template
            try
            {
                result.Body = await RenderTemplateRuntimeAsync(config, context, ct);
            }
            catch (FileNotFoundException)
            {
                result.Warnings.Add($"Template not found: {config.TemplatePath}");
                result.Body = $"<p style='color: red;'>Template not found: {config.TemplatePath}</p>";
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"Template render error: {ex.Message}");
                result.Body = $"<p style='color: red;'>Template render error: {ex.Message}</p>";
            }

            result.Success = true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to preview email for configuration {ConfigurationId}", configurationId);
            result.ErrorMessage = ex.Message;
        }

        return result;
    }

    public async Task ProcessPendingRetriesAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        List<Guid> pendingDeliveryIds;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            pendingDeliveryIds = await scope.ExecuteWithContextAsync(async db =>
                await db.OutboundDeliveries
                    .AsNoTracking()
                    .Where(x => x.DeliveryType == OutboundDeliveryType.Email &&
                               (x.Status == OutboundDeliveryStatus.Pending ||
                                (x.Status == OutboundDeliveryStatus.Retrying && x.NextRetryUtc <= now)))
                    .OrderBy(x => x.DateCreated)
                    .Select(x => x.Id)
                    .Take(50) // Process in batches
                    .ToListAsync(ct));
            scope.Complete();
        }

        foreach (var deliveryId in pendingDeliveryIds)
        {
            await DeliverAsync(deliveryId, ct);
        }

        if (pendingDeliveryIds.Count > 0)
        {
            logger.LogInformation("Processed {Count} pending email deliveries", pendingDeliveryIds.Count);
        }
    }

    public EmailStoreContext GetStoreContext()
    {
        var merchello = GetEffectiveMerchelloSettingsSync();
        return BuildStoreContext(merchello);
    }

    private async Task<EmailStoreContext> GetStoreContextAsync(CancellationToken ct)
    {
        var merchello = await GetEffectiveMerchelloSettingsAsync(ct);
        return BuildStoreContext(merchello);
    }

    private EmailStoreContext BuildStoreContext(MerchelloSettings merchello)
    {
        var store = merchello.Store ?? _store;

        return new EmailStoreContext
        {
            Name = store.Name ?? string.Empty,
            Email = store.Email ?? string.Empty,
            LogoUrl = store.LogoUrl,
            WebsiteUrl = store.WebsiteUrl,
            Phone = store.Phone,
            Address = ParseStoreAddress(store.Address),
            CurrencyCode = merchello.StoreCurrencyCode,
            CurrencySymbol = merchello.CurrencySymbol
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
        var subject = ResolveTokensRuntime(config.SubjectExpression, context.EmailModel, context.NotificationType);
        if (!string.IsNullOrWhiteSpace(subjectPrefix))
        {
            subject = $"{subjectPrefix}{subject}";
        }

        return new ResolvedEmailFields
        {
            To = to,
            Cc = cc,
            Bcc = bcc,
            From = from,
            Subject = subject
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
            // Return null so Umbraco's IEmailSender falls back to Umbraco:CMS:Global:Smtp:From.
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

    private string ResolveTokensRuntime(string template, object emailModel, Type notificationType)
    {
        if (string.IsNullOrEmpty(template))
            return template;

        var method = ResolveTokensGenericMethod.MakeGenericMethod(notificationType);
        var resolved = method.Invoke(tokenResolver, [template, emailModel]) as string;
        return resolved ?? template;
    }

    private async Task<string> RenderTemplateRuntimeAsync(
        EmailConfiguration config,
        RuntimeEmailContext context,
        CancellationToken ct)
    {
        return await templateRenderer.RenderAsync(config.TemplatePath, context.EmailModel, ct);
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
                deliveryId, attachmentResult, ct);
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
        if (_storeSettingsService == null)
        {
            return _settings;
        }

        try
        {
            var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
            return runtime.Email;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to resolve DB-backed email settings, falling back to appsettings.");
            return _settings;
        }
    }

    private async Task<MerchelloSettings> GetEffectiveMerchelloSettingsAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return merchelloSettings.Value;
        }

        try
        {
            return (await _storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to resolve DB-backed Merchello settings for email context, falling back to appsettings.");
            return merchelloSettings.Value;
        }
    }

    private MerchelloSettings GetEffectiveMerchelloSettingsSync()
    {
        if (_storeSettingsService == null)
        {
            return merchelloSettings.Value;
        }

        try
        {
            return _storeSettingsService.GetRuntimeSettings().Merchello;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Failed to resolve DB-backed Merchello settings for email context, falling back to appsettings.");
            return merchelloSettings.Value;
        }
    }
}
