using System.Globalization;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// The mark on an invoice that the work after its payment, or after a later change, was started. It goes when that work is
/// done, so a mark that stays means that the site stopped in between or that the work failed. Only orders from versions
/// that write the mark can have one: an imported order or an order from before the upgrade never does.
/// </summary>
internal sealed record UnfinishedWork(DateTime StartedAtUtc, DateTime LastTryAtUtc, int Repeats, string? Detail = null)
{
    /// <summary>The emails, webhooks and other announcements of a new order.</summary>
    public const string AnnouncementsKey = "Merchello:Unfinished:Announcements";

    /// <summary>The stock, delivery and announcements of a paid subscription renewal.</summary>
    public const string RenewalKey = "Merchello:Unfinished:Renewal";

    /// <summary>Sending the orders of a payment to their fulfilment provider.</summary>
    public const string SubmissionKey = "Merchello:Unfinished:Submission";

    /// <summary>The emails, downloads, gift cards, subscriptions and other follow-up of a payment.</summary>
    public const string PaymentKey = "Merchello:Unfinished:Payment";

    /// <summary>A UCP order lifecycle webhook whose event was not stored before the site stopped.</summary>
    public const string UcpOrderEventKey = "Merchello:Unfinished:UcpOrderEvent";

    /// <summary>Looking at the gift cards bought on an invoice, after a refund, dispute or cancellation.</summary>
    public const string GiftCardsKey = "Merchello:Unfinished:GiftCards";

    /// <summary>What the keys start with, to find them all at once.</summary>
    public const string KeyPrefix = "Merchello:Unfinished:";

    public static readonly IReadOnlyList<string> Keys = [AnnouncementsKey, RenewalKey, SubmissionKey, PaymentKey, UcpOrderEventKey, GiftCardsKey];

    private const int MaxRepeats = 3;

    // Much longer than the work takes, so that it is not repeated while another server is still busy with it.
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(15);

    /// <summary>Whether whoever did the work must have stopped.</summary>
    public bool IsInterrupted(DateTime nowUtc) => nowUtc - LastTryAtUtc >= Lease;

    /// <summary>Whether it was repeated so often that something else is wrong.</summary>
    public bool IsGivenUp => Repeats >= MaxRepeats;

    public static UnfinishedWork Start(DateTime nowUtc, string? detail = null) => new(nowUtc, nowUtc, 0, detail);

    /// <summary>What <see cref="Detail"/> lists, when the work has several parts.</summary>
    public List<string> GetEntries() =>
        [.. (Detail ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    public UnfinishedWork Repeat(DateTime nowUtc) => this with { LastTryAtUtc = nowUtc, Repeats = Repeats + 1 };

    public static UnfinishedWork? Get(IReadOnlyDictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var raw))
        {
            return null;
        }

        var parts = raw.UnwrapJsonElement()?.ToString()?.Split(' ');
        if (parts is not { Length: 3 or 4 } ||
            !TryParseUtc(parts[0], out var startedAtUtc) ||
            !TryParseUtc(parts[1], out var lastTryAtUtc) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            return null;
        }

        return new UnfinishedWork(startedAtUtc, lastTryAtUtc, count, parts.Length == 4 ? parts[3] : null);
    }

    public void Set(IDictionary<string, object> extendedData, string key) =>
        extendedData[key] = string.IsNullOrWhiteSpace(Detail)
            ? FormattableString.Invariant($"{StartedAtUtc:O} {LastTryAtUtc:O} {Repeats}")
            : FormattableString.Invariant($"{StartedAtUtc:O} {LastTryAtUtc:O} {Repeats} {Detail}");

    private static bool TryParseUtc(string text, out DateTime value) =>
        DateTime.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);
}
