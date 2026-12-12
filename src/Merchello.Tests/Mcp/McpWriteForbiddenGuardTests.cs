using System.Reflection;
using System.Runtime.CompilerServices;
using Merchello.AI.Tools;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Xunit;

namespace Merchello.Tests.Mcp;

/// <summary>
/// Reflection security guardrail enforcing Layer 1 (architectural separation) and Layer 3
/// (permanently forbidden operations) across all MCP tools, protocol names, Merchello.AI tools,
/// scopes, and <see cref="McpActionKind"/> values.
/// </summary>
public class McpWriteForbiddenGuardTests
{
    private static readonly string[] ForbiddenTokens =
    [
        "refund",
        "capture_payment",
        "void_payment",
        "cancel_order",
        "cancel_subscription",
        "charge",
        "delete_order",
        "delete_invoice",
        "delete_customer",
        "erase_customer",
        "anonymize",
        "gdpr",
        "export_customer",
        "delete_product",
        "hard_delete",
        "commit_datasync",
        "create_api_key",
        "revoke",
        "rbac",
        "user_group",
        "appsettings",
        "execute_"
    ];

    private static readonly string[] AllowedReadOnlyPrefixes =
    [
        "get_",
        "list_",
        "search_",
        "preview_"
    ];

    private static readonly HashSet<string> AuditedNonStageToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Read-only / diagnostic tools that do not start with get_/list_/search_/preview_
        "export_store_config",
        "run_health_check",
        "simulate_payment_webhook",
        "test_payment_provider",
        // Uncommitted draft-session DataSync cell editing only (cannot commit production data)
        "apply_datasync_autofix",
        "patch_datasync_session"
    };

    [Fact]
    public void McpActionKindEnum_ContainsZeroForbiddenOperations()
    {
        var names = Enum.GetNames<McpActionKind>();
        names.ShouldNotBeEmpty();

        foreach (var name in names)
        {
            var lower = name.ToLowerInvariant();
            lower.ShouldNotContain("refund");
            lower.ShouldNotContain("capturepayment");
            lower.ShouldNotContain("voidpayment");
            lower.ShouldNotContain("cancelorder");
            lower.ShouldNotContain("cancelsubscription");
            lower.ShouldNotContain("deleteorder");
            lower.ShouldNotContain("deleteinvoice");
            lower.ShouldNotContain("deletecustomer");
            lower.ShouldNotContain("erase");
            lower.ShouldNotContain("anonymize");
            lower.ShouldNotContain("gdpr");
            lower.ShouldNotContain("exportcustomer");
            lower.ShouldNotContain("deleteproduct");
            lower.ShouldNotContain("commitdatasync");
            lower.ShouldNotContain("createapikey");
            lower.ShouldNotContain("revoke");
            lower.ShouldNotContain("rbac");
            lower.ShouldNotContain("usergroup");
            lower.ShouldNotContain("appsettings");
            lower.ShouldNotContain("execute");
        }
    }

    [Fact]
    public void AllDiscoveredMcpToolTypes_AndProtocolNames_ContainZeroExecuteOrForbiddenTools()
    {
        var assemblies = new[]
        {
            typeof(IMcpTool).Assembly,
            typeof(Merchello.Controllers.McpEndpointController).Assembly
        };

        var toolTypes = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IMcpTool).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        toolTypes.Count.ShouldBeGreaterThanOrEqualTo(40);

        var seenProtocolNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var type in toolTypes)
        {
            var typeNameLower = type.Name.ToLowerInvariant();
            typeNameLower.ShouldNotStartWith("execute", Case.Insensitive, $"MCP must never expose execute_* tools ({type.Name}).");

            var uninitialized = (IMcpTool)RuntimeHelpers.GetUninitializedObject(type);
            var protocolName = uninitialized.Name;
            protocolName.ShouldNotBeNullOrWhiteSpace($"IMcpTool '{type.Name}' must expose a non-empty protocol Name.");
            seenProtocolNames.Add(protocolName).ShouldBeTrue($"Duplicate MCP protocol tool name '{protocolName}' on '{type.Name}'.");

            var protocolNameLower = protocolName.ToLowerInvariant();
            protocolNameLower.ShouldNotStartWith("execute", Case.Insensitive, $"MCP protocol tool '{protocolName}' ({type.Name}) must not execute writes.");

            foreach (var forbidden in ForbiddenTokens)
            {
                typeNameLower.ShouldNotContain(
                    forbidden.Replace("_", string.Empty),
                    Case.Insensitive,
                    $"Forbidden tool type detected: {type.Name}");
                protocolNameLower.ShouldNotContain(
                    forbidden,
                    Case.Insensitive,
                    $"Forbidden MCP protocol tool name detected: '{protocolName}' ({type.Name})");
            }

            var isAllowedConvention =
                protocolName.StartsWith("stage_", StringComparison.OrdinalIgnoreCase) ||
                AllowedReadOnlyPrefixes.Any(prefix => protocolName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                AuditedNonStageToolNames.Contains(protocolName);

            isAllowedConvention.ShouldBeTrue(
                $"MCP tool '{protocolName}' ({type.Name}) must use a read-only prefix (get_/list_/search_/preview_), 'stage_' prefix, or belong to AuditedNonStageToolNames.");
        }
    }

    [Fact]
    public void AllMerchelloAITools_ContainZeroForbiddenDestructiveOrPaymentExecutionTools()
    {
        var aiAssembly = typeof(GetOrderTool).Assembly;
        var aiToolTypes = aiAssembly
            .GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IAITool).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        aiToolTypes.Count.ShouldBeGreaterThanOrEqualTo(20);

        foreach (var type in aiToolTypes)
        {
            var attr = type.GetCustomAttribute<AIToolAttribute>();
            attr.ShouldNotBeNull($"Merchello.AI tool '{type.Name}' must declare [AITool].");

            var idLower = attr.Id.ToLowerInvariant();
            var typeNameLower = type.Name.ToLowerInvariant();

            idLower.ShouldNotStartWith("execute", Case.Insensitive, $"Merchello.AI tool '{attr.Id}' must not execute writes directly.");
            typeNameLower.ShouldNotStartWith("execute", Case.Insensitive, $"Merchello.AI tool type '{type.Name}' must not execute writes directly.");

            foreach (var forbidden in ForbiddenTokens)
            {
                typeNameLower.ShouldNotContain(
                    forbidden.Replace("_", string.Empty),
                    Case.Insensitive,
                    $"Forbidden Merchello.AI tool type detected: {type.Name}");
                idLower.ShouldNotContain(
                    forbidden,
                    Case.Insensitive,
                    $"Forbidden Merchello.AI tool ID detected: '{attr.Id}' ({type.Name})");
            }

            var isAllowedConvention =
                type.Name.StartsWith("Get", StringComparison.Ordinal) ||
                type.Name.StartsWith("List", StringComparison.Ordinal) ||
                type.Name.StartsWith("Search", StringComparison.Ordinal) ||
                type.Name.StartsWith("Stage", StringComparison.Ordinal);

            isAllowedConvention.ShouldBeTrue(
                $"Merchello.AI tool '{type.Name}' (id '{attr.Id}') must follow read-only (Get/List/Search) or staged (Stage) naming.");
        }
    }

    [Fact]
    public void McpScopes_ContainZeroForbiddenHighRiskScopes()
    {
        var forbiddenScopes = new[]
        {
            "payments:refund",
            "orders:delete",
            "customers:export",
            "customers:erase",
            "catalog:delete",
            "rbac:manage"
        };

        foreach (var forbidden in forbiddenScopes)
        {
            McpScopes.IsValid(forbidden).ShouldBeFalse();
            McpScopes.AllNames.ShouldNotContain(forbidden, StringComparer.OrdinalIgnoreCase);
        }
    }
}
