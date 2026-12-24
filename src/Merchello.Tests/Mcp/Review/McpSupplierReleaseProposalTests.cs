using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Mcp.Models;
using Merchello.Tests.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Mcp.Review;

/// <summary>
/// The supplier is contacted before the outcome is saved. The answer says what is certain, and a repeat does not order twice.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class McpSupplierReleaseProposalTests(MerchelloHttpFixture site)
{
    private const McpActionKind Kind = McpActionKind.ReleaseSupplierFulfilment;

    private readonly McpProposalReviewHost _host = new(site);

    [Fact]
    public async Task ATimeout_IsAnUnknownOutcome_AndARepeatIsRefused()
    {
        var arguments = await PrepareAsync(_host);
        var proposal = await _host.StageAsync(Kind, arguments);

        var result = await _host.ApplyAsync<IFulfilmentSubmissionService>(
            proposal,
            nameof(IFulfilmentSubmissionService.SubmitOrderAsync),
            () => throw new TimeoutException("The provider did not answer."));

        result.Succeeded.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("It is not certain whether the supplier received this order.");
        result.ErrorMessage!.ShouldContain("ask the supplier");
        result.ErrorMessage!.ShouldNotContain("not released");
        result.ErrorMessage!.ShouldNotContain("Nothing was sent");
        (await _host.RefusedAsync(Kind, arguments)).ShouldContain("its outcome is not certain");
    }

    [Fact]
    public async Task AReleaseWithoutASavedOutcome_IsFoundByARepeat()
    {
        var arguments = await PrepareAsync(_host);
        var orderId = OrderOf(arguments);
        var stagedBefore = await _host.StageAsync(Kind, arguments);
        await _host.ChangeAsync(Kind, arguments);

        // As after a crash between the message to the supplier and the save
        await _host.QueryAsync(db => db.Orders.Where(o => o.Id == orderId).ExecuteUpdateAsync(o => o
            .SetProperty(x => x.FulfilmentProviderReference, (string?)null)
            .SetProperty(x => x.FulfilmentSubmittedAt, (DateTime?)null)
            .SetProperty(x => x.Status, OrderStatus.ReadyToFulfill)
            .SetProperty(x => x.FulfilmentErrorMessage, (string?)null)));

        (await _host.RefusedAsync(Kind, arguments)).ShouldContain("supplier@example.com");
        (await _host.ApplyAsync(stagedBefore)).Succeeded.ShouldBeFalse();
        (await CountEmailsAsync(orderId)).ShouldBe(1);
    }

    [Fact]
    public async Task AFailureBeforeTheSupplierIsContacted_SaysSo_AndCanBeRepeated()
    {
        var arguments = await PrepareAsync(_host);
        var orderId = OrderOf(arguments);
        await SetSupplierEmailAsync(orderId, null);

        var result = await _host.ApplyAsync(await _host.StageAsync(Kind, arguments));

        result.Succeeded.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("The supplier did not receive the order.");
        (await CountEmailsAsync(orderId)).ShouldBe(0);

        await SetSupplierEmailAsync(orderId, "supplier@example.com");
        await _host.ChangeAsync(Kind, arguments);
        (await CountEmailsAsync(orderId)).ShouldBe(1);
    }

    private static Task<object> PrepareAsync(McpProposalReviewHost host) =>
        McpProposalScenarios.All.Single(s => s.Name == "supplier fulfilment").PrepareAsync(host);

    private Task<int> CountEmailsAsync(Guid orderId) =>
        _host.QueryAsync(db => db.OutboundDeliveries.CountAsync(d => d.EntityId == orderId && d.Topic == "fulfilment.supplier_order"));

    private Task<int> SetSupplierEmailAsync(Guid orderId, string? email) =>
        _host.QueryAsync(async db =>
        {
            var warehouseId = await db.Orders.Where(o => o.Id == orderId).Select(o => o.WarehouseId).SingleAsync();
            var supplierId = await db.Warehouses.Where(w => w.Id == warehouseId).Select(w => w.SupplierId).SingleAsync();
            return await db.Suppliers.Where(s => s.Id == supplierId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ContactEmail, email));
        });

    private static Guid OrderOf(object arguments) => (Guid)arguments.GetType().GetProperty("orderId")!.GetValue(arguments)!;
}
