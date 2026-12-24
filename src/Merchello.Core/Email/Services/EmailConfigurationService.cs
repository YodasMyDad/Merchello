using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Email.Services;

/// <summary>
/// Service for managing email configurations.
/// </summary>
public class EmailConfigurationService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IEmailTopicRegistry topicRegistry,
    IEmailTemplateDiscoveryService templateDiscovery,
    IEmailAttachmentResolver attachmentResolver,
    ILogger<EmailConfigurationService> logger,
    IEmailAttachmentStorageService? attachmentStorageService = null,
    IStoreContext? storeContext = null) : IEmailConfigurationService
{
    private const int MaxHeadingLength = 500;
    private const int MaxBodyContentLength = 65536;
    private const int MaxCtaLabelLength = 200;
    private const int MaxCtaUrlLength = 1000;
    private const int MaxFooterCopyLength = 2000;

    public async Task<EmailConfiguration?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.EmailConfigurations
                .ApplyStoreScope(storeContext, x => x.StoreId)
                .FirstOrDefaultAsync(x => x.Id == id, ct));
        scope.Complete();
        return result;
    }

    public async Task<IReadOnlyList<EmailConfiguration>> GetByTopicAsync(string topic, CancellationToken ct = default)
    {
        return await GetByTopicInternalAsync(topic, null, ct);
    }

    public async Task<IReadOnlyList<EmailConfiguration>> GetEnabledByTopicAsync(string topic, CancellationToken ct = default)
    {
        return await GetByTopicInternalAsync(topic, true, ct);
    }

    public async Task<PaginatedList<EmailConfiguration>> QueryAsync(
        EmailConfigurationQueryParameters parameters,
        CancellationToken ct = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);

        List<string>? topicsInCategory = null;
        if (!string.IsNullOrWhiteSpace(parameters.Category))
        {
            topicsInCategory = topicRegistry.GetTopicsByCategory()
                .FirstOrDefault(g => string.Equals(g.Key, parameters.Category, StringComparison.OrdinalIgnoreCase))?
                .Select(t => t.Topic)
                .ToList() ?? [];

            if (topicsInCategory.Count == 0)
            {
                return new PaginatedList<EmailConfiguration>([], 0, page, pageSize);
            }
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.EmailConfigurations
                .AsNoTracking()
                .ApplyStoreScope(storeContext, x => x.StoreId);

            // Apply filters
            if (!string.IsNullOrWhiteSpace(parameters.Topic))
                query = query.Where(x => x.Topic == parameters.Topic);

            if (topicsInCategory is { Count: > 0 })
                query = query.Where(x => topicsInCategory.Contains(x.Topic));

            if (parameters.Enabled.HasValue)
                query = query.Where(x => x.Enabled == parameters.Enabled.Value);

            if (!string.IsNullOrWhiteSpace(parameters.SearchTerm))
            {
                var term = parameters.SearchTerm.ToLower();
                query = query.Where(x =>
                    x.Name.ToLower().Contains(term) ||
                    (x.Description != null && x.Description.ToLower().Contains(term)));
            }

            // Get total count
            var totalCount = await query.CountAsync(ct);

            // Apply sorting
            query = parameters.SortBy?.ToLowerInvariant() switch
            {
                "topic" => parameters.SortDirection?.ToLowerInvariant() == "desc"
                    ? query.OrderByDescending(x => x.Topic)
                    : query.OrderBy(x => x.Topic),
                "datecreated" => parameters.SortDirection?.ToLowerInvariant() == "desc"
                    ? query.OrderByDescending(x => x.DateCreated)
                    : query.OrderBy(x => x.DateCreated),
                "datemodified" => parameters.SortDirection?.ToLowerInvariant() == "desc"
                    ? query.OrderByDescending(x => x.DateModified)
                    : query.OrderBy(x => x.DateModified),
                "lastsentutc" => parameters.SortDirection?.ToLowerInvariant() == "desc"
                    ? query.OrderByDescending(x => x.LastSentUtc)
                    : query.OrderBy(x => x.LastSentUtc),
                _ => parameters.SortDirection?.ToLowerInvariant() == "desc"
                    ? query.OrderByDescending(x => x.Name)
                    : query.OrderBy(x => x.Name)
            };

            // Apply pagination
            var items = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(ct);

            return new PaginatedList<EmailConfiguration>(items, totalCount, page, pageSize);
        });

        scope.Complete();
        return result;
    }

    public async Task<CrudResult<EmailConfiguration>> CreateAsync(
        CreateEmailConfigurationParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<EmailConfiguration>();

        // Validate required fields
        if (string.IsNullOrWhiteSpace(parameters.Name))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Name is required." });
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.Topic))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Topic is required." });
            return result;
        }

        if (!parameters.UseCustomCopy && string.IsNullOrWhiteSpace(parameters.TemplatePath))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Template path is required." });
            return result;
        }

        if (parameters.UseCustomCopy &&
            string.IsNullOrWhiteSpace(parameters.HeadingExpression) &&
            string.IsNullOrWhiteSpace(parameters.BodyContent) &&
            !parameters.IncludeOrderSummary)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Custom copy requires at least a heading, body content, or dynamic summary enabled."
            });
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.ToExpression))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "To expression is required." });
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.SubjectExpression))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Subject expression is required." });
            return result;
        }

        // Validate topic exists
        if (!topicRegistry.TopicExists(parameters.Topic))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = $"Invalid topic: {parameters.Topic}" });
            return result;
        }

        // Validate custom copy field lengths
        if (!ValidateCustomCopyFields(
                parameters.HeadingExpression,
                parameters.BodyContent,
                parameters.CtaLabelExpression,
                parameters.CtaUrlExpression,
                parameters.FooterCopyExpression,
                result))
        {
            return result;
        }

        // Validate template exists and check model compatibility
        if (!parameters.UseCustomCopy)
        {
            if (!templateDiscovery.TemplateExists(parameters.TemplatePath))
            {
                result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Warning, Message = $"Template not found: {parameters.TemplatePath}. Email will fail until template is created." });
            }
            else
            {
                AddTemplateCompatibilityWarningIfNeeded(result, parameters.TemplatePath, parameters.Topic);
            }
        }

        // Validate attachment aliases
        var attachmentAliases = parameters.AttachmentAliases ?? [];
        if (attachmentAliases.Count > 0)
        {
            var invalidAliases = attachmentResolver.ValidateAliases(attachmentAliases, parameters.Topic);
            if (invalidAliases.Count > 0)
            {
                var invalidList = string.Join(", ", (IEnumerable<string>)invalidAliases);
                result.Messages.Add(new ResultMessage
                {
                    ResultMessageType = ResultMessageType.Error,
                    Message = $"Invalid or incompatible attachment aliases: {invalidList}"
                });
                return result;
            }
        }

        Guid? targetStoreId;
        if (parameters.StoreId.HasValue)
        {
            if (parameters.StoreId.Value == Guid.Empty)
            {
                result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Target StoreId must be a non-empty store identifier." });
                return result;
            }

            if (storeContext != null && !parameters.StoreId.MatchesStoreScope(storeContext))
            {
                result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Target StoreId is outside the active store scope." });
                return result;
            }

            targetStoreId = parameters.StoreId.Value;
        }
        else if (storeContext?.IsAllStoresScope == true)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Cannot create an email configuration in All Stores scope without selecting a specific target store."
            });
            return result;
        }
        else
        {
            targetStoreId = storeContext?.GetStampStoreId();
        }

        var configuration = new EmailConfiguration
        {
            Id = GuidExtensions.NewSequentialGuid,
            Name = parameters.Name,
            Topic = parameters.Topic,
            TemplatePath = (parameters.TemplatePath ?? string.Empty).Trim(),
            ToExpression = parameters.ToExpression,
            SubjectExpression = parameters.SubjectExpression,
            Enabled = parameters.Enabled,
            CcExpression = parameters.CcExpression,
            BccExpression = parameters.BccExpression,
            FromExpression = parameters.FromExpression,
            ReplyToExpression = parameters.ReplyToExpression,
            Description = parameters.Description,
            AttachmentAliases = attachmentAliases,
            UseCustomCopy = parameters.UseCustomCopy,
            HeadingExpression = NormalizeNullable(parameters.HeadingExpression),
            BodyContent = NormalizeNullable(parameters.BodyContent),
            CtaLabelExpression = NormalizeNullable(parameters.CtaLabelExpression),
            CtaUrlExpression = NormalizeNullable(parameters.CtaUrlExpression),
            FooterCopyExpression = NormalizeNullable(parameters.FooterCopyExpression),
            IncludeOrderSummary = parameters.IncludeOrderSummary,
            DateCreated = DateTime.UtcNow,
            DateModified = DateTime.UtcNow,
            StoreId = targetStoreId
        };

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            db.EmailConfigurations.Add(configuration);
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        logger.LogInformation("Created email configuration {ConfigurationId} for topic {Topic}", configuration.Id, configuration.Topic);

        result.ResultObject = configuration;
        result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Success, Message = "Email configuration created successfully." });
        return result;
    }

    public async Task<CrudResult<EmailConfiguration>> UpdateAsync(
        UpdateEmailConfigurationParameters parameters,
        CancellationToken ct = default)
    {
        var result = new CrudResult<EmailConfiguration>();

        // Validate required fields
        if (string.IsNullOrWhiteSpace(parameters.Name))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Name is required." });
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.Topic))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Topic is required." });
            return result;
        }

        if (!parameters.UseCustomCopy && string.IsNullOrWhiteSpace(parameters.TemplatePath))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Template path is required." });
            return result;
        }

        if (parameters.UseCustomCopy &&
            string.IsNullOrWhiteSpace(parameters.HeadingExpression) &&
            string.IsNullOrWhiteSpace(parameters.BodyContent) &&
            !parameters.IncludeOrderSummary)
        {
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Error,
                Message = "Custom copy requires at least a heading, body content, or dynamic summary enabled."
            });
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.ToExpression))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "To expression is required." });
            return result;
        }

        if (string.IsNullOrWhiteSpace(parameters.SubjectExpression))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Subject expression is required." });
            return result;
        }

        // Validate topic exists
        if (!topicRegistry.TopicExists(parameters.Topic))
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = $"Invalid topic: {parameters.Topic}" });
            return result;
        }

        // Validate custom copy field lengths
        if (!ValidateCustomCopyFields(
                parameters.HeadingExpression,
                parameters.BodyContent,
                parameters.CtaLabelExpression,
                parameters.CtaUrlExpression,
                parameters.FooterCopyExpression,
                result))
        {
            return result;
        }

        // Validate template exists and check model compatibility
        if (!parameters.UseCustomCopy)
        {
            if (!templateDiscovery.TemplateExists(parameters.TemplatePath))
            {
                result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Warning, Message = $"Template not found: {parameters.TemplatePath}. Email will fail until template is created." });
            }
            else
            {
                AddTemplateCompatibilityWarningIfNeeded(result, parameters.TemplatePath, parameters.Topic);
            }
        }

        // Validate attachment aliases
        var attachmentAliases = parameters.AttachmentAliases ?? [];
        if (attachmentAliases.Count > 0)
        {
            var invalidAliases = attachmentResolver.ValidateAliases(attachmentAliases, parameters.Topic);
            if (invalidAliases.Count > 0)
            {
                var invalidList = string.Join(", ", (IEnumerable<string>)invalidAliases);
                result.Messages.Add(new ResultMessage
                {
                    ResultMessageType = ResultMessageType.Error,
                    Message = $"Invalid or incompatible attachment aliases: {invalidList}"
                });
                return result;
            }
        }

        string? problem = null;
        using var scope = efCoreScopeProvider.CreateScope();
        var configuration = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            if (parameters.CheckBeforeSave != null)
            {
                await SqlServerRowLock.AcquireAsync<EmailConfiguration>(db, parameters.Id, ct);
            }

            var existing = await db.EmailConfigurations
                .ApplyStoreScope(storeContext, x => x.StoreId)
                .FirstOrDefaultAsync(x => x.Id == parameters.Id, ct);
            if (existing == null)
            {
                return null;
            }

            problem = parameters.CheckBeforeSave?.Invoke(existing);
            if (problem != null)
            {
                return null;
            }

            existing.Name = parameters.Name;
            existing.Topic = parameters.Topic;
            existing.TemplatePath = (parameters.TemplatePath ?? string.Empty).Trim();
            existing.ToExpression = parameters.ToExpression;
            existing.SubjectExpression = parameters.SubjectExpression;
            existing.Enabled = parameters.Enabled;
            existing.CcExpression = parameters.CcExpression;
            existing.BccExpression = parameters.BccExpression;
            existing.FromExpression = parameters.FromExpression;
            existing.ReplyToExpression = parameters.ReplyToExpression;
            existing.Description = parameters.Description;
            existing.AttachmentAliases = attachmentAliases;
            existing.UseCustomCopy = parameters.UseCustomCopy;
            existing.HeadingExpression = NormalizeNullable(parameters.HeadingExpression);
            existing.BodyContent = NormalizeNullable(parameters.BodyContent);
            existing.CtaLabelExpression = NormalizeNullable(parameters.CtaLabelExpression);
            existing.CtaUrlExpression = NormalizeNullable(parameters.CtaUrlExpression);
            existing.FooterCopyExpression = NormalizeNullable(parameters.FooterCopyExpression);
            existing.IncludeOrderSummary = parameters.IncludeOrderSummary;
            existing.DateModified = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);
            return existing;
        });
        scope.Complete();

        if (problem != null)
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = problem });
            return result;
        }

        if (configuration == null)
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Email configuration not found." });
            return result;
        }

        logger.LogInformation("Updated email configuration {ConfigurationId}", configuration.Id);

        result.ResultObject = configuration;
        result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Success, Message = "Email configuration updated successfully." });
        return result;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        List<Guid> abandonedDeliveryIds = [];

        using var scope = efCoreScopeProvider.CreateScope();
        var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var configuration = await db.EmailConfigurations
                .ApplyStoreScope(storeContext, x => x.StoreId)
                .FirstOrDefaultAsync(x => x.Id == id, ct);
            if (configuration == null)
                return false;

            // Abandon any pending or retrying email deliveries for this configuration so deleted configs stop retrying
            var pendingDeliveries = await db.OutboundDeliveries
                .Where(d => d.DeliveryType == OutboundDeliveryType.Email &&
                            d.ConfigurationId == id &&
                            (d.Status == OutboundDeliveryStatus.Pending ||
                             d.Status == OutboundDeliveryStatus.Retrying))
                .ToListAsync(ct);

            var now = DateTime.UtcNow;
            foreach (var delivery in pendingDeliveries)
            {
                delivery.Status = OutboundDeliveryStatus.Abandoned;
                delivery.DateCompleted = now;
                delivery.NextRetryUtc = null;
                delivery.ErrorMessage = "Email configuration deleted";
                if (EmailService.IsSensitiveBodyTopic(delivery.Topic))
                {
                    delivery.EmailBody = EmailService.RedactedBodyPlaceholder;
                }
                abandonedDeliveryIds.Add(delivery.Id);
            }

            db.EmailConfigurations.Remove(configuration);
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        if (deleted)
        {
            if (attachmentStorageService != null)
            {
                foreach (var deliveryId in abandonedDeliveryIds)
                {
                    attachmentStorageService.DeleteDeliveryAttachments(deliveryId);
                }
            }

            logger.LogInformation(
                "Deleted email configuration {ConfigurationId} and abandoned {AbandonedCount} pending delivery(ies)",
                id, abandonedDeliveryIds.Count);
        }

        return deleted;
    }

    public async Task<CrudResult<EmailConfiguration>> ToggleEnabledAsync(Guid id, CancellationToken ct = default)
    {
        var result = new CrudResult<EmailConfiguration>();

        using var scope = efCoreScopeProvider.CreateScope();
        var configuration = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var existing = await db.EmailConfigurations
                .ApplyStoreScope(storeContext, x => x.StoreId)
                .FirstOrDefaultAsync(x => x.Id == id, ct);
            if (existing == null)
            {
                return null;
            }

            existing.Enabled = !existing.Enabled;
            existing.DateModified = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return existing;
        });
        scope.Complete();

        if (configuration == null)
        {
            result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = "Email configuration not found." });
            return result;
        }

        logger.LogInformation("Toggled email configuration {ConfigurationId} enabled to {Enabled}", id, configuration.Enabled);

        result.ResultObject = configuration;
        result.Messages.Add(new ResultMessage
        {
            ResultMessageType = ResultMessageType.Success,
            Message = configuration.Enabled ? "Email configuration enabled." : "Email configuration disabled."
        });
        return result;
    }

    public async Task IncrementSentCountAsync(Guid id, CancellationToken ct = default)
    {
        await IncrementCountAsync(id, isSent: true, ct);
    }

    public async Task IncrementFailedCountAsync(Guid id, CancellationToken ct = default)
    {
        await IncrementCountAsync(id, isSent: false, ct);
    }

    private async Task<IReadOnlyList<EmailConfiguration>> GetByTopicInternalAsync(
        string topic,
        bool? enabled,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.EmailConfigurations
                .ApplyStoreScope(storeContext, x => x.StoreId)
                .Where(x => x.Topic == topic);
            if (enabled.HasValue)
            {
                query = query.Where(x => x.Enabled == enabled.Value);
            }

            return await query
                .OrderBy(x => x.Name)
                .ToListAsync(ct);
        });
        scope.Complete();
        return result;
    }

    private async Task IncrementCountAsync(Guid id, bool isSent, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            if (isSent)
            {
                await db.EmailConfigurations
                    .Where(x => x.Id == id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.TotalSent, x => x.TotalSent + 1)
                        .SetProperty(x => x.LastSentUtc, now), ct);
            }
            else
            {
                await db.EmailConfigurations
                    .Where(x => x.Id == id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.TotalFailed, x => x.TotalFailed + 1), ct);
            }

            return true;
        });
        scope.Complete();
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<EmailConfiguration>>> GetByCategoryAsync(
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var allConfigurations = await scope.ExecuteWithContextAsync(async db =>
            await db.EmailConfigurations
                .AsNoTracking()
                .ApplyStoreScope(storeContext, x => x.StoreId)
                .OrderBy(x => x.Name)
                .ToListAsync(ct));
        scope.Complete();

        var result = new Dictionary<string, IReadOnlyList<EmailConfiguration>>();

        foreach (var categoryGroup in topicRegistry.GetTopicsByCategory())
        {
            var topicsInCategory = categoryGroup.Select(t => t.Topic).ToHashSet();
            var configurationsInCategory = allConfigurations
                .Where(c => topicsInCategory.Contains(c.Topic))
                .ToList();

            if (configurationsInCategory.Count > 0)
                result[categoryGroup.Key] = configurationsInCategory;
        }

        return result;
    }

    private void AddTemplateCompatibilityWarningIfNeeded(
        CrudResult<EmailConfiguration> result,
        string templatePath,
        string topic)
    {
        var templateInfo = templateDiscovery.GetTemplate(templatePath);
        if (templateInfo?.CompatibleTopics is { Count: > 0 } &&
            !templateInfo.CompatibleTopics.Contains(topic, StringComparer.OrdinalIgnoreCase))
        {
            var expectedModel = templateInfo.ModelTypeName ?? "a different notification model";
            result.Messages.Add(new ResultMessage
            {
                ResultMessageType = ResultMessageType.Warning,
                Message = $"Template '{templatePath}' expects {expectedModel}, which may not match topic '{topic}'. Preview before enabling."
            });
        }
    }

    public static bool ValidateCustomCopyFieldLimits(
        string? heading,
        string? body,
        string? ctaLabel,
        string? ctaUrl,
        string? footerCopy,
        Action<string> addError) =>
        ValidateCustomCopyFieldLimits(heading, body, ctaLabel, ctaUrl, footerCopy, (message, _) => addError(message));

    /// <summary>Also says which setting an error is about, by its name in a config file.</summary>
    internal static bool ValidateCustomCopyFieldLimits(
        string? heading,
        string? body,
        string? ctaLabel,
        string? ctaUrl,
        string? footerCopy,
        Action<string, string[]> addError)
    {
        var isValid = true;
        if (heading != null && heading.Length > MaxHeadingLength)
        {
            addError($"Heading expression must be {MaxHeadingLength} characters or fewer.", ["headingExpression"]);
            isValid = false;
        }

        if (body != null && body.Length > MaxBodyContentLength)
        {
            addError($"Body content must be {MaxBodyContentLength} characters or fewer.", ["bodyContent"]);
            isValid = false;
        }

        if (ctaLabel != null && ctaLabel.Length > MaxCtaLabelLength)
        {
            addError($"CTA label must be {MaxCtaLabelLength} characters or fewer.", ["ctaLabelExpression"]);
            isValid = false;
        }

        if (ctaUrl != null && ctaUrl.Length > MaxCtaUrlLength)
        {
            addError($"CTA URL must be {MaxCtaUrlLength} characters or fewer.", ["ctaUrlExpression"]);
            isValid = false;
        }

        if (footerCopy != null && footerCopy.Length > MaxFooterCopyLength)
        {
            addError($"Footer copy must be {MaxFooterCopyLength} characters or fewer.", ["footerCopyExpression"]);
            isValid = false;
        }

        return isValid;
    }

    private static bool ValidateCustomCopyFields(
        string? heading,
        string? body,
        string? ctaLabel,
        string? ctaUrl,
        string? footerCopy,
        CrudResult<EmailConfiguration> result)
    {
        return ValidateCustomCopyFieldLimits(
            heading,
            body,
            ctaLabel,
            ctaUrl,
            footerCopy,
            msg => result.Messages.Add(new ResultMessage { ResultMessageType = ResultMessageType.Error, Message = msg }));
    }

    private static string? NormalizeNullable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
