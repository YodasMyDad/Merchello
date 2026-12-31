using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.Mcp.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Returns available and configured Merchello providers across all 6 provider families with all sensitive secrets masked.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetProvidersOverview,
    "Get Merchello Providers Overview",
    ScopeId = MerchelloAIConstants.ToolScopes.SetupRead,
    Tags = ["merchello", "providers", "payments", "shipping", "tax", "setup"])]
public sealed class GetProvidersOverviewTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetProvidersOverviewArgs>
{
    public override string Description =>
        "Lists available and configured Merchello payment, shipping, tax, fulfilment, exchange-rate, and address-lookup providers. All sensitive API keys and secrets are strictly masked.";

    protected override string? DescribeInvocation(GetProvidersOverviewArgs args) =>
        $"Inspecting Merchello providers ({args.Category})";

    protected override async Task<object> ExecuteAsync(
        GetProvidersOverviewArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Settings.Read) &&
            !authorizer.HasPermission(MerchelloPermissions.Providers.Manage))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Settings.Read);
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            args.StoreKey,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return resolvedStore.ErrorResult;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        var inspector = scope.ServiceProvider.GetRequiredService<IMcpProviderInspectorService>();
        var category = string.IsNullOrWhiteSpace(args.Category) ? "all" : args.Category.Trim();
        if (!Categories.Contains(category, StringComparer.OrdinalIgnoreCase) &&
            !CategorySpellings.Contains(category, StringComparer.OrdinalIgnoreCase))
        {
            return MerchelloAIToolResults.InvalidArgument(
                $"Invalid category '{args.Category}'. Valid values: {string.Join(", ", Categories)}.");
        }

        var available = await inspector.ListAvailableProvidersAsync(category, cancellationToken);
        var configured = await inspector.ListConfiguredProvidersAsync(category, cancellationToken);

        var sanitizedConfigured = MerchelloAIOutputSanitizer.WrapUntrustedObject(
            configured,
            ConfiguredProviderUntrustedKeys,
            wrapDictionaryPropertiesNamed: ["settings"]);

        return new
        {
            category,
            available,
            configured = sanitizedConfigured
        };
    }

    private static readonly string[] Categories =
        ["all", "payment", "shipping", "tax", "fulfilment", "exchange-rate", "address-lookup", "search"];

    /// <summary>
    /// Other spellings that <see cref="IMcpProviderInspectorService"/> understands.
    /// </summary>
    private static readonly string[] CategorySpellings =
    [
        "payments", "fulfillment", "exchangerate", "exchange_rate", "exchange-rates",
        "addresslookup", "address_lookup", "search-providers", "search_provider"
    ];

    private static readonly HashSet<string> ConfiguredProviderUntrustedKeys = new(
        ["displayName", "name", "description"],
        StringComparer.OrdinalIgnoreCase);
}
