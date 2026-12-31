using Microsoft.Extensions.Logging;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The time a gateway gets for one payment, with all the retries and lookups of its provider. The checkout page stops
/// waiting after 90 seconds (CHARGE_TIMEOUT_MS in charge-result.ts), so the answer "unknown" must be there before that.
/// </summary>
internal static class GatewayCallBudget
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(70);

    /// <summary>For a provider that does not stop when it is told to.</summary>
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Runs a call that can charge the shopper. Closing the page does not stop it, because the gateway may have the
    /// payment already.
    /// </summary>
    /// <param name="send">The call to the provider. Its token ends when the time is over.</param>
    /// <param name="createUnknown">Creates the result for a call that ended without an outcome.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="description">What is being paid, for the log.</param>
    /// <param name="limit">Only for tests.</param>
    internal static async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> send,
        Func<string, T> createUnknown,
        ILogger logger,
        string description,
        TimeSpan? limit = null)
    {
        var time = limit ?? Limit;
        var budget = new CancellationTokenSource(time);
        Task<T>? call = null;
        try
        {
            call = send(budget.Token);
            return await call.WaitAsync(time + (limit ?? Grace), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The call may have reached the gateway before it failed
            logger.LogError(ex, "{Description} ended without an outcome.", description);
            return createUnknown($"Payment processing failed: {ex.Message}");
        }
        finally
        {
            if (call is null or { IsCompleted: true })
            {
                budget.Dispose();
            }
            else
            {
                _ = LogLateAnswerAsync(call, budget, logger, description);
            }
        }
    }

    private static async Task LogLateAnswerAsync<T>(Task<T> call, CancellationTokenSource budget, ILogger logger, string description)
    {
        // On a busy server the time can be over before the timer of the token has run. This runs before the answer is given,
        // so the provider sends nothing more after it.
        var stopping = budget.CancelAsync();
        try
        {
            await call;
            logger.LogWarning("{Description} was answered after its time was over. A retry, or the gateway's webhook, picks that up.", description);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Description} failed after its time was over.", description);
        }
        finally
        {
            await stopping.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            budget.Dispose();
        }
    }
}
