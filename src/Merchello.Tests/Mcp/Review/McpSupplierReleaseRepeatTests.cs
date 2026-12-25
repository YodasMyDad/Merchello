using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Tests.Http;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Mcp.Review;

/// <summary>What a person can do after a release whose outcome was not saved.</summary>
[Collection(HttpTestCollection.Name)]
public class McpSupplierReleaseRepeatTests(MerchelloHttpFixture site, ITestOutputHelper output)
{
    private const McpActionKind Kind = McpActionKind.ReleaseSupplierFulfilment;
    private readonly McpProposalReviewHost _host = new(site);

    /// <summary>
    /// A person can release the order again in the Backoffice. After 15 minutes, that finds the email of the first release
    /// and saves it with the order. The supplier does not get a second one.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    public async Task Backoffice_CanReleaseAfterAnUncertainRelease(int minutes)
    {
        // The interruption is a trigger of SQLite
        if (ServiceTestFixture.UsesSqlServer)
        {
            return;
        }

        var (orderId, arguments) = await UncertainAsync(minutes);
        (await _host.RefusedAsync(Kind, arguments)).ShouldContain("Backoffice");
        using var client = await site.CreateAdministratorClientAsync();
        using var response = await client.PostAsync($"/umbraco/api/v1/orders/{orderId}/fulfillment/release", null);
        var body = await response.Content.ReadAsStringAsync();
        output.WriteLine($"after {minutes} min: {(int)response.StatusCode} {body} emails {await CountAsync(orderId)}");
        response.IsSuccessStatusCode.ShouldBeTrue(body);
        JsonDocument.Parse(body).RootElement.GetProperty("released").GetBoolean().ShouldBe(minutes > 0);
        (await CountAsync(orderId)).ShouldBe(1);
    }

    [Fact]
    public async Task AnUncertainRelease_IsNotSentAgainByTheRetryJob()
    {
        // The interruption is a trigger of SQLite
        if (ServiceTestFixture.UsesSqlServer)
        {
            return;
        }

        var (orderId, _) = await UncertainAsync(16);
        await using var scope = site.Services.CreateAsyncScope();
        var ready = await scope.ServiceProvider.GetRequiredService<IFulfilmentService>().GetOrdersReadyForRetryAsync();
        ready.ShouldContain(o => o.Id == orderId);
        await scope.ServiceProvider.GetRequiredService<IFulfilmentSubmissionService>().RetryOrderAsync(orderId);

        (await CountAsync(orderId)).ShouldBe(1);
        (await _host.QueryAsync(db => db.Orders.Where(o => o.Id == orderId).Select(o => o.FulfilmentProviderReference).SingleAsync()))!
            .ShouldStartWith("email:");
    }

    /// <summary>An order that nobody released yet, in any open status, is not refused as "released before".</summary>
    [Theory]
    [InlineData(OrderStatus.Pending)]
    [InlineData(OrderStatus.ReadyToFulfill)]
    [InlineData(OrderStatus.Processing)]
    public async Task AFirstRelease_IsAccepted(OrderStatus status)
    {
        var arguments = await PrepareAsync();
        var orderId = OrderOf(arguments);
        await _host.QueryAsync(db => db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, status)));
        await _host.ChangeAsync(Kind, arguments);
        (await CountAsync(orderId)).ShouldBe(1);
    }

    /// <summary>
    /// Four people approve two proposals for the same order at the same moment. One of them releases the order, once.
    /// </summary>
    [Fact]
    public async Task ManyApprovals_SendExactlyOneEmail()
    {
        var arguments = await PrepareAsync();
        var orderId = OrderOf(arguments);
        var one = await _host.StageAsync(Kind, arguments);
        var two = await _host.StageAsync(Kind, arguments);
        var results = await Task.WhenAll(new[] { one, two, one, two }.Select(p => Task.Run(() => new McpProposalReviewHost(site).ApplyAsync(p))));
        results.Count(r => r.Succeeded).ShouldBe(1, string.Join(" | ", results.Select(r => r.ErrorMessage)));
        results.ShouldAllBe(r => r.Succeeded || !r.ErrorMessage!.Contains("not certain"));
        (await CountAsync(orderId)).ShouldBe(1);
    }

    private async Task<(Guid OrderId, object Arguments)> UncertainAsync(int minutes)
    {
        var arguments = await PrepareAsync();
        var orderId = OrderOf(arguments);
        var proposal = await _host.StageAsync(Kind, arguments);
        await SqlAsync("CREATE TABLE r2_n (n INTEGER)");
        await SqlAsync("CREATE TRIGGER r2_o BEFORE UPDATE ON merchelloOrders BEGIN INSERT INTO r2_n VALUES (1); SELECT CASE WHEN (SELECT COUNT(*) FROM r2_n) > 1 THEN RAISE(FAIL, 'r2 stop') END; END");
        try
        {
            var result = await _host.ApplyAsync(proposal);
            result.Succeeded.ShouldBeFalse();
            result.ErrorMessage!.ShouldContain("not certain");
            output.WriteLine(result.ErrorMessage);
        }
        finally
        {
            await SqlAsync("DROP TRIGGER r2_o");
            await SqlAsync("DROP TABLE r2_n");
        }

        (await CountAsync(orderId)).ShouldBe(1);
        if (minutes > 0)
        {
            var then = DateTime.UtcNow.AddMinutes(-minutes);
            await _host.QueryAsync(db => db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(s => s.SetProperty(o => o.DateUpdated, then)));
        }

        return (orderId, arguments);
    }

    private Task<object> PrepareAsync() => McpProposalScenarios.All.Single(s => s.Name == "supplier fulfilment").PrepareAsync(_host);

    private Task<int> SqlAsync(string sql) => _host.QueryAsync(db => db.Database.ExecuteSqlRawAsync(sql));

    private Task<int> CountAsync(Guid orderId) =>
        _host.QueryAsync(db => db.OutboundDeliveries.CountAsync(d => d.EntityId == orderId && d.Topic == "fulfilment.supplier_order"));

    private static Guid OrderOf(object arguments) => (Guid)arguments.GetType().GetProperty("orderId")!.GetValue(arguments)!;
}
