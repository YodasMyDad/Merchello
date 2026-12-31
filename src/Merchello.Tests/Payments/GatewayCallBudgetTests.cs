using System.Diagnostics;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// The page stops waiting for a payment after 90 seconds. The server must have answered before that.
/// </summary>
public class GatewayCallBudgetTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);

    [Fact]
    public void Limit_EndsBeforeThePageGivesUp() =>
        GatewayCallBudget.Limit.ShouldBeLessThan(TimeSpan.FromSeconds(80));

    [Fact]
    public async Task ProviderThatRetriesForTooLong_IsStoppedAndTheOutcomeIsUnknown()
    {
        var tries = 0;

        // Like an HTTP client: nothing is sent when the token has ended
        var result = await RunAsync(async token =>
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                tries++;
                await Task.Delay(20, token);
            }
        });

        result.IsTransientFailure.ShouldBeTrue();
        result.IsDefinitive.ShouldBeFalse();
        var triesAtTheEnd = tries;
        await Task.Delay(100);
        tries.ShouldBe(triesAtTheEnd, "nothing more is sent once the answer is given");
    }

    [Fact]
    public async Task ProviderThatDoesNotStop_IsNotWaitedFor()
    {
        var gateway = new TaskCompletionSource<PaymentResult>();
        var time = Stopwatch.StartNew();

        var result = await RunAsync(_ => gateway.Task);

        time.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        result.IsTransientFailure.ShouldBeTrue();
        gateway.SetResult(PaymentResult.Completed("late", 10m));
    }

    [Fact]
    public async Task Control_AnswerInTime_IsPassedOn() =>
        (await RunAsync(_ => Task.FromResult(PaymentResult.Completed("txn", 10m)))).TransactionId.ShouldBe("txn");

    private static Task<PaymentResult> RunAsync(Func<CancellationToken, Task<PaymentResult>> send) =>
        GatewayCallBudget.RunAsync(
            send,
            message => PaymentResult.TransientFailure(message),
            NullLogger.Instance,
            "Test payment",
            Short);
}
