using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Umbraco.Cms.Core.Services;

namespace Merchello.Core.Mcp.Tools.Read;

public class SimulatePaymentWebhookMcpTool(
    IPaymentProviderManager paymentProviderManager,
    IMerchelloStoreSettingsService storeSettingsService,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IUserService? userService = null,
    IMerchelloPermissionEvaluator? permissionEvaluator = null) : IMcpTool
{
    public string Name => "simulate_payment_webhook";
    public string Description => "Simulates a template-generated test webhook event for a payment provider in Test Mode without mutating real live orders.";
    public string RequiredScope => McpScopes.ProvidersStage;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Providers.Manage];
    public bool IsStageTool => false;
    public bool ReadOnlyHint => false;
    public bool IdempotentHint => false;
    public string InputSchemaJson => """{"type":"object","required":["alias","eventType"],"properties":{"alias":{"type":"string"},"eventType":{"type":"string","description":"Webhook event template type supported by the provider."},"amount":{"type":"number","minimum":0.01,"default":10.0}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(["errorMessage"], StringComparer.OrdinalIgnoreCase);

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
        var eventType = McpToolJsonHelper.GetOptionalString(arguments, "eventType");
        if (string.IsNullOrWhiteSpace(alias) || string.IsNullOrWhiteSpace(eventType))
        {
            return McpToolResult.Error("invalid_params", "Both alias and eventType are required.");
        }

        var provider = await paymentProviderManager.GetProviderAsync(alias, requireEnabled: false, ct);
        if (provider == null || provider.Setting == null)
        {
            return McpToolResult.Error("not_found", $"Configured payment provider '{alias}' was not found.");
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
            return McpToolResult.Error("live_mode_blocked", $"Payment provider '{alias}' is in Live Mode. Webhook simulation is restricted to Test Mode.");
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var currency = runtime.Merchello.StoreCurrencyCode ?? "USD";

        try
        {
            var (payload, headers) = await provider.Provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
            {
                EventType = eventType,
                TransactionId = $"mcp_test_{Guid.NewGuid():N}",
                InvoiceId = Guid.NewGuid(),
                Amount = amount,
                Currency = currency
            }, ct);

            if (string.IsNullOrWhiteSpace(payload) || payload == "{}")
            {
                return McpToolResult.Ok(new
                {
                    success = false,
                    errorMessage = $"Provider '{alias}' does not support template webhook generation for '{eventType}'."
                });
            }

            headers["X-Merchello-Skip-Validation"] = "true";
            var result = await provider.Provider.ProcessWebhookAsync(payload, headers, ct);
            return McpToolResult.Ok(new
            {
                providerAlias = provider.Metadata.Alias,
                success = result.Success,
                eventTypeDetected = result.EventType?.ToString(),
                transactionId = result.TransactionId,
                amount = result.Amount,
                currencyCode = result.CurrencyCode ?? currency,
                errorMessage = result.ErrorMessage
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return McpToolResult.Ok(new
            {
                providerAlias = provider.Metadata.Alias,
                success = false,
                errorMessage = ex.Message
            });
        }
    }
}
