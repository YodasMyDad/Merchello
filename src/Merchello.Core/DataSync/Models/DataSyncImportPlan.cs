using System.Security.Cryptography;
using System.Text;

namespace Merchello.Core.DataSync.Models;

/// <summary>
/// What an import will do to records that already exist. The import and the preview both fill one in from the same code,
/// so the preview cannot promise something else than the import does.
/// <para>
/// It holds the only list of changes that lose something. Whatever would clear a value or remove a record has to ask
/// <see cref="TryClear"/> or <see cref="TryRemove"/> first. The preview, the confirmation, the result and the history all
/// come from that list, and nothing in it happens unless a person confirmed exactly that entry.
/// </para>
/// </summary>
public class DataSyncImportPlan
{
    private const int KeyLength = 16;
    private const int MaxContradictions = 10;
    private readonly Dictionary<string, DataSyncImportLoss> _losses = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = [];
    private readonly Dictionary<(string Column, object Record), int[]> _contradictions = [];

    /// <summary>
    /// An import that only patches non-empty fields never loses anything, so its list stays empty.
    /// </summary>
    public DataSyncUpdateMode UpdateMode { get; init; }

    /// <summary>
    /// The keys of the losses that a person saw in the preview and confirmed. The preview itself has none.
    /// </summary>
    public IReadOnlySet<string> ConfirmedKeys { get; init; } = new HashSet<string>();

    /// <summary>
    /// The keys of everything the file clears or removes.
    /// </summary>
    public IReadOnlyCollection<string> LossKeys => _losses.Keys;

    /// <summary>
    /// Everything the file clears or removes, or would after confirmation.
    /// </summary>
    public DataSyncLossSummary Losses => DataSyncLossSummary.Create(_losses.Values);

    /// <summary>
    /// What this import cleared and removed.
    /// </summary>
    public DataSyncLossSummary CarriedOut => DataSyncLossSummary.Create(_losses.Values.Where(l => l.IsConfirmed && !l.IsNotSaved));

    /// <summary>
    /// What this import left as it was, because it was not confirmed.
    /// </summary>
    public DataSyncLossSummary Left => DataSyncLossSummary.Create(_losses.Values.Where(l => !l.IsConfirmed));

    public IReadOnlyList<string> Warnings => [.. _warnings, .. Contradictions];

    /// <summary>
    /// Tells which rows of one record have different values in a column, so that the value was kept.
    /// </summary>
    public IReadOnlyList<string> Contradictions =>
    [
        .. _contradictions.Take(MaxContradictions).Select(c =>
            $"Rows {string.Join(", ", c.Value.Take(MaxContradictions))} are about the same record, but have different values in \"{c.Key.Column}\". The value was kept. Make these rows the same to change it."),
        .. _contradictions.Count > MaxContradictions
            ? [$"{_contradictions.Count - MaxContradictions} more value(s) were kept, because rows about the same record have different values."]
            : Array.Empty<string>()
    ];

    /// <summary>
    /// Record counts, when the entity can tell them exactly.
    /// </summary>
    public int? WillCreateCount { get; set; }
    public int? WillUpdateCount { get; set; }
    public int? WillSkipCount { get; set; }

    /// <summary>
    /// Pictures that have to be downloaded, without the ones the records already have.
    /// </summary>
    public int? NewImageCount { get; set; }

    /// <summary>
    /// Asks to clear an existing value. Returns false when nobody confirmed it, and then the value must stay.
    /// </summary>
    /// <param name="record">What has the value. Several rows for one record count once.</param>
    /// <param name="oldValue">The value that is lost. When it changes after the confirmation, it is another loss.</param>
    /// <param name="part">Tells the values of a column with several values for one record apart.</param>
    public bool TryClear(string column, object record, string? oldValue, object? part = null) =>
        TryLose(new DataSyncImportLoss(Key("clear", column.ToUpperInvariant(), record, part, oldValue), record, part, column, null) { IsConfirmed = false });

    /// <summary>
    /// Asks to remove an existing record that the file does not list. Returns false when nobody confirmed it, and then the
    /// record must stay.
    /// </summary>
    /// <param name="record">What is removed, or what it belongs to when <paramref name="part"/> tells which one.</param>
    /// <param name="content">What the record contains. When it changes after the confirmation, it is another loss.</param>
    public bool TryRemove(DataSyncRemovalKind kind, object record, string? content, object? part = null) =>
        TryLose(new DataSyncImportLoss(Key("remove", kind, record, part, content), record, part, null, kind) { IsConfirmed = false });

    /// <summary>
    /// Asks to remove records that can only be removed together. When one of them was not confirmed, all of them stay.
    /// </summary>
    public bool TryRemoveAll(DataSyncRemovalKind kind, IEnumerable<(object Record, string? Content)> records)
    {
        var keys = records.Select(r => (Key: Key("remove", kind, r.Record, null, r.Content), IsConfirmed: TryRemove(kind, r.Record, r.Content))).ToList();
        if (keys.All(k => k.IsConfirmed))
        {
            return true;
        }

        foreach (var (key, _) in keys)
        {
            if (_losses.TryGetValue(key, out var loss))
            {
                loss.IsConfirmed = false;
            }
        }

        return false;
    }

    /// <summary>
    /// Tells that a record could not be saved, so that the result does not claim its losses.
    /// </summary>
    /// <param name="parts">When only some values of the record were not saved.</param>
    public void SetNotSaved(object record, IReadOnlyCollection<object>? parts = null)
    {
        foreach (var loss in _losses.Values.Where(l => l.Record.Equals(record) && (parts == null || (l.Part != null && parts.Contains(l.Part)))))
        {
            loss.IsNotSaved = true;
        }
    }

    public void AddWarning(string warning) => _warnings.Add(warning);

    public void AddContradiction(string column, object record, IEnumerable<int> rowNumbers) =>
        _contradictions.TryAdd((column, record), rowNumbers.Distinct().Order().ToArray());

    /// <summary>
    /// Identifies a list of losses, so that a confirmation can be compared with what the person saw.
    /// </summary>
    public static string GetFingerprint(IEnumerable<string> lossKeys) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lossKeys.Order(StringComparer.Ordinal)))));

    private bool TryLose(DataSyncImportLoss loss)
    {
        if (UpdateMode == DataSyncUpdateMode.PatchNonEmpty)
        {
            return false;
        }

        if (!_losses.TryGetValue(loss.Key, out var known))
        {
            _losses[loss.Key] = known = loss with { IsConfirmed = ConfirmedKeys.Contains(loss.Key) };
        }

        return known.IsConfirmed;
    }

    // The preview is stored with the session, so the key must not contain personal data
    private static string Key(params object?[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', parts))))[..KeyLength];
}
