using System.Reflection;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp;

/// <summary>
/// Reflection security guardrail enforcing Layer 1 (architectural separation) and Layer 3
/// (permanently forbidden operations) across all MCP tools, scopes, and <see cref="McpActionKind"/> values.
/// </summary>
public class McpWriteForbiddenGuardTests
{
    private static readonly string[] ForbiddenTokens =
    [
        "refund",
        "capture_payment",
        "void_payment",
        "delete_order",
        "delete_invoice",
        "delete_customer",
        "erase_customer",
        "gdpr",
        "export_customer",
        "delete_product",
        "hard_delete",
        "commit_datasync",
        "rbac",
        "user_group",
        "appsettings",
        "execute_"
    ];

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
            lower.ShouldNotContain("deleteorder");
            lower.ShouldNotContain("deleteinvoice");
            lower.ShouldNotContain("deletecustomer");
            lower.ShouldNotContain("erase");
            lower.ShouldNotContain("gdpr");
            lower.ShouldNotContain("exportcustomer");
            lower.ShouldNotContain("deleteproduct");
            lower.ShouldNotContain("commitdatasync");
            lower.ShouldNotContain("rbac");
            lower.ShouldNotContain("usergroup");
            lower.ShouldNotContain("appsettings");
            lower.ShouldNotContain("execute");
        }
    }

    [Fact]
    public void AllDiscoveredMcpToolTypes_ContainZeroExecuteOrForbiddenTools()
    {
        var assemblies = new[]
        {
            typeof(IMcpTool).Assembly,
            typeof(Merchello.Controllers.McpEndpointController).Assembly
        };

        var toolTypes = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IMcpTool).IsAssignableFrom(t))
            .ToList();

        toolTypes.Count.ShouldBeGreaterThanOrEqualTo(40);

        foreach (var type in toolTypes)
        {
            var typeNameLower = type.Name.ToLowerInvariant();
            typeNameLower.ShouldNotStartWith("execute", Case.Insensitive, $"MCP must never expose execute_* tools ({type.Name}).");
            typeNameLower.ShouldNotContain("refund");
            typeNameLower.ShouldNotContain("erase");
            typeNameLower.ShouldNotContain("deleteorder");
            typeNameLower.ShouldNotContain("deletecustomer");
            typeNameLower.ShouldNotContain("deleteproduct");
            typeNameLower.ShouldNotContain("commitdatasync");
            typeNameLower.ShouldNotContain("exportcustomer");
            typeNameLower.ShouldNotContain("rbac");

            foreach (var forbidden in ForbiddenTokens)
            {
                typeNameLower.ShouldNotContain(
                    forbidden.Replace("_", string.Empty),
                    Case.Insensitive,
                    $"Forbidden tool type detected: {type.Name}");
            }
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
