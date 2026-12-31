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
        var given = CancellationToken.None;

        // Like an HTTP client: nothing is sent when the token has ended
        var result = await RunAsync(async token =>
        {
            given = token;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(20, token);
            }
        });

        result.IsTransientFailure.ShouldBeTrue();
        result.IsDefinitive.ShouldBeFalse();
        given.IsCancellationRequested.ShouldBeTrue("nothing more is sent once the answer is given");
    }

    /// <summary>
    /// The timer of the token and the timer of the answer are two timers, and on a busy server the second one can come
    /// first. With this short limit that happens all the time.
    /// </summary>
    [Fact]
    public async Task ProviderThatDoesNotStop_IsToldToStopBeforeTheAnswerIsGiven()
    {
        for (var i = 0; i < 300; i++)
        {
            var given = CancellationToken.None;
            var gateway = new TaskCompletionSource<PaymentResult>();

            await RunAsync(
                token =>
                {
                    given = token;
                    return gateway.Task;
                },
                TimeSpan.FromMilliseconds(1));

            given.IsCancellationRequested.ShouldBeTrue($"payment {i}");
            gateway.SetResult(PaymentResult.Completed("late", 10m));
        }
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

    private static Task<PaymentResult> RunAsync(Func<CancellationToken, Task<PaymentResult>> send, TimeSpan? limit = null) =>
        GatewayCallBudget.RunAsync(
            send,
            message => PaymentResult.TransientFailure(message),
            NullLogger.Instance,
            "Test payment",
            limit ?? Short);
}
