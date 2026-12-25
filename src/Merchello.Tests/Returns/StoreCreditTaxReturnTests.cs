using Merchello.Core;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Notifications.Return;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Services;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Returns;

/// <summary>What the return service leaves behind for the tax provider when it settles a return.</summary>
[Collection("Integration Tests")]
public class StoreCreditTaxReturnTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public StoreCreditTaxReturnTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task StoreCredit_IsAReturnForTheTaxProvider_AlsoAfterItsGiftCardIsCancelled()
    {
        var scenario = await SettleAsync(ReturnType.StoreCredit, 40m);
        var settled = await scenario.LoadAsync();
        settled.GiftCardId.ShouldNotBeNull();

        var card = _fixture.DbContext.GiftCards.Single(g => g.Id == settled.GiftCardId);
        card.Status = GiftCardStatus.Cancelled;
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var refund = (await StoreCreditTaxReturn.LoadAsync(_fixture.DbContext, scenario.Invoice.Id, CancellationToken.None)).ShouldHaveSingleItem();
        (refund.Id, refund.Amount, refund.IsMade).ShouldBe((settled.Id, 40m, true));
        ReturnRefundPlans.WithoutPersonalData(settled).ShouldContainKey(StoreCreditTaxReturn.ExtendedDataKey);
    }

    [Fact]
    public async Task MoneyRefund_IsNotCountedASecondTimeAsAReturn()
    {
        var scenario = await SettleAsync(ReturnType.Refund, 40m);

        (await scenario.LoadAsync()).Status.ShouldBe(ReturnStatus.Completed);
        (await StoreCreditTaxReturn.LoadAsync(_fixture.DbContext, scenario.Invoice.Id, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public void TheTaxHandler_ListensToSettledReturns() =>
        StartupNotificationRegistrations.EnsureRegistered(typeof(TaxTransactionLifecycleHandler), typeof(ReturnRefundedNotification));

    private async Task<ReturnScenario> SettleAsync(ReturnType type, decimal amount)
    {
        var scenario = await new ReturnScenario(_fixture).ReceiveAsync(100m, [(Constants.PaymentProviders.Aliases.Manual, 100m)]);
        var result = await scenario.Returns.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = scenario.ReturnId,
            ReturnTypeOverride = type,
            OverrideRefundAmount = amount,
            IsManualRefund = type == ReturnType.Refund,
            ManualAmountPaid = type == ReturnType.Refund ? amount : null
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        return scenario;
    }
}
