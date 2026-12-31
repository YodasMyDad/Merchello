using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Mcp.Tools.Read;

public class TestPaymentProviderMcpTool(
    IPaymentProviderManager paymentProviderManager,
    IMerchelloStoreSettingsService storeSettingsService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IUserService? userService = null,
    IMerchelloPermissionEvaluator? permissionEvaluator = null) : IMcpTool
{
    public string Name => "test_payment_provider";
    public string Description => "Runs a safe test-mode payment session check against a configured payment provider without charging real funds or exposing client secrets.";
    public string RequiredScope => McpScopes.ProvidersStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Providers.Manage];
    public bool IsStageTool => false;
    public bool ReadOnlyHint => false;
    public bool IdempotentHint => false;
    public bool OpenWorldHint => true;
    public string InputSchemaJson => """{"type":"object","required":["alias"],"properties":{"alias":{"type":"string","description":"Payment provider alias (e.g. stripe, paypal, manual)."},"amount":{"type":"number","minimum":0.01,"default":10.0},"currencyCode":{"type":"string","description":"Optional 3-letter ISO currency code; defaults to store currency."}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["errorMessage", "providerName"], StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var amount = McpToolJsonHelper.GetOptionalDecimal(arguments, "amount") ?? 10.00m;
        if (amount <= 0m)
        {
            return McpToolResult.Error("invalid_params", "amount must be greater than 0.");
        }

        var alias = McpToolJsonHelper.GetOptionalString(arguments, "alias");
        if (string.IsNullOrWhiteSpace(alias))
        {
            return McpToolResult.Error("invalid_params", "alias is required.");
        }

        var provider = await paymentProviderManager.GetProviderAsync(alias, requireEnabled: false, ct);
        if (provider == null)
        {
            return McpToolResult.Error("not_found", $"Payment provider '{alias}' was not found.");
        }

        if (provider.Setting == null)
        {
            return McpToolResult.Error("not_configured", $"Payment provider '{alias}' is not yet configured. Use stage_provider_handoff first.");
        }

        if (await McpGlobalProviderScopeGuard.EnsureAllowedAsync(
                provider.Setting.CredentialsStoreId,
                context,
                storeContext,
                multiStoreService,
                userService,
                permissionEvaluator,
                ct) is { } forbidden)
        {
            return forbidden;
        }

        if (!provider.Setting.IsTestMode)
        {
            return McpToolResult.Error("live_mode_blocked", $"Payment provider '{alias}' is currently in Live Mode. MCP test probes only run when the provider is in Test Mode.");
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var currencyCode = (McpToolJsonHelper.GetOptionalString(arguments, "currencyCode") ?? runtime.Merchello.StoreCurrencyCode ?? "USD").ToUpperInvariant();

        var testInvoiceId = Guid.NewGuid();
        var cleanBase = context.BaseUrl.TrimEnd('/');
        var paymentRequest = new PaymentRequest
        {
            InvoiceId = testInvoiceId,
            Amount = amount,
            Currency = currencyCode,
            ReturnUrl = $"{cleanBase}/umbraco/section/merchello/workspace/merchello-providers?test-return=true&sessionId={testInvoiceId}",
            CancelUrl = $"{cleanBase}/umbraco/section/merchello/workspace/merchello-providers?test-cancel=true&sessionId={testInvoiceId}",
            Description = "MCP test payment session",
            IsTestMode = true
        };

        try
        {
            var session = await provider.Provider.CreatePaymentSessionAsync(paymentRequest, ct);
            return McpToolResult.Ok(new
            {
                providerAlias = provider.Metadata.Alias,
                providerName = provider.DisplayName,
                isTestMode = provider.Setting.IsTestMode,
                isEnabled = provider.IsEnabled,
                isSuccessful = session.Success,
                integrationType = session.IntegrationType.ToString(),
                methodAlias = session.MethodAlias,
                hasSessionId = !string.IsNullOrWhiteSpace(session.SessionId),
                hasRedirectUrl = !string.IsNullOrWhiteSpace(session.RedirectUrl),
                hasClientSecret = !string.IsNullOrWhiteSpace(session.ClientSecret),
                hasClientToken = !string.IsNullOrWhiteSpace(session.ClientToken),
                errorCode = session.ErrorCode,
                errorMessage = session.ErrorMessage
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return McpToolResult.Ok(new
            {
                providerAlias = provider.Metadata.Alias,
                providerName = provider.DisplayName,
                isTestMode = provider.Setting.IsTestMode,
                isSuccessful = false,
                errorMessage = ex.Message
            });
        }
    }
}
