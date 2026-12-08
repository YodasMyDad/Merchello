using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals.Handlers;

public class EmailConfigurationProposalHandler(
    IEmailConfigurationService emailConfigurationService,
    IEmailTopicRegistry topicRegistry,
    IEmailTemplateDiscoveryService templateDiscovery) : IMcpProposalHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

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
        var result = new CrudResult<McpStagedProposalData>();
        EmailConfigPayload? payload;
        try
        {
            payload = arguments.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<EmailConfigPayload>(arguments.GetRawText(), JsonOptions)
                : null;
        }
        catch (JsonException ex)
        {
            result.AddErrorMessage($"Invalid email configuration arguments: {ex.Message}");
            return result;
        }

        if (payload == null)
        {
            result.AddErrorMessage("Email configuration arguments are required.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(payload.Name) ||
            string.IsNullOrWhiteSpace(payload.Topic) ||
            string.IsNullOrWhiteSpace(payload.TemplatePath) ||
            string.IsNullOrWhiteSpace(payload.ToExpression) ||
            string.IsNullOrWhiteSpace(payload.SubjectExpression))
        {
            result.AddErrorMessage("name, topic, templatePath, toExpression, and subjectExpression are required.");
            return result;
        }

        payload.Name = payload.Name.Trim();
        payload.Topic = payload.Topic.Trim();
        payload.TemplatePath = payload.TemplatePath.Trim();
        payload.ToExpression = payload.ToExpression.Trim();
        payload.SubjectExpression = payload.SubjectExpression.Trim();

        if (!topicRegistry.TopicExists(payload.Topic))
        {
            result.AddErrorMessage($"Unknown email topic '{payload.Topic}'. Call list_email_topics_and_templates to inspect valid topics.");
            return result;
        }

        var warnings = new List<string>();
        if (!templateDiscovery.TemplateExists(payload.TemplatePath))
        {
            var availableTemplates = templateDiscovery.GetAvailableTemplates();
            if (availableTemplates.Count > 0)
            {
                result.AddErrorMessage($"Email template '{payload.TemplatePath}' was not found. Call list_email_topics_and_templates to inspect valid templates.");
                return result;
            }

            warnings.Add($"Template '{payload.TemplatePath}' could not be verified on disk in this environment.");
        }

        var targetIds = new List<string>();
        var changes = new List<McpProposalChangeItem>();

        if (payload.Id.HasValue)
        {
            var existing = await emailConfigurationService.GetByIdAsync(payload.Id.Value, ct);
            if (existing == null)
            {
                result.AddErrorMessage($"Email configuration '{payload.Id}' was not found.");
                return result;
            }

            targetIds.Add($"emailConfig:{existing.Id:D}");
            changes.Add(new McpProposalChangeItem
            {
                Entity = "EmailConfiguration",
                Field = payload.Name,
                Operation = "update",
                OldValue = $"{existing.Name} ({existing.Topic}, {existing.TemplatePath}, Enabled={existing.Enabled})",
                NewValue = $"{payload.Name} ({payload.Topic}, {payload.TemplatePath}, Enabled={payload.Enabled})"
            });
        }
        else
        {
            changes.Add(new McpProposalChangeItem
            {
                Entity = "EmailConfiguration",
                Field = payload.Name,
                Operation = "create",
                NewValue = $"{payload.Name} on '{payload.Topic}' -> {payload.ToExpression} ({payload.TemplatePath}, Enabled={payload.Enabled})"
            });
        }

        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var snapshotHash = await ComputeSnapshotHashAsync(payloadDoc.RootElement, targetIds, ct);

        var preview = new McpProposalPreview
        {
            Changes = changes,
            Warnings = warnings,
            AffectedCount = 1
        };

        result.ResultObject = new McpStagedProposalData
        {
            ActionKind = ActionKind,
            Mode = Mode,
            Title = payload.Id.HasValue ? $"Update Email: {payload.Name}" : $"Create Email: {payload.Name}",
            Summary = $"{(payload.Id.HasValue ? "Update" : "Create")} automated email '{payload.Name}' for topic '{payload.Topic}'.",
            PayloadJson = payloadJson,
            Preview = preview,
            TargetIds = targetIds,
            SnapshotHash = snapshotHash,
            RequiresTypedConfirm = false,
            RequiredPermissions = RequiredPermissions
        };

        return result;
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
                    existing.Enabled,
                    existing.DateModified
                };
            var canonical = JsonSerializer.Serialize(snapshotObj, JsonOptions);
            return McpCryptoHelper.ComputeSha256Hex(canonical);
        }

        var topic = payload.TryGetProperty("topic", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
        var forTopic = await emailConfigurationService.GetByTopicAsync(topic, ct);
        return McpCryptoHelper.ComputeSha256Hex(JsonSerializer.Serialize(new
        {
            topic,
            ids = forTopic.OrderBy(x => x.Id).Select(x => x.Id).ToList()
        }, JsonOptions));
    }

    public async Task<CrudResult<object>> ExecuteAsync(
        McpActionProposal proposal,
        McpProposalExecuteContext context,
        CancellationToken ct = default)
    {
        var result = new CrudResult<object>();
        var payload = JsonSerializer.Deserialize<EmailConfigPayload>(proposal.PayloadJson ?? "{}", JsonOptions);
        if (payload == null)
        {
            result.AddErrorMessage("Invalid email configuration payload.");
            return result;
        }

        if (payload.Id.HasValue)
        {
            var upd = await emailConfigurationService.UpdateAsync(new UpdateEmailConfigurationParameters
            {
                Id = payload.Id.Value,
                Name = payload.Name,
                Topic = payload.Topic,
                TemplatePath = payload.TemplatePath,
                ToExpression = payload.ToExpression,
                SubjectExpression = payload.SubjectExpression,
                Enabled = payload.Enabled,
                CcExpression = payload.CcExpression,
                BccExpression = payload.BccExpression,
                FromExpression = payload.FromExpression,
                Description = payload.Description,
                AttachmentAliases = payload.AttachmentAliases
            }, ct);

            if (!upd.Success || upd.ResultObject == null)
            {
                foreach (var msg in upd.Messages)
                {
                    result.Messages.Add(msg);
                }

                if (result.Success)
                {
                    result.AddErrorMessage("Failed to update email configuration.");
                }

                return result;
            }

            result.ResultObject = new { id = upd.ResultObject.Id, name = upd.ResultObject.Name, topic = upd.ResultObject.Topic, enabled = upd.ResultObject.Enabled };
            return result;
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
            Description = payload.Description,
            AttachmentAliases = payload.AttachmentAliases
        }, ct);

        if (!create.Success || create.ResultObject == null)
        {
            foreach (var msg in create.Messages)
            {
                result.Messages.Add(msg);
            }

            if (result.Success)
            {
                result.AddErrorMessage("Failed to create email configuration.");
            }

            return result;
        }

        result.ResultObject = new { id = create.ResultObject.Id, name = create.ResultObject.Name, topic = create.ResultObject.Topic, enabled = create.ResultObject.Enabled };
        return result;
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
        public string? Description { get; set; }
        public List<string>? AttachmentAliases { get; set; }
    }
}
