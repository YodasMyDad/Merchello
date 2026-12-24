using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class SearchCustomersMcpTool(ICustomerService customerService) : IMcpTool
{
    public string Name => "search_customers";
    public string Description => "Searches active (non-anonymized) customers with PII-minimized summaries (max 25/page; never bulk exports PII).";
    public string RequiredScope => McpScopes.CustomersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Customers.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","properties":{"search":{"type":"string"},"page":{"type":"integer","minimum":1,"default":1},"pageSize":{"type":"integer","minimum":1,"maximum":25,"default":15}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["firstName", "lastName", "fullName", "tags"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        if (McpToolArgumentValidator.Validate(this, arguments) is { } invalidArguments)
        {
            return invalidArguments;
        }

        var page = await customerService.GetPagedAsync(new CustomerQueryParameters
        {
            Search = McpToolJsonHelper.GetOptionalString(arguments, "search"),
            Page = McpToolJsonHelper.GetInt(arguments, "page", 1, 1, 1000),
            PageSize = McpToolJsonHelper.GetInt(arguments, "pageSize", 15, 1, 25),
            IncludeAnonymized = false
        }, ct);

        var canReadOrders = McpOrderDetails.CanRead(context.Auth);
        return McpToolResult.Ok(new
        {
            page = page.Page,
            totalPages = page.TotalPages,
            totalItems = page.TotalItems,
            withheld = McpOrderDetails.GetWithheldNote(canReadOrders),
            items = page.Items.Select(c => new
            {
                c.Id,
                c.FirstName,
                c.LastName,
                maskedEmail = MaskEmail(c.Email),
                orderCount = canReadOrders ? c.OrderCount : (int?)null,
                c.HasAccountTerms,
                c.AcceptsMarketing,
                c.Tags,
                c.DateCreated
            }).ToList()
        });
    }

    internal static string? MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var at = email.IndexOf('@');
        if (at <= 1)
        {
            return "***";
        }

        return $"{email[0]}***{email[at..]}";
    }
}
