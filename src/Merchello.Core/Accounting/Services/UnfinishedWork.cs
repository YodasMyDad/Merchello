using System.Globalization;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// The mark on a paid invoice that the work after its payment was started. It goes when that work is done, so a mark that
/// stays means that the site stopped in between. Only orders from versions that write the mark can have one: an imported
/// order or an order from before the upgrade never does.
/// </summary>
internal sealed record UnfinishedWork(DateTime StartedAtUtc, DateTime LastTryAtUtc, int Repeats)
{
    /// <summary>The emails, webhooks and other announcements of a new order.</summary>
    public const string AnnouncementsKey = "Merchello:Unfinished:Announcements";

    /// <summary>The stock, delivery and announcements of a paid subscription renewal.</summary>
    public const string RenewalKey = "Merchello:Unfinished:Renewal";

    /// <summary>Sending the orders of a payment to their fulfilment provider.</summary>
    public const string SubmissionKey = "Merchello:Unfinished:Submission";

    /// <summary>What the keys start with, to find them all at once.</summary>
    public const string KeyPrefix = "Merchello:Unfinished:";

    public static readonly IReadOnlyList<string> Keys = [AnnouncementsKey, RenewalKey, SubmissionKey];

    private const int MaxRepeats = 3;

    // Much longer than the work takes, so that it is not repeated while another server is still busy with it.
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(15);

    /// <summary>Whether whoever did the work must have stopped.</summary>
    public bool IsInterrupted(DateTime nowUtc) => nowUtc - LastTryAtUtc >= Lease;

    /// <summary>Whether it was repeated so often that something else is wrong.</summary>
    public bool IsGivenUp => Repeats >= MaxRepeats;

    public static UnfinishedWork Start(DateTime nowUtc) => new(nowUtc, nowUtc, 0);

    public UnfinishedWork Repeat(DateTime nowUtc) => this with { LastTryAtUtc = nowUtc, Repeats = Repeats + 1 };

    public static UnfinishedWork? Get(IReadOnlyDictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var raw) ||
            raw.UnwrapJsonElement()?.ToString()?.Split(' ') is not [var started, var lastTry, var repeats] ||
            !TryParseUtc(started, out var startedAtUtc) ||
            !TryParseUtc(lastTry, out var lastTryAtUtc) ||
            !int.TryParse(repeats, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            return null;
        }

        return new UnfinishedWork(startedAtUtc, lastTryAtUtc, count);
    }

    public void Set(IDictionary<string, object> extendedData, string key) =>
        extendedData[key] = FormattableString.Invariant($"{StartedAtUtc:O} {LastTryAtUtc:O} {Repeats}");

    private static bool TryParseUtc(string text, out DateTime value) =>
        DateTime.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);
}
