using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class EmailConfigurationProposalHandler(
    IEmailConfigurationService emailConfigurationService,
    IEmailTopicRegistry topicRegistry,
    IEmailTemplateDiscoveryService templateDiscovery,
    IEmailAttachmentResolver? attachmentResolver = null) : IMcpProposalHandler
{
    public McpActionKind ActionKind => McpActionKind.EmailConfiguration;

    public McpProposalMode Mode => McpProposalMode.DirectExecute;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool RequiresTypedConfirm => false;

    public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

    public async Task<CrudResult<McpStagedProposalData>> StageAsync(
        McpProposalStageContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (!McpProposalArguments<EmailConfigPayload>.TryRead(arguments, out var args, out var error))
        {
            return McpProposalResult.Rejected(error);
        }

        EmailConfiguration? existing = null;
        if (args.Value.Id.HasValue)
        {
            existing = await emailConfigurationService.GetByIdAsync(args.Value.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.Rejected($"Email configuration '{args.Value.Id}' was not found.");
            }

            if (args.FirstNull("name", "topic", "templatePath", "toExpression", "subjectExpression") is { } field)
            {
                return McpProposalResult.Rejected($"{field} cannot be cleared. Leave it out to keep its value.");
            }
        }

        var payload = existing == null ? args.Value : McpProposalJson.Overlay(ToPayload(existing), args.ToChangePayload());
        var usesCustomCopy = existing?.UseCustomCopy == true;
        if (string.IsNullOrWhiteSpace(payload.Name) ||
            string.IsNullOrWhiteSpace(payload.Topic) ||
            (string.IsNullOrWhiteSpace(payload.TemplatePath) && !usesCustomCopy) ||
            string.IsNullOrWhiteSpace(payload.ToExpression) ||
            string.IsNullOrWhiteSpace(payload.SubjectExpression))
        {
            return McpProposalResult.Rejected("name, topic, templatePath, toExpression, and subjectExpression are required.");
        }

        if (!topicRegistry.TopicExists(payload.Topic))
        {
            return McpProposalResult.Rejected($"Unknown email topic {McpProposalText.Quote(payload.Topic)}. Call list_email_topics_and_templates to inspect valid topics.");
        }

        var warnings = new List<string>();
        if (usesCustomCopy)
        {
            warnings.Add("This email uses its own text instead of the template, so the template is not used.");
        }

        if (existing == null || args.Has("templatePath") || args.Has("topic"))
        {
            var templateError = CheckTemplate(payload, usesCustomCopy, warnings);
            if (templateError != null)
            {
                return McpProposalResult.Rejected(templateError);
            }
        }

        // Validate attachment aliases together with the topic they will be used with
        if (attachmentResolver != null && payload.AttachmentAliases is { Count: > 0 })
        {
            var invalidAliases = attachmentResolver.ValidateAliases(payload.AttachmentAliases, payload.Topic);
            if (invalidAliases.Count > 0)
            {
                return McpProposalResult.Rejected($"Invalid or incompatible attachment aliases for topic {McpProposalText.Quote(payload.Topic)}: {McpProposalText.QuoteAll(invalidAliases, 10)}");
            }
        }

        var name = existing?.Name ?? payload.Name;
        IReadOnlyList<string> targetIds = existing != null ? [$"emailConfig:{existing.Id:D}"] : [];
        var payloadJson = McpProposalJson.Serialize(existing != null ? args.ToChangePayload() : args.ToCreatePayload());
        using var payloadDoc = JsonDocument.Parse(payloadJson);

        return new CrudResult<McpStagedProposalData>
        {
            ResultObject = new McpStagedProposalData
            {
                ActionKind = ActionKind,
                Mode = Mode,
                Title = existing != null ? $"Update Email: {McpProposalText.Quote(name)}" : $"Create Email: {McpProposalText.Quote(name)}",
                Summary = $"{(existing != null ? "Update" : "Create")} automated email {McpProposalText.Quote(name)} for topic {McpProposalText.Quote(payload.Topic)}.",
                PayloadJson = payloadJson,
                Preview = new McpProposalPreview
                {
                    Warnings = warnings,
                    Skipped = args.Ignored,
                    AffectedCount = 1
                },
                TargetIds = targetIds,
                SnapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct),
                RequiresTypedConfirm = false,
                RequiredPermissions = RequiredPermissions
            }
        };
    }

    public async Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default)
    {
        if (!McpProposalArguments<EmailConfigPayload>.TryRead(payload, out var args, out _))
        {
            return null;
        }

        if (!args.Value.Id.HasValue)
        {
            return McpProposalState.ForNew($"EmailConfiguration: {args.Value.Name}");
        }

        var existing = await emailConfigurationService.GetByIdAsync(args.Value.Id.Value, ct);
        return existing == null
            ? null
            : McpProposalState.ForExisting(
                $"EmailConfiguration: {existing.Name}",
                McpProposalJson.ToObject(ToPayload(existing)));
    }

    private string? CheckTemplate(EmailConfigPayload payload, bool usesCustomCopy, List<string> warnings)
    {
        if (usesCustomCopy && string.IsNullOrWhiteSpace(payload.TemplatePath))
        {
            return null;
        }

        if (!IsSafeTemplatePathSyntax(payload.TemplatePath))
        {
            return $"Email template path {McpProposalText.Quote(payload.TemplatePath)} contains invalid path characters or traversal segments.";
        }

        if (!templateDiscovery.TemplateExists(payload.TemplatePath))
        {
            if (templateDiscovery.GetAvailableTemplates().Count > 0)
            {
                return $"Email template {McpProposalText.Quote(payload.TemplatePath)} was not found. Call list_email_topics_and_templates to inspect valid templates.";
            }

            warnings.Add($"Template {McpProposalText.Quote(payload.TemplatePath)} could not be verified on disk in this environment.");
            return null;
        }

        var templateInfo = templateDiscovery.GetTemplate(payload.TemplatePath);
        if (templateInfo?.CompatibleTopics is { Count: > 0 } &&
            !templateInfo.CompatibleTopics.Contains(payload.Topic, StringComparer.OrdinalIgnoreCase))
        {
            warnings.Add($"Template {McpProposalText.Quote(payload.TemplatePath)} expects model {McpProposalText.Quote(templateInfo.ModelTypeName)}, which may not match topic {McpProposalText.Quote(payload.Topic)}.");
        }

        return null;
    }

    public async Task<string> ComputeSnapshotHashAsync(
        JsonElement payload,
        IReadOnlyList<string> targetIds,
        CancellationToken ct = default)
    {
        if (payload.TryGetProperty("id", out var idEl) &&
            idEl.ValueKind == JsonValueKind.String &&
            Guid.TryParse(idEl.GetString(), out var id))
        {
            var existing = await emailConfigurationService.GetByIdAsync(id, ct);
            object snapshotObj = existing == null
                ? new { missing = true, id }
                : new
                {
                    missing = false,
                    id = existing.Id,
                    existing.Name,
                    existing.Topic,
                    existing.TemplatePath,
                    existing.ToExpression,
                    existing.SubjectExpression,
                    existing.CcExpression,
                    existing.BccExpression,
                    existing.FromExpression,
                    existing.ReplyToExpression,
                    existing.Description,
                    existing.AttachmentAliases,
                    existing.Enabled,
                    existing.DateModified
                };
            var canonical = JsonSerializer.Serialize(snapshotObj);
            return McpCryptoHelper.ComputeSha256Hex(canonical);
        }

        var topic = payload.TryGetProperty("topic", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
        var forTopic = await emailConfigurationService.GetByTopicAsync(topic, ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new
        {
            topic,
            ids = forTopic.OrderBy(x => x.Id).Select(x => x.Id).ToList()
        }));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        using var payloadDoc = JsonDocument.Parse(proposal.PayloadJson ?? "{}");
        if (!McpProposalArguments<EmailConfigPayload>.TryRead(payloadDoc.RootElement, out var args, out var error))
        {
            return McpProposalResult.NotApplied(error);
        }

        var payload = args.Value;
        if (payload.Id.HasValue)
        {
            var existing = await emailConfigurationService.GetByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                return McpProposalResult.NotApplied($"Email configuration '{payload.Id}' was not found.");
            }

            // The service replaces the whole record, so everything the payload does not name goes back unchanged.
            var update = McpProposalJson.Overlay(ToUpdate(existing), args.ToChangePayload());
            var checkedValues = context.CheckedState?.Current;
            var before = McpProposalJson.ToObject(ToUpdate(existing));
            update.CheckBeforeSave = now =>
                McpProposalSaveGuard.FindChange(checkedValues, McpProposalJson.ToObject(ToPayload(now))) ??
                McpProposalSaveGuard.FindChange(before, McpProposalJson.ToObject(ToUpdate(now)));
            var upd = await emailConfigurationService.UpdateAsync(update, ct);
            return upd.Success && upd.ResultObject != null
                ? McpProposalResult.Applied(ToOutput(upd.ResultObject))
                : McpProposalResult.NotApplied(upd, "Failed to update email configuration.");
        }

        var create = await emailConfigurationService.CreateAsync(new CreateEmailConfigurationParameters
        {
            Name = payload.Name,
            Topic = payload.Topic,
            TemplatePath = payload.TemplatePath,
            ToExpression = payload.ToExpression,
            SubjectExpression = payload.SubjectExpression,
            Enabled = payload.Enabled,
            CcExpression = payload.CcExpression,
            BccExpression = payload.BccExpression,
            FromExpression = payload.FromExpression,
            ReplyToExpression = payload.ReplyToExpression,
            Description = payload.Description,
            AttachmentAliases = payload.AttachmentAliases
        }, ct);

        return create.Success && create.ResultObject != null
            ? McpProposalResult.Applied(ToOutput(create.ResultObject))
            : McpProposalResult.NotApplied(create, "Failed to create email configuration.");
    }

    private static object ToOutput(EmailConfiguration email) => new
    {
        id = email.Id,
        name = email.Name,
        topic = email.Topic,
        enabled = email.Enabled
    };

    private static UpdateEmailConfigurationParameters ToUpdate(EmailConfiguration email) => new()
    {
        Id = email.Id,
        Name = email.Name,
        Topic = email.Topic,
        TemplatePath = email.TemplatePath,
        ToExpression = email.ToExpression,
        SubjectExpression = email.SubjectExpression,
        Enabled = email.Enabled,
        CcExpression = email.CcExpression,
        BccExpression = email.BccExpression,
        FromExpression = email.FromExpression,
        ReplyToExpression = email.ReplyToExpression,
        Description = email.Description,
        AttachmentAliases = email.AttachmentAliases.ToList(),
        UseCustomCopy = email.UseCustomCopy,
        HeadingExpression = email.HeadingExpression,
        BodyContent = email.BodyContent,
        CtaLabelExpression = email.CtaLabelExpression,
        CtaUrlExpression = email.CtaUrlExpression,
        FooterCopyExpression = email.FooterCopyExpression,
        IncludeOrderSummary = email.IncludeOrderSummary
    };

    private static EmailConfigPayload ToPayload(EmailConfiguration email) => new()
    {
        Id = email.Id,
        Name = email.Name,
        Topic = email.Topic,
        TemplatePath = email.TemplatePath,
        ToExpression = email.ToExpression,
        SubjectExpression = email.SubjectExpression,
        Enabled = email.Enabled,
        CcExpression = email.CcExpression,
        BccExpression = email.BccExpression,
        FromExpression = email.FromExpression,
        ReplyToExpression = email.ReplyToExpression,
        Description = email.Description,
        AttachmentAliases = email.AttachmentAliases.ToList()
    };

    private static bool IsSafeTemplatePathSyntax(string templatePath)
    {
        if (string.IsNullOrWhiteSpace(templatePath))
        {
            return false;
        }

        if (templatePath.Contains('\0') ||
            templatePath.Contains(':') ||
            templatePath.Contains('\\') ||
            templatePath.Contains("//", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = templatePath.TrimStart('~').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            return false;
        }

        var ext = Path.GetExtension(templatePath);
        return string.IsNullOrEmpty(ext) || string.Equals(ext, ".cshtml", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class EmailConfigPayload
    {
        public Guid? Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Topic { get; set; } = string.Empty;
        public string TemplatePath { get; set; } = string.Empty;
        public string ToExpression { get; set; } = string.Empty;
        public string SubjectExpression { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public string? CcExpression { get; set; }
        public string? BccExpression { get; set; }
        public string? FromExpression { get; set; }
        public string? ReplyToExpression { get; set; }
        public string? Description { get; set; }
        public List<string>? AttachmentAliases { get; set; }
    }
}
