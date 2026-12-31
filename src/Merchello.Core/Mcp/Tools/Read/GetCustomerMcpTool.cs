using System.Text.Json;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;

namespace Merchello.Core.Mcp.Tools.Read;

public class GetCustomerMcpTool(
    ICustomerService customerService,
    ICustomerSegmentService segmentService) : IMcpTool
{
    public string Name => "get_customer";
    public string Description => "Gets a PII-minimized customer profile with order count, tags, account terms, and segment memberships (never exposes vaulted payment tokens).";
    public string RequiredScope => McpScopes.CustomersRead;
    public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Customers.Read];
    public bool IsStageTool => false;
    public string InputSchemaJson => """{"type":"object","required":["customerId"],"properties":{"customerId":{"type":"string","format":"uuid"}}}""";
    public IReadOnlySet<string> UntrustedOutputKeys { get; } = new HashSet<string>(
        ["firstName", "lastName", "tags"],
        StringComparer.OrdinalIgnoreCase);

    public async Task<McpToolResult> ExecuteAsync(
        McpToolExecutionContext context,
        JsonElement arguments,
        CancellationToken ct = default)
    {
        var customerId = McpToolJsonHelper.GetOptionalGuid(arguments, "customerId");
        if (!customerId.HasValue)
        {
            return McpToolResult.Error("invalid_params", "A valid customerId UUID is required.");
        }

        var customer = await customerService.GetByIdAsync(customerId.Value, ct);
        if (customer == null || customer.IsAnonymized)
        {
            return McpToolResult.Error("not_found", $"Customer '{customerId}' was not found.");
        }

        var dto = await customerService.GetDtoByIdAsync(customerId.Value, ct);
        var segmentIds = await segmentService.GetCustomerSegmentIdsAsync(customerId.Value, ct);

        var canReadOrders = McpOrderDetails.CanRead(context.Auth);
        return McpToolResult.Ok(new
        {
            customer.Id,
            customer.FirstName,
            customer.LastName,
            maskedEmail = SearchCustomersMcpTool.MaskEmail(customer.Email),
            customer.AcceptsMarketing,
            customer.HasAccountTerms,
            customer.PaymentTermsDays,
            customer.CreditLimit,
            customer.TaxExempt,
            customer.Tags,
            orderCount = canReadOrders ? dto?.OrderCount ?? 0 : (int?)null,
            withheld = McpOrderDetails.GetWithheldNote(canReadOrders),
            segmentIds,
            customer.DateCreated
        });
    }
}
