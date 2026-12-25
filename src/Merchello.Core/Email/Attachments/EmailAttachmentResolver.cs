using System.Text.RegularExpressions;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Shared.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Email.Attachments;

/// <summary>
/// Scoped service that resolves and executes attachment generators.
/// Discovers attachments via ExtensionManager using the current DI scope and validates aliases at registration.
/// </summary>
public class EmailAttachmentResolver : IEmailAttachmentResolver, IDisposable
{
    private static readonly Regex AliasPattern = new(@"^[a-z][a-z0-9]*(-[a-z0-9]+)*$", RegexOptions.Compiled);

    private readonly Dictionary<string, IEmailAttachment> _attachmentsByAlias = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, List<IEmailAttachment>> _attachmentsByNotificationType = new();
    private readonly Dictionary<string, List<EmailAttachmentInfo>> _attachmentInfoByTopic = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EmailAttachmentInfo> _allAttachmentInfo = [];
    private readonly IEmailTopicRegistry _topicRegistry;
    private readonly EmailSettings _settings;
    private readonly ILogger<EmailAttachmentResolver> _logger;
    private bool _disposed;

    public EmailAttachmentResolver(
        ExtensionManager extensionManager,
        IServiceProvider serviceProvider,
        IEmailTopicRegistry topicRegistry,
        IOptions<EmailSettings> emailSettings,
        ILogger<EmailAttachmentResolver> logger)
    {
        _topicRegistry = topicRegistry;
        _settings = emailSettings.Value;
        _logger = logger;

        // Discover all IEmailAttachment implementations using the current scoped IServiceProvider.
        // useCaching: false prevents caching scoped instances into ExtensionManager's singleton cache.
        var attachments = extensionManager.GetInstances<IEmailAttachment>(
            predicate: null,
            useCaching: false,
            serviceProvider: serviceProvider);

        try
        {
            foreach (var attachment in attachments)
            {
                if (attachment == null) continue;

                try
                {
                    ValidateAndRegisterAttachment(attachment);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to register attachment {AttachmentType}", attachment.GetType().Name);
                    throw;
                }
            }
        }
        catch
        {
            DisposeAttachments();
            throw;
        }

        _logger.LogDebug("Registered {Count} email attachment types", _attachmentsByAlias.Count);
    }

    private void ValidateAndRegisterAttachment(IEmailAttachment attachment)
    {
        // Validate alias format
        if (string.IsNullOrWhiteSpace(attachment.Alias))
        {
            throw new InvalidOperationException(
                $"Attachment {attachment.GetType().Name} has an empty alias");
        }

        if (!AliasPattern.IsMatch(attachment.Alias))
        {
            throw new InvalidOperationException(
                $"Attachment alias '{attachment.Alias}' must be lowercase-kebab-case (e.g., 'order-invoice-pdf')");
        }

        // Check for duplicate aliases
        if (_attachmentsByAlias.ContainsKey(attachment.Alias))
        {
            throw new InvalidOperationException(
                $"Duplicate attachment alias '{attachment.Alias}' - aliases must be globally unique");
        }

        // Find ALL topics sharing this notification type (e.g., payment.created and invoice.paid)
        var topics = FindTopicsForNotificationType(attachment.NotificationType);
        if (topics.Count == 0)
        {
            _logger.LogWarning(
                "Attachment {Alias} registered for notification type {NotificationType} which has no associated email topic",
                attachment.Alias, attachment.NotificationType.Name);
            topics.Add(attachment.NotificationType.Name);
        }

        // Register the attachment instance
        _attachmentsByAlias[attachment.Alias] = attachment;

        if (!_attachmentsByNotificationType.TryGetValue(attachment.NotificationType, out var byType))
        {
            byType = [];
            _attachmentsByNotificationType[attachment.NotificationType] = byType;
        }
        byType.Add(attachment);

        // Register primary info in _allAttachmentInfo (one per unique alias)
        var primaryTopic = topics[0];
        var primaryInfo = CreateAttachmentInfo(attachment, primaryTopic);
        _allAttachmentInfo.Add(primaryInfo);

        // Map attachment info to ALL topics sharing this NotificationType
        foreach (var topic in topics)
        {
            if (!_attachmentInfoByTopic.TryGetValue(topic, out var topicInfos))
            {
                topicInfos = [];
                _attachmentInfoByTopic[topic] = topicInfos;
            }

            var topicInfo = string.Equals(topic, primaryTopic, StringComparison.OrdinalIgnoreCase)
                ? primaryInfo
                : CreateAttachmentInfo(attachment, topic);

            topicInfos.Add(topicInfo);

            _logger.LogDebug(
                "Registered attachment {Alias} ({DisplayName}) for topic {Topic}",
                attachment.Alias, attachment.DisplayName, topic);
        }
    }

    private static EmailAttachmentInfo CreateAttachmentInfo(IEmailAttachment attachment, string topic) =>
        new()
        {
            Alias = attachment.Alias,
            DisplayName = attachment.DisplayName,
            Description = attachment.Description,
            IconSvg = attachment.IconSvg,
            NotificationType = attachment.NotificationType,
            NotificationTypeName = attachment.NotificationType.Name,
            Topic = topic
        };

    private List<string> FindTopicsForNotificationType(Type notificationType)
    {
        return _topicRegistry.GetAllTopics()
            .Where(t => t.NotificationType == notificationType)
            .Select(t => t.Topic)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<EmailAttachmentInfo> GetAllAttachments()
    {
        return _allAttachmentInfo
            .OrderBy(a => a.DisplayName)
            .ToList();
    }

    public IReadOnlyList<EmailAttachmentInfo> GetAttachmentsForNotificationType(Type notificationType)
    {
        if (!_attachmentsByNotificationType.TryGetValue(notificationType, out var attachments))
        {
            return [];
        }

        return attachments
            .Select(a => _allAttachmentInfo.First(i => i.Alias == a.Alias))
            .OrderBy(a => a.DisplayName)
            .ToList();
    }

    public IReadOnlyList<EmailAttachmentInfo> GetAttachmentsForTopic(string topic)
    {
        if (!_attachmentInfoByTopic.TryGetValue(topic, out var attachments))
        {
            return [];
        }

        return attachments
            .OrderBy(a => a.DisplayName)
            .ToList();
    }

    public EmailAttachmentInfo? GetAttachment(string alias)
    {
        return _allAttachmentInfo.FirstOrDefault(a => a.Alias == alias);
    }

    public IReadOnlyList<string> ValidateAliases(IEnumerable<string> aliases, string topic)
    {
        var availableAliases = GetAttachmentsForTopic(topic)
            .Select(a => a.Alias)
            .ToHashSet();

        return aliases
            .Where(a => !availableAliases.Contains(a))
            .ToList();
    }

    public async Task<IReadOnlyList<EmailAttachmentResult>> GenerateAttachmentsAsync<TNotification>(
        EmailModel<TNotification> model,
        IEnumerable<string> attachmentAliases,
        CancellationToken ct = default) where TNotification : MerchelloNotification
    {
        var results = new GeneratedEmailAttachments();
        var aliasesList = attachmentAliases.ToList();

        if (aliasesList.Count == 0)
        {
            return results;
        }

        // Get attachments that match the aliases and are compatible with the notification type
        var selectedAttachments = aliasesList
            .Select(alias => _attachmentsByAlias.GetValueOrDefault(alias))
            .Where(a => a != null && a.NotificationType == typeof(TNotification))
            .Cast<IEmailAttachment<TNotification>>()
            .OrderBy(a => a.Alias) // Sort alphabetically by alias for consistent order
            .ToList();

        if (selectedAttachments.Count == 0)
        {
            _logger.LogDebug(
                "No compatible attachments found for aliases [{Aliases}] with notification type {NotificationType}",
                string.Join(", ", aliasesList), typeof(TNotification).Name);
            return results;
        }

        long totalSize = 0;

        // Process attachments sequentially
        foreach (var attachment in selectedAttachments)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var result = await attachment.GenerateAsync(model, ct);

                if (result == null)
                {
                    // Null means skip (conditional attachment)
                    _logger.LogDebug(
                        "Attachment {Alias} returned null, skipping",
                        attachment.Alias);
                    continue;
                }

                // Check per-attachment size limit
                if (result.Content.Length > _settings.MaxAttachmentSizeBytes)
                {
                    results.FailedNames.Add(attachment.DisplayName);
                    _logger.LogWarning(
                        "Attachment {Alias} exceeds size limit ({Size} bytes > {Limit} bytes), skipping",
                        attachment.Alias, result.Content.Length, _settings.MaxAttachmentSizeBytes);
                    continue;
                }

                // Check total size limit
                if (totalSize + result.Content.Length > _settings.MaxTotalAttachmentSizeBytes)
                {
                    results.FailedNames.Add(attachment.DisplayName);
                    _logger.LogWarning(
                        "Attachment {Alias} would exceed total size limit ({CurrentTotal} + {Size} > {Limit} bytes), skipping",
                        attachment.Alias, totalSize, result.Content.Length, _settings.MaxTotalAttachmentSizeBytes);
                    continue;
                }

                totalSize += result.Content.Length;
                results.Add(result);

                _logger.LogDebug(
                    "Generated attachment {Alias} ({FileName}, {Size} bytes)",
                    attachment.Alias, result.FileName, result.Content.Length);
            }
            catch (Exception ex)
            {
                // Log error but continue with remaining attachments
                results.FailedNames.Add(attachment.DisplayName);
                _logger.LogError(ex,
                    "Failed to generate attachment {Alias} for email, skipping",
                    attachment.Alias);
            }
        }

        _logger.LogDebug(
            "Generated {Count} attachments ({TotalSize} bytes total) for email",
            results.Count, totalSize);

        return results;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DisposeAttachments();

        GC.SuppressFinalize(this);
    }

    private void DisposeAttachments()
    {
        foreach (var attachment in _attachmentsByAlias.Values)
        {
            if (attachment is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch
                {
                    // Ignore disposal errors
                }
            }
        }
    }
}
