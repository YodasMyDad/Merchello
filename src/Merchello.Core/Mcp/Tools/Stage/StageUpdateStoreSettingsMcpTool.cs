using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services.Interfaces;

namespace Merchello.Core.Mcp.Tools.Stage;

public class StageUpdateStoreSettingsMcpTool(IMcpProposalService proposalService) : IMcpTool
{
    public string Name => "stage_update_store_settings";

    public string Description =>
        "Stages a partial patch to store settings (store identity, policies URLs, checkout branding/terms, email sender/theme, low-stock threshold, invoice reminders, abandoned checkout schedule) for human review in Backoffice. Respects currency lock and never modifies MCP server settings.";

    public string RequiredScope => McpScopes.SetupStage;

    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];

    public bool IsStageTool => true;

    public string InputSchemaJson =>
        """{"type":"object","properties":{"store":{"type":"object","properties":{"name":{"type":"string"},"email":{"type":"string"},"phone":{"type":"string"},"websiteUrl":{"type":"string"},"address":{"type":"string"},"invoiceNumberPrefix":{"type":"string"},"displayPricesIncTax":{"type":"boolean"},"showStockLevels":{"type":"boolean"},"lowStockThreshold":{"type":"integer","minimum":0},"storeCurrencyCode":{"type":"string"},"defaultShippingCountry":{"type":"string"}}},"policies":{"type":"object","properties":{"termsUrl":{"type":"string"},"privacyUrl":{"type":"string"}}},"checkout":{"type":"object","properties":{"headerBackgroundColor":{"type":"string"},"logoPosition":{"type":"string"},"logoMaxWidth":{"type":"integer"},"primaryColor":{"type":"string"},"accentColor":{"type":"string"},"backgroundColor":{"type":"string"},"textColor":{"type":"string"},"errorColor":{"type":"string"},"headingFontFamily":{"type":"string"},"bodyFontFamily":{"type":"string"},"billingPhoneRequired":{"type":"boolean"},"confirmationRedirectUrl":{"type":"string"},"orderTerms":{"type":"object","properties":{"showCheckbox":{"type":"boolean"},"checkboxText":{"type":"string"},"checkboxRequired":{"type":"boolean"}}}}},"email":{"type":"object","properties":{"defaultFromAddress":{"type":"string"},"defaultFromName":{"type":"string"},"theme":{"type":"object","properties":{"primaryColor":{"type":"string"},"textColor":{"type":"string"},"backgroundColor":{"type":"string"},"fontFamily":{"type":"string"},"secondaryTextColor":{"type":"string"},"contentBackgroundColor":{"type":"string"}}}}},"invoiceReminders":{"type":"object","properties":{"reminderDaysBeforeDue":{"type":"integer"},"overdueReminderIntervalDays":{"type":"integer"},"maxOverdueReminders":{"type":"integer"},"checkIntervalHours":{"type":"integer"}}},"abandonedCheckout":{"type":"object","properties":{"abandonmentThresholdHours":{"type":"number"},"recoveryExpiryDays":{"type":"integer"},"checkIntervalMinutes":{"type":"integer"},"firstEmailDelayHours":{"type":"integer"},"reminderEmailDelayHours":{"type":"integer"},"finalEmailDelayHours":{"type":"integer"},"maxRecoveryEmails":{"type":"integer"}}}}}""";

    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default) =>
        McpStageToolHelper.StageAsync(proposalService, McpActionKind.UpdateStoreSettings, context, arguments, ct);
}
