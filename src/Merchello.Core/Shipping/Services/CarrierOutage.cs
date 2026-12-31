using Merchello.Core.Shipping.Providers;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// Notices that a carrier stopped answering, so that not every shopper waits for it. Kept in the cache per store and
/// carrier, together with the quotes: a changed provider setting clears it, and each server finds out for itself.
/// <para>
/// A refusal never counts, however long it took: it is about one request, such as a wrong postcode, and must not take the
/// carrier away from everyone else. Neither does a quick server error, which can be about one request too and costs
/// shoppers no time. For the same reasons one failure is not enough.
/// </para>
/// </summary>
internal sealed class CarrierOutage(TimeProvider timeProvider)
{
    internal static readonly TimeSpan SkipFor = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(3);
    private const int FailuresBeforeSkip = 2;

    private readonly Lock _lock = new();
    private int _failures;
    private DateTimeOffset _skipUntil;
    private ShippingRateQuote? _lastFailure;

    /// <summary>
    /// True while the carrier must not be asked. After <see cref="SkipFor"/> one caller may try it, while the others go on
    /// skipping it.
    /// </summary>
    /// <param name="lastFailure">What shoppers got for the last failure, when they got anything.</param>
    public bool ShouldSkip(out ShippingRateQuote? lastFailure)
    {
        lock (_lock)
        {
            lastFailure = _lastFailure;
            if (_failures < FailuresBeforeSkip)
            {
                return false;
            }

            var now = timeProvider.GetUtcNow();
            if (now < _skipUntil)
            {
                return true;
            }

            _skipUntil = now + SkipFor;
            return false;
        }
    }

    /// <summary>
    /// The carrier answered, with rates or with a refusal.
    /// </summary>
    public void RecordAnswer()
    {
        lock (_lock)
        {
            _failures = 0;
            _lastFailure = null;
        }
    }

    /// <param name="kind">What went wrong.</param>
    /// <param name="elapsed">How long the shopper waited.</param>
    /// <param name="shown">What the shopper gets. Others get the same while the carrier is skipped.</param>
    public void RecordFailure(CarrierOutageKind kind, TimeSpan elapsed, ShippingRateQuote? shown)
    {
        lock (_lock)
        {
            if (kind == CarrierOutageKind.Unavailable && elapsed < SlowAfter)
            {
                // No time lost, but one more slow failure is enough to skip it.
                _failures = Math.Min(_failures, FailuresBeforeSkip - 1);
                return;
            }

            _failures++;
            _skipUntil = timeProvider.GetUtcNow() + SkipFor;
            _lastFailure = shown;
        }
    }
}
