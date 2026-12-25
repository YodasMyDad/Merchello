using System.Text.Json;
using Merchello.Core.Payments.Providers.Interfaces;

namespace Merchello.Core.Payments.Providers.Buckaroo;

public partial class BuckarooPaymentProvider : IPaymentFailureCheckProvider, IPaymentRelationProvider
{
    private static readonly TimeSpan MaxPushAge = TimeSpan.FromDays(1);
    private static readonly TimeSpan MaxClockDifference = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 190 is final. A failure is so "in most cases" and its push can come after that of the success:
    /// https://docs.buckaroo.io/docs/integration-status.md
    /// </summary>
    public async Task<bool> IsStillPaidAsync(string transactionId, CancellationToken cancellationToken = default) =>
        ExtractStatusCode(await GetRequiredStatusAsync(transactionId, cancellationToken)) == 190;

    /// <summary>
    /// The push of a capture often has no related transactions. The authorization itself does:
    /// https://docs.buckaroo.io/docs/creditcards-requests.md
    /// </summary>
    public async Task<bool> IsMadeFromAsync(string transactionId, string authorizationId, CancellationToken cancellationToken = default) =>
        ReadRelatedTransactions(await GetRequiredStatusAsync(authorizationId, cancellationToken))
            .Any(related => string.Equals(related.Key, transactionId, StringComparison.OrdinalIgnoreCase)) &&
        // A refused capture is listed too, and leaves the authorization as it was
        await IsStillPaidAsync(transactionId, cancellationToken);

    /// <summary>
    /// Buckaroo sends a push again for 18 hours (https://docs.buckaroo.io/docs/integration-push-messages.md) and does not say
    /// whether it signs each one anew. The signature covers this time, and a push that is sent twice changes nothing.
    /// </summary>
    private static bool IsPlausiblePushTime(long unixSeconds)
    {
        var now = DateTimeOffset.UtcNow;
        return unixSeconds >= (now - MaxPushAge).ToUnixTimeSeconds() && unixSeconds <= (now + MaxClockDifference).ToUnixTimeSeconds();
    }

    private async Task<JsonElement> GetRequiredStatusAsync(string transactionKey, CancellationToken cancellationToken) =>
        _config is { } config && await GetStatusAsync(config, transactionKey, cancellationToken) is { } status
            ? status
            : throw new HttpRequestException($"Buckaroo did not give the status of transaction {transactionKey}.");
}
