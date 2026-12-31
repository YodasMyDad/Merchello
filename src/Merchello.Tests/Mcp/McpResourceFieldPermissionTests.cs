using System.Text.Json;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Resources;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Mcp;

/// <summary>
/// A resource leaves out what needs another permission than the resource itself.
/// </summary>
[Collection("Integration Tests")]
public class McpResourceFieldPermissionTests(ServiceTestFixture fixture) : IAsyncLifetime
{
    private Guid _invoiceId;
    private Guid _customerId;

    public async Task InitializeAsync()
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var data = fixture.CreateDataBuilder();
        data.CreateProduct();
        var invoice = data.CreateInvoice("alice@secret.example", total: 40m);
        invoice.BillingAddress.Name = "Alice Secret";
        await data.SaveChangesAsync();
        _invoiceId = invoice.Id;
        _customerId = invoice.CustomerId;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Order_ShowsTheCustomerOnlyWithTheCustomersScopeAndPermission()
    {
        var uri = $"merchello://orders/{_invoiceId}";
        (string[] Scopes, string[] Permissions)[] callers =
        [
            ([McpScopes.OrdersRead], [MerchelloPermissions.Orders.Read]),
            ([McpScopes.OrdersRead], [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Read]),
            ([McpScopes.OrdersRead, McpScopes.CustomersRead], [MerchelloPermissions.Orders.Read])
        ];
        foreach (var (scopes, permissions) in callers)
        {
            var restricted = await ReadAsync(uri, scopes, permissions);
            restricted.GetRawText().ShouldNotContain("Alice");
            restricted.GetProperty("withheld").GetString()!.ShouldContain("customers:read");
        }

        var full = await ReadAsync(
            uri, [McpScopes.OrdersRead, McpScopes.CustomersRead], [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Read]);
        full.GetProperty("customerName").GetString()!.ShouldContain("Alice Secret");
    }

    [Fact]
    public async Task Customer_ShowsTheNumberOfOrdersOnlyWithTheOrdersScopeAndPermission()
    {
        var uri = $"merchello://customers/{_customerId}";
        string[] permissions = [MerchelloPermissions.Customers.Read, MerchelloPermissions.Orders.Read];
        foreach (var restricted in new[]
        {
            await ReadAsync(uri, [McpScopes.CustomersRead], permissions),
            await ReadAsync(uri, [McpScopes.CustomersRead, McpScopes.OrdersRead], [MerchelloPermissions.Customers.Read])
        })
        {
            restricted.GetProperty("orderCount").ValueKind.ShouldBe(JsonValueKind.Null);
            restricted.GetProperty("withheld").GetString()!.ShouldContain("orders:read");
        }

        var full = await ReadAsync(uri, [McpScopes.CustomersRead, McpScopes.OrdersRead], permissions);
        full.GetProperty("orderCount").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task StoreOverview_CountsProductsOnlyForReportsOrCatalog()
    {
        var restricted = await ReadAsync(McpResourceProvider.StoreOverviewUri, [McpScopes.SetupRead], [MerchelloPermissions.Settings.Read]);
        restricted.GetProperty("withheld").GetString()!.ShouldContain("catalog:read");
        var settingsOnly = restricted.GetProperty("counts");
        settingsOnly.GetProperty("productRoots").ValueKind.ShouldBe(JsonValueKind.Null);
        settingsOnly.GetProperty("variants").ValueKind.ShouldBe(JsonValueKind.Null);
        settingsOnly.GetProperty("warehouses").GetInt32().ShouldBe(0);

        var reports = await ReadCountsAsync([McpScopes.AnalyticsRead], [MerchelloPermissions.Reports.Read]);
        reports.GetProperty("productRoots").GetInt32().ShouldBe(1);
        var catalog = await ReadCountsAsync(
            [McpScopes.SetupRead, McpScopes.CatalogRead], [MerchelloPermissions.Settings.Read, MerchelloPermissions.Catalog.Read]);
        catalog.GetProperty("variants").GetInt32().ShouldBe(1);
    }

    private async Task<JsonElement> ReadCountsAsync(string[] scopes, string[] permissions) =>
        (await ReadAsync(McpResourceProvider.StoreOverviewUri, scopes, permissions)).GetProperty("counts");

    private async Task<JsonElement> ReadAsync(string uri, string[] scopes, string[] permissions)
    {
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloStoreRuntimeSettings());
        var services = new ServiceCollection()
            .AddSingleton(fixture.GetService<IInvoiceService>())
            .AddSingleton(fixture.GetService<IPaymentService>())
            .AddSingleton(fixture.GetService<ICustomerService>())
            .BuildServiceProvider();
        var provider = new McpResourceProvider(fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), settings.Object, services);
        var auth = new AuthenticatedMcpContext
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
        };

        var (found, authorized, _, text, _) = await provider.ReadResourceAsync(uri, auth, "https://shop.example.com");
        (found && authorized).ShouldBeTrue();
        return JsonDocument.Parse(text!).RootElement;
    }
}
