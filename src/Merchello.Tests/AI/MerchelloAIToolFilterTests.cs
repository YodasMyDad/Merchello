using System.Text.Json;
using Merchello.AI.Security;
using Merchello.AI.Tools;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Returns.Models;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.AI.Core.Tools;
using Xunit;

namespace Merchello.Tests.AI;

/// <summary>
/// A filter that a tool cannot use must give an error. If the tool ignored it, the assistant would present the
/// unfiltered list as the answer.
/// </summary>
public class MerchelloAIToolFilterTests
{
    public static TheoryData<string> Filters() =>
    [
        "orders.paymentStatus", "orders.fulfillmentStatus", "returns.status", "returns.returnType", "products.stockStatus",
        "products.availability", "draftOrders.status", "giftCards.status", "subscriptions.status", "discounts.status",
        "abandonedCheckouts.status"
    ];

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task UnknownValue_IsAnErrorThatNamesTheAllowedValues(string filter)
    {
        // Enum.TryParse takes a number for any enum, and a list of names.
        foreach (var value in new[] { "Bogus", "99", "0", "Active,Expired" })
        {
            var (tool, args, allowed) = Create(filter, value);

            var error = (await RunAsync(tool, args)).GetProperty("error").GetString()!;

            error.ShouldContain($"Invalid {filter.Split('.')[1]} '{value}'");
            allowed.ShouldAllBe(name => error.Contains(name));
        }
    }

    [Fact]
    public async Task UnknownProviderCategory_IsAnErrorThatNamesTheAllowedValues()
    {
        var error = (await RunAsync(sf => new GetProvidersOverviewTool(sf), new GetProvidersOverviewArgs("carriers")))
            .GetProperty("error").GetString()!;

        error.ShouldContain("Invalid category 'carriers'");
        error.ShouldContain("shipping");
        error.ShouldContain("address-lookup");
    }

    [Theory]
    [InlineData("Payment")]
    [InlineData("exchange_rate")]
    [InlineData("search")]
    [InlineData("all")]
    public async Task KnownProviderCategory_IsAccepted(string category)
    {
        var result = await RunAsync(sf => new GetProvidersOverviewTool(sf), new GetProvidersOverviewArgs(category));

        result.TryGetProperty("error", out _).ShouldBeFalse();
    }

    private static (Func<IServiceScopeFactory, IAITool> Tool, object Args, string[] Allowed) Create(string filter, string value) =>
        filter switch
        {
            "orders.paymentStatus" => (sf => new SearchOrdersTool(sf), new SearchOrdersArgs(PaymentStatus: value), Enum.GetNames<InvoicePaymentStatusFilter>()),
            "orders.fulfillmentStatus" => (sf => new SearchOrdersTool(sf), new SearchOrdersArgs(FulfillmentStatus: value), Enum.GetNames<InvoiceFulfillmentStatusFilter>()),
            "returns.status" => (sf => new SearchReturnsTool(sf), new SearchReturnsArgs(Status: value), Enum.GetNames<ReturnStatus>()),
            "returns.returnType" => (sf => new SearchReturnsTool(sf), new SearchReturnsArgs(ReturnType: value), Enum.GetNames<ReturnType>()),
            "products.stockStatus" => (sf => new SearchProductsTool(sf), new SearchProductsArgs(StockStatus: value), Enum.GetNames<ProductStockStatusFilter>()),
            "products.availability" => (sf => new SearchProductsTool(sf), new SearchProductsArgs(Availability: value), Enum.GetNames<ProductAvailabilityFilter>()),
            "draftOrders.status" => (sf => new SearchDraftOrdersTool(sf), new SearchDraftOrdersArgs(Status: value), Enum.GetNames<DraftOrderStatus>()),
            "giftCards.status" => (sf => new SearchGiftCardsTool(sf), new SearchGiftCardsArgs(Status: value), Enum.GetNames<GiftCardStatus>()),
            "subscriptions.status" => (sf => new SearchSubscriptionsTool(sf), new SearchSubscriptionsArgs(Status: value), Enum.GetNames<SubscriptionStatus>()),
            "discounts.status" => (sf => new GetDiscountsTool(sf), new GetDiscountsArgs(Status: value), Enum.GetNames<DiscountStatus>()),
            "abandonedCheckouts.status" => (sf => new GetAbandonedCheckoutsTool(sf), new GetAbandonedCheckoutsArgs(Status: value), Enum.GetNames<AbandonedCheckoutStatus>()),
            _ => throw new ArgumentOutOfRangeException(nameof(filter), filter, null)
        };

    private static async Task<JsonElement> RunAsync(Func<IServiceScopeFactory, IAITool> createTool, object args)
    {
        var authorizer = new Mock<IMerchelloAIToolAuthorizer>();
        authorizer.Setup(a => a.CanAccessMerchello()).Returns(true);
        authorizer.Setup(a => a.HasPermission(It.IsAny<string>())).Returns(true);
        authorizer.Setup(a => a.IsAdministrator()).Returns(true);
        authorizer.Setup(a => a.HasStoreAccessAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var inspector = new Mock<IMcpProviderInspectorService>();
        inspector.Setup(i => i.ListAvailableProvidersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new { });
        inspector.Setup(i => i.ListConfiguredProvidersAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new { });

        var services = new ServiceCollection();
        services.AddScoped(_ => authorizer.Object);
        services.AddScoped(_ => inspector.Object);
        services.AddScoped(_ => new Mock<ISubscriptionService>().Object);
        await using var provider = services.BuildServiceProvider();
        var tool = createTool(provider.GetRequiredService<IServiceScopeFactory>());
        return JsonSerializer.SerializeToElement(await tool.ExecuteAsync(args, CancellationToken.None));
    }
}
