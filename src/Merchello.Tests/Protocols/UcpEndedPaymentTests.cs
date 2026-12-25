using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using InterruptedStore = Merchello.Tests.Protocols.InterruptedService<Merchello.Core.Protocols.Services.Interfaces.IProtocolSessionStore>;

namespace Merchello.Tests.Protocols;

/// <summary>
/// An agent sends requests at the same time. One that read the checkout while another one was paying must not say later that
/// the payment is still going on: nobody would end it, and every new payment would be refused.
/// </summary>
[Collection("Integration Tests")]
public class UcpEndedPaymentTests(ServiceTestFixture fixture) : UcpAgentTestBase(fixture)
{
    private bool _hasEnded;

    private IProtocolSessionStore Store => Fixture.GetService<IProtocolSessionStore>();

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task DeclinedPayment_ThatReadTheOtherOne_LeavesTheCheckoutOpen(int read)
    {
        var id = await CreateCheckoutAsync();
        GatewayAnswer = _ => Task.FromResult(PaymentResult.Failed("Card declined"));

        await CreateAdapter(PaidDuring(id, read, "TryClaimForCompletionAsync"))
            .CompleteSessionAsync(id.ToString(), new UcpCompleteSessionRequestDto { Payment = Payment("plain") }, Agent);

        GatewayAnswer = null;
        await ShouldBeOpenAsync(id);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Change_ThatIsSavedAfterThePaymentEnded_LeavesTheCheckoutOpen(int read)
    {
        var (product, id) = await CreateCheckoutWithProductAsync();

        await CreateAdapter(PaidDuring(id, read, "UpsertAsync"))
            .UpdateSessionAsync(id.ToString(), new UcpUpdateSessionRequestDto { LineItems = [Line(product, 2)] }, Agent);

        await ShouldBeOpenAsync(id);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Payment_ThatIsSavedAfterTheOtherOneEnded_LeavesTheCheckoutOpen(int read)
    {
        var id = await CreateCheckoutAsync();
        GatewayAnswer = _ => Task.FromResult(PaymentResult.Failed("Card declined"));

        await CreateAdapter(PaidDuring(id, read, "UpsertAsync"))
            .CompleteSessionAsync(id.ToString(), new UcpCompleteSessionRequestDto { Payment = Payment("plain") }, Agent);

        GatewayAnswer = null;
        await ShouldBeOpenAsync(id);
    }

    [Fact]
    public async Task CheckoutDetails_ThatAreSavedAfterThePaymentEnded_LeaveTheCheckoutOpen()
    {
        var id = await CreateCheckoutAsync();
        (await Store.TryClaimForCompletionAsync(id)).ShouldBeTrue();
        var sessions = ActivatorUtilities.CreateInstance<CheckoutSessionService>(
            Fixture.ServiceProvider, InterruptedStore.Create(Store, () => EndTheOtherPaymentAsync(id), "UpsertAsync"));

        using (ProtocolExecutionContext.BeginScope())
        {
            await sessions.SetCurrentStepAsync(id, CheckoutStep.Payment);
        }

        _hasEnded.ShouldBeTrue();

        await ShouldBeOpenAsync(id);
    }

    /// <summary>A claim that is still held stays, whatever another request saves.</summary>
    [Fact]
    public async Task Change_DuringThePayment_DoesNotEndIt()
    {
        var (product, id) = await CreateCheckoutWithProductAsync();
        (await Store.TryClaimForCompletionAsync(id)).ShouldBeTrue();

        await Adapter.UpdateSessionAsync(id.ToString(), new UcpUpdateSessionRequestDto { LineItems = [Line(product, 2)] }, Agent);
        using (ProtocolExecutionContext.BeginScope())
        {
            await Fixture.GetService<ICheckoutSessionService>().SetCurrentStepAsync(id, CheckoutStep.Payment);
        }

        (await StatusAsync(id)).ShouldBe("complete_in_progress");
    }

    /// <summary>
    /// Another request starts to pay after the session was read a number of times, and is declined right before a later step.
    /// </summary>
    private IProtocolSessionStore PaidDuring(Guid id, int reads, string endsBefore)
    {
        var count = 0;
        var isPaying = false;
        var starts = InterruptedStore.CreateAfter(
            Store, async () => isPaying = await Store.TryClaimForCompletionAsync(id), "GetByIdAsync", () => ++count == reads);
        return InterruptedStore.CreateWhen(starts, () => EndTheOtherPaymentAsync(id), () => isPaying, endsBefore);
    }

    private async Task EndTheOtherPaymentAsync(Guid id)
    {
        _hasEnded = true;
        await Store.ReleaseCompletionClaimAsync(id, "ready_for_complete");
    }

    private UCPProtocolAdapter CreateAdapter(IProtocolSessionStore store) =>
        ActivatorUtilities.CreateInstance<UCPProtocolAdapter>(Fixture.ServiceProvider, store);

    private async Task<Guid> CreateCheckoutAsync() => (await CreateCheckoutWithProductAsync()).Id;

    private async Task<(Product Product, Guid Id)> CreateCheckoutWithProductAsync()
    {
        var product = await SeedProductAsync();
        return (product, Guid.Parse((await CreateAsync(product))["id"]!.GetValue<string>()));
    }

    private async Task ShouldBeOpenAsync(Guid id)
    {
        if (!_hasEnded)
        {
            await EndTheOtherPaymentAsync(id); // The request was refused before the step
        }

        var status = await StatusAsync(id);
        Charges.Clear();
        var answer = await CompleteAsync(id.ToString(), "plain");
        $"{status}: {answer.StatusCode}".ShouldNotContain("complete_in_progress");
        answer.StatusCode.ShouldBe(200, answer.Error?.Message);
    }

    private async Task<string> StatusAsync(Guid id)
    {
        await using var db = Fixture.CreateDbContext();
        return await db.ProtocolSessions.Where(s => s.Id == id).Select(s => s.Status).SingleAsync();
    }
}
