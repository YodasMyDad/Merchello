using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Authorization;
using Merchello.Core.HealthChecks.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Lists and runs registered Merchello store health checks.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetHealthChecks,
    "Get Merchello Health Checks",
    ScopeId = MerchelloAIConstants.ToolScopes.SetupRead,
    Tags = ["merchello", "health-checks", "diagnostics", "setup"])]
public sealed class GetHealthChecksTool(
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetHealthChecksArgs>
{
    public override string Description =>
        "Lists and runs Merchello store health checks (missing tax/shipping/warehouses, configuration diagnostics, product health) and returns actionable status results.";

    protected override string? DescribeInvocation(GetHealthChecksArgs args) =>
        string.IsNullOrWhiteSpace(args.Alias)
            ? "Running Merchello health checks"
            : $"Running Merchello health check '{args.Alias}'";

    protected override async Task<object> ExecuteAsync(
        GetHealthChecksArgs args,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Settings.Read))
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

        var healthCheckService = scope.ServiceProvider.GetRequiredService<IHealthCheckService>();
        var available = await healthCheckService.GetAvailableChecksAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(args.Alias))
        {
            var match = available.FirstOrDefault(c =>
                c.Alias.Equals(args.Alias.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                return MerchelloAIToolResults.NotFound($"Health check '{args.Alias}' was not found.");
            }

            if (!args.RunChecks)
            {
                return new { check = match };
            }

            var singleResult = await healthCheckService.RunCheckAsync(match.Alias, cancellationToken);
            return new
            {
                alias = match.Alias,
                name = MerchelloAIOutputSanitizer.RedactText(match.Name),
                description = MerchelloAIOutputSanitizer.RedactText(match.Description),
                status = singleResult.Status.ToString(),
                summary = MerchelloAIOutputSanitizer.WrapText(singleResult.Summary),
                affectedCount = singleResult.AffectedCount
            };
        }

        if (!args.RunChecks)
        {
            return new { checks = available };
        }

        var results = new List<object>();
        foreach (var check in available)
        {
            var res = await healthCheckService.RunCheckAsync(check.Alias, cancellationToken);
            results.Add(new
            {
                alias = check.Alias,
                name = MerchelloAIOutputSanitizer.RedactText(check.Name),
                description = MerchelloAIOutputSanitizer.RedactText(check.Description),
                status = res.Status.ToString(),
                summary = MerchelloAIOutputSanitizer.WrapText(res.Summary),
                affectedCount = res.AffectedCount
            });
        }

        return new
        {
            totalChecks = results.Count,
            checks = results
        };
    }
}
