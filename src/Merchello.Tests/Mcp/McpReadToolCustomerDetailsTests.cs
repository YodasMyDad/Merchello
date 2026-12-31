using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp;

/// <summary>
/// The order tools ask for permission to read orders. Who the customer is needs the permission for customers as well.
/// </summary>
[Collection("Integration Tests")]
public class McpReadToolCustomerDetailsTests(ServiceTestFixture fixture) : IAsyncLifetime
{
    private const string CustomerName = "Alice Secret";
    private const string CustomerEmail = "alice@secret.example";
    private const string PersonalMessage = "Happy birthday from Bob";

    private Guid _invoiceId;
    private Guid _customerId;
    private readonly Guid _draftOrderId = Guid.NewGuid();
    private readonly Guid _subscriptionId = Guid.NewGuid();
    private readonly Guid _giftCardId = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var builder = fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Warehouse", "US");
        var product = builder.CreateProduct("Coffee", builder.CreateProductRoot("Coffee"), price: 40m);
        var customer = builder.CreateCustomer(CustomerEmail, "Alice", "Secret");
        var invoice = builder.CreateInvoice(CustomerEmail, total: 40m, customer: customer);
        invoice.BillingAddress.Name = CustomerName;
        invoice.ShippingAddress.Name = CustomerName;
        builder.CreateOrder(invoice, warehouse);
        await builder.SaveChangesAsync();
        _invoiceId = invoice.Id;
        _customerId = customer.Id;

        await using var db = fixture.CreateDbContext();
        db.DraftOrders.Add(new DraftOrder
        {
            Id = _draftOrderId,
            DraftNumber = "DRF-1",
            CustomerId = customer.Id,
            CustomerEmail = CustomerEmail,
            CurrencyCode = "USD",
            CurrencySymbol = "$",
            BillingAddress = new Address { Name = CustomerName, Email = CustomerEmail }
        });
        db.Subscriptions.Add(new Subscription
        {
            Id = _subscriptionId,
            CustomerId = customer.Id,
            ProductId = product.Id,
            PlanName = "Monthly coffee",
            ProviderSubscriptionId = "sub_1",
            PaymentProviderAlias = "stripe",
            Status = SubscriptionStatus.Active,
            CurrencyCode = "USD",
            BillingInterval = BillingInterval.Monthly,
            BillingIntervalCount = 1,
            Quantity = 1
        });
        db.AbandonedCheckouts.Add(new AbandonedCheckout
        {
            Id = Guid.NewGuid(),
            Email = CustomerEmail,
            CustomerName = CustomerName,
            Status = AbandonedCheckoutStatus.Abandoned,
            CurrencyCode = "USD"
        });
        db.GiftCards.Add(new GiftCard
        {
            Id = _giftCardId,
            Code = "GC-1234-5678",
            CardType = GiftCardType.Digital,
            Status = GiftCardStatus.Active,
            CurrencyCode = "USD",
            RecipientEmail = CustomerEmail,
            RecipientName = CustomerName,
            PersonalMessage = PersonalMessage
        });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public static TheoryData<string> OrderTools() =>
    [
        "get_order", "search_orders", "get_draft_order", "search_draft_orders", "get_subscription",
        "search_subscriptions", "get_gift_card", "search_gift_cards", "get_abandoned_checkouts"
    ];

    [Theory]
    [MemberData(nameof(OrderTools))]
    public async Task OrdersPermissionOnly_LeavesTheCustomerOutAndSaysSo(string toolName)
    {
        // The user may see customers, but the connection was not given that scope, and the other way around.
        (string[] Scopes, string[] Permissions)[] callers =
        [
            ([McpScopes.OrdersRead], [MerchelloPermissions.Orders.Read]),
            ([McpScopes.OrdersRead], [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Read]),
            ([McpScopes.OrdersRead, McpScopes.CustomersRead], [MerchelloPermissions.Orders.Read])
        ];
        foreach (var (scopes, permissions) in callers)
        {
            var json = await RunAsync(toolName, scopes, permissions);

            json.ShouldNotContain(CustomerName);
            json.ShouldNotContain(PersonalMessage);
            json.ShouldNotContain(CustomerEmail);
            json.ShouldContain("customers:read");
        }
    }

    [Theory]
    [MemberData(nameof(OrderTools))]
    public async Task CustomersPermissionToo_ShowsTheCustomer(string toolName)
    {
        var json = await RunAsync(toolName, AllScopes, AllPermissions);

        json.ShouldContain(CustomerName);
        json.ShouldContain("\"withheld\":null");
    }

    [Theory]
    [InlineData("get_customer")]
    [InlineData("search_customers")]
    public async Task CustomerTools_ShowTheNumberOfOrdersOnlyWithTheOrdersPermission(string toolName)
    {
        (string[] Scopes, string[] Permissions)[] callers =
        [
            ([McpScopes.CustomersRead], [MerchelloPermissions.Customers.Read]),
            ([McpScopes.CustomersRead], AllPermissions),
            (AllScopes, [MerchelloPermissions.Customers.Read])
        ];
        foreach (var (scopes, permissions) in callers)
        {
            var json = await RunAsync(toolName, scopes, permissions);
            json.ShouldContain("\"orderCount\":null");
            json.ShouldContain("orders:read");
        }

        var full = await RunAsync(toolName, AllScopes, AllPermissions);
        full.ShouldContain("\"orderCount\":1");
        full.ShouldContain("\"withheld\":null");
    }

    [Theory]
    [InlineData("search_orders", CustomerName)]
    [InlineData("search_draft_orders", CustomerName)]
    [InlineData("search_subscriptions", CustomerEmail)]
    [InlineData("search_gift_cards", CustomerName)]
    public async Task Search_FindsACustomerOnlyWithTheCustomersPermission(string toolName, string search)
    {
        var arguments = JsonSerializer.Serialize(new { search });

        (await RunAsync(toolName, AllScopes, AllPermissions, arguments)).ShouldContain("\"totalItems\":1");
        (await RunAsync(toolName, [McpScopes.OrdersRead], [MerchelloPermissions.Orders.Read], arguments)).ShouldContain("\"totalItems\":0");
    }

    private static readonly string[] AllScopes = [McpScopes.OrdersRead, McpScopes.CustomersRead];
    private static readonly string[] AllPermissions = [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Read];

    private async Task<string> RunAsync(string toolName, string[] scopes, string[] permissions, string? arguments = null)
    {
        var orders = fixture.GetService<IInvoiceService>();
        var payments = fixture.GetService<IPaymentService>();
        var drafts = fixture.GetService<IDraftOrderService>();
        var subscriptions = fixture.GetService<ISubscriptionService>();
        var giftCards = fixture.GetService<IGiftCardService>();
        (IMcpTool tool, object defaults) = toolName switch
        {
            "get_order" => ((IMcpTool)new GetOrderMcpTool(orders, payments), (object)new { invoiceId = _invoiceId }),
            "search_orders" => (new SearchOrdersMcpTool(orders, payments), new { }),
            "get_draft_order" => (new GetDraftOrderMcpTool(drafts), new { draftOrderId = _draftOrderId }),
            "search_draft_orders" => (new SearchDraftOrdersMcpTool(drafts), new { }),
            "get_subscription" => (new GetSubscriptionMcpTool(subscriptions), new { subscriptionId = _subscriptionId }),
            "search_subscriptions" => (new SearchSubscriptionsMcpTool(subscriptions), new { }),
            "get_gift_card" => (new GetGiftCardMcpTool(giftCards), new { giftCardId = _giftCardId }),
            "get_customer" => (
                new GetCustomerMcpTool(fixture.GetService<ICustomerService>(), fixture.GetService<ICustomerSegmentService>()),
                new { customerId = _customerId }),
            "search_customers" => (new SearchCustomersMcpTool(fixture.GetService<ICustomerService>()), new { }),
            "search_gift_cards" => (new SearchGiftCardsMcpTool(giftCards), new { }),
            _ => (new GetAbandonedCheckoutsMcpTool(fixture.GetService<IAbandonedCheckoutService>()), new { })
        };
        var context = new McpToolExecutionContext
        {
            Auth = new AuthenticatedMcpContext
            {
                CredentialKind = "api_key",
                CredentialId = "1",
                CredentialPrefix = "test",
                UserKey = Guid.NewGuid(),
                UserName = "tester",
                GrantedScopes = scopes.ToHashSet(),
                EffectiveScopes = scopes.ToHashSet(),
                EffectivePermissions = permissions.ToHashSet(),
                AllowWriteProposals = false
            },
            BaseUrl = "https://shop.example.com",
            RequestId = "customer-details"
        };

        var result = await tool.ExecuteAsync(context, JsonDocument.Parse(arguments ?? JsonSerializer.Serialize(defaults)).RootElement);
        result.IsError.ShouldBeFalse();
        return JsonSerializer.Serialize(result.Data);
    }
}
