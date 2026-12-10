using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class ListDocumentTemplatesMcpTool(IDocumentTemplateService documentTemplateService) : IMcpTool
{
    public string Name => "list_document_templates";
    public string Description => "Lists configured print (PDF invoices, packing slips, pick lists) and export (CSV/XML) document templates for the active store.";
    public string RequiredScope => McpScopes.SetupRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"templateType":{"type":"string","enum":["Print","Export"]}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["name", "alias", "description"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        DocumentTemplateType? templateType = null;
        var typeRaw = McpToolJsonHelper.GetOptionalString(arguments, "templateType");
        if (!string.IsNullOrWhiteSpace(typeRaw))
        {
            if (!Enum.TryParse<DocumentTemplateType>(typeRaw, ignoreCase: true, out var parsed))
            {
                return McpToolResult.Error("invalid_params", $"Unknown templateType '{typeRaw}'. Use 'Print' or 'Export'.");
            }
            templateType = parsed;
        }

        var templates = await documentTemplateService.GetAllAsync(templateType, ct);
        return McpToolResult.Ok(new
        {
            count = templates.Count,
            templates = templates.Select(t => new
            {
                t.Id,
                t.Alias,
                t.Name,
                t.Description,
                templateType = t.TemplateType.ToString(),
                entityType = t.EntityType.ToString(),
                outputFormat = t.OutputFormat.ToString(),
                t.ViewPath,
                hasInlineTemplate = !string.IsNullOrWhiteSpace(t.TemplateContent),
                t.IsDefault,
                t.IsEnabled,
                t.SortOrder
            }).ToList()
        });
    }
}
