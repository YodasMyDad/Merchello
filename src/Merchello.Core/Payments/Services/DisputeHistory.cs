using System.Globalization;
using System.Text.Json;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// What an invoice remembers of the webhooks about one dispute, so that a repeated or late one changes nothing. A lost
/// dispute can still be won on appeal, and the other way round, so the last known outcome counts. The gateway's time says
/// which one that is, because webhooks can arrive in another order.
/// </summary>
internal sealed class DisputeHistory
{
    /// <summary>
    /// Key in the invoice's ExtendedData: a JSON list, the newest entry last. An entry is
    /// <c>{payment}:{dispute}:opened</c> or <c>{payment}:{dispute}:resolved:{outcome}</c>, with <c>@{milliseconds}</c> after
    /// it when the gateway gave a time.
    /// </summary>
    public const string Key = "Merchello:ProcessedDisputeEvents";

    /// <summary>
    /// The outcome of a dispute that the payment no longer had open, although no webhook said how it ended. Whatever the
    /// gateway still says about it is new.
    /// </summary>
    private const string UnknownEnd = "superseded";

    private const string OpenedSuffix = ":opened";

    private const int MaxEntries = 25;

    private readonly Dictionary<string, object> _extendedData;
    private readonly List<string> _entries;
    private readonly string _paymentPrefix;
    private readonly string _prefix;

    private DisputeHistory(Dictionary<string, object> extendedData, List<string> entries, string paymentPrefix, string disputeId)
    {
        _extendedData = extendedData;
        _entries = entries;
        _paymentPrefix = paymentPrefix;
        _prefix = $"{paymentPrefix}{disputeId}:";
    }

    /// <summary>Whether webhooks about any dispute of the invoice were recorded.</summary>
    public bool IsEmpty => _entries.Count == 0;

    public bool WasOpened => _entries.Contains($"{_prefix}opened", StringComparer.OrdinalIgnoreCase);

    public bool WasResolved =>
        _entries.Any(e => e.StartsWith($"{_prefix}resolved", StringComparison.OrdinalIgnoreCase));

    private IEnumerable<(string Outcome, DateTime? AtUtc)> Outcomes =>
        _entries.Where(e => e.StartsWith($"{_prefix}resolved:", StringComparison.OrdinalIgnoreCase)).Select(ReadOutcome);

    public static DisputeHistory Read(Dictionary<string, object> extendedData, Guid paymentId, string disputeId) =>
        new(extendedData, ReadEntries(extendedData), $"{paymentId:N}:", disputeId);

    /// <summary>
    /// Returns the most recent provider dispute ID recorded for <paramref name="paymentId"/>, or <c>null</c> when none is stored.
    /// </summary>
    public static string? FindLatestDisputeId(Dictionary<string, object> extendedData, Guid paymentId) =>
        ReadDisputeIds(extendedData, paymentId).LastOrDefault();

    /// <summary>
    /// Returns the dispute of <paramref name="paymentId"/> that was opened and has no outcome yet, the most recent one first,
    /// or <c>null</c> when none is stored.
    /// </summary>
    public static string? FindOpenDisputeId(Dictionary<string, object> extendedData, Guid paymentId) =>
        FindOpenDisputeIds(extendedData, paymentId).LastOrDefault();

    /// <summary>
    /// Returns every dispute of <paramref name="paymentId"/> that was opened and has no outcome yet, the most recent one last.
    /// </summary>
    public static IReadOnlyList<string> FindOpenDisputeIds(Dictionary<string, object> extendedData, Guid paymentId) =>
        [.. ReadDisputeIds(extendedData, paymentId).Distinct(StringComparer.OrdinalIgnoreCase).Where(id => !Read(extendedData, paymentId, id).WasResolved)];

    /// <summary>
    /// Whether a webhook with this outcome says nothing new: it is a repeat, or older than what is known.
    /// </summary>
    public bool IsKnown(string outcome, DateTime? atUtc)
    {
        var outcomes = Outcomes.ToList();
        if (outcomes.Count == 0)
        {
            return false;
        }

        var last = outcomes[^1];
        atUtc = atUtc is { } time ? AsUtc(time) : null;
        return atUtc < last.AtUtc ||
               IsSame(last.Outcome, outcome) ||
               // The same outcome for the second time needs a time that says so. Otherwise it is a repeat.
               (!(atUtc > last.AtUtc) && outcomes.Any(o => IsSame(o.Outcome, outcome)));
    }

    /// <summary>Whether this is the last known outcome.</summary>
    public bool IsLast(string outcome) => LastOutcome is { } last && IsSame(last, outcome);

    /// <summary>How the dispute ended as far as the gateway or staff said, or <c>null</c>.</summary>
    public string? LastOutcome => Outcomes.LastOrDefault() is { Outcome: { } last } && !IsSame(last, UnknownEnd) ? last : null;

    public void AddOpened() => Add($"{_prefix}opened");

    /// <summary>
    /// Opens the dispute of a payment that has none open. Disputes that ended without a webhook that named them must not
    /// count next to it.
    /// </summary>
    public void AddFirstOpened()
    {
        foreach (var opened in _entries.Where(IsOpenedEntry).ToList())
        {
            var dispute = opened[..^OpenedSuffix.Length];
            if (!_entries.Any(e => e.StartsWith($"{dispute}:resolved", StringComparison.OrdinalIgnoreCase)))
            {
                Add($"{dispute}:resolved:{UnknownEnd}");
            }
        }

        AddOpened();
    }

    private bool IsOpenedEntry(string entry) =>
        entry.StartsWith(_paymentPrefix, StringComparison.OrdinalIgnoreCase) &&
        entry.EndsWith(OpenedSuffix, StringComparison.OrdinalIgnoreCase);

    public void AddOutcome(string outcome, DateTime? atUtc)
    {
        var entry = $"{_prefix}resolved:{outcome.ToLowerInvariant()}";
        _entries.RemoveAll(e => string.Equals(e, entry, StringComparison.OrdinalIgnoreCase) ||
                                e.StartsWith($"{entry}@", StringComparison.OrdinalIgnoreCase));
        Add(atUtc is { } time
            ? string.Create(CultureInfo.InvariantCulture, $"{entry}@{new DateTimeOffset(AsUtc(time)).ToUnixTimeMilliseconds()}")
            : entry);
    }

    /// <summary>
    /// Keeps the later time of the last outcome when it comes again, so that another outcome from in between, which can still
    /// arrive, stays the older one.
    /// </summary>
    /// <returns>Whether the time was later.</returns>
    public bool KeepLaterTime(string outcome, DateTime? atUtc)
    {
        if (atUtc is not { } time ||
            Outcomes.LastOrDefault() is not { Outcome: { } lastOutcome, AtUtc: var lastAtUtc } ||
            !IsSame(lastOutcome, outcome) ||
            AsUtc(time) <= lastAtUtc)
        {
            return false;
        }

        AddOutcome(outcome, time);
        return true;
    }

    private void Add(string entry)
    {
        if (!_entries.Contains(entry, StringComparer.Ordinal))
        {
            _entries.Add(entry);
            _entries.RemoveRange(0, Math.Max(0, _entries.Count - MaxEntries));
        }

        _extendedData[Key] = JsonSerializer.Serialize(_entries);
    }

    private static List<string> ReadEntries(Dictionary<string, object> extendedData)
    {
        if (!extendedData.TryGetValue(Key, out var raw) || raw.UnwrapJsonElement()?.ToString() is not { Length: > 0 } text)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(text) ?? [];
        }
        catch (JsonException)
        {
            // Unreadable, so nothing is known
            return [];
        }
    }

    /// <summary>The dispute of each entry about the payment, the newest entry last.</summary>
    private static IEnumerable<string> ReadDisputeIds(Dictionary<string, object> extendedData, Guid paymentId)
    {
        var paymentPrefix = $"{paymentId:N}:";
        foreach (var entry in ReadEntries(extendedData).Where(e => e.StartsWith(paymentPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            var rest = entry[paymentPrefix.Length..];
            var end = rest.IndexOf(":resolved:", StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                end = rest.LastIndexOf(OpenedSuffix, StringComparison.OrdinalIgnoreCase);
            }

            if (end > 0)
            {
                yield return rest[..end];
            }
        }
    }

    private (string Outcome, DateTime? AtUtc) ReadOutcome(string entry)
    {
        var outcome = entry[$"{_prefix}resolved:".Length..];
        var at = outcome.LastIndexOf('@');
        return at >= 0 && long.TryParse(outcome[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds)
            ? (outcome[..at], DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime)
            : (outcome, null);
    }

    private static bool IsSame(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static DateTime AsUtc(DateTime time) =>
        time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc);
}
