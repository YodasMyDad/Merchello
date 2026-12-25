using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Finds out which existing rate, tier or excluded region each row of a file is about. The ID of our own export decides.
/// Without it the cells do, and a blank cell never turns an existing entry into another one: it is matched first, and what
/// the blank means is decided after that.
/// </summary>
internal sealed class ShippingRateMatcher
{
    public const string RateIdHeader = "Merchello Rate ID";
    private const int RateDecimals = 4;
    private const int WeightDecimals = 3; // Of the exports of earlier releases

    private readonly List<ShippingRateEntry> _entries;
    private readonly Dictionary<DataSyncMappedRow, ShippingRateEntry> _matches = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ShippingRateEntry> _taken = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<DataSyncMappedRow> _unclear = new(ReferenceEqualityComparer.Instance);

    public ShippingRateMatcher(List<ShippingRateEntry> entries, IReadOnlyList<DataSyncMappedRow> rows)
    {
        _entries = entries;
        MatchIds(rows);
        MatchRowsWithoutKeyColumn([.. rows.Where(r => !_matches.ContainsKey(r) && IsOwnRow(r) && LacksKeyColumn(r))]);
        // An unchanged row takes its entry before a row that was edited, or that has a blank, can take it
        MatchEach(rows, row => Free().FirstOrDefault(e => HasKeyOf(row, e) && HasRateOf(row, e)));
        MatchEach(rows, row => Free().FirstOrDefault(e => HasKeyOf(row, e)));
        MatchEach(rows, row => HasBlankKey(row)
            ? Free().FirstOrDefault(e => CanBe(row, e) && HasRateOf(row, e) && (IsOwnRow(row) || HasPlaceOf(row, e)))
            : null);
        MatchEach(rows, row => Free().Where(e => IsTierWithOtherLimit(row, e)).Take(2).ToList() is [{ } only] ? only : null);
        // The same destination twice: the last row counts
        MatchEach(rows, row => _entries.FirstOrDefault(e => HasKeyOf(row, e)), takesAgain: true);
        FindUnclearRows(rows);
    }

    public ShippingRateEntry? Match(DataSyncMappedRow row) => _matches.GetValueOrDefault(row);

    /// <summary>
    /// True when the row could be an edited entry with a blank cell or a new one, and nothing tells which.
    /// </summary>
    public bool IsUnclear(DataSyncMappedRow row) => _unclear.Contains(row);

    /// <summary>
    /// True for an entry that an unclear row may be about, which therefore cannot count as left out.
    /// </summary>
    public bool MayBeListed(ShippingRateEntry entry) => !_taken.Contains(entry) && _unclear.Any(r => CanBe(r, entry));

    public bool IsListed(ShippingRateEntry entry) => _taken.Contains(entry);

    public List<DataSyncMappedRow> RowsOf(ShippingRateEntry entry) =>
        _matches.Where(m => ReferenceEquals(m.Value, entry)).Select(m => m.Key).ToList();

    public static Guid? RateId(DataSyncMappedRow row) =>
        Guid.TryParse(row.GetFromColumn(RateIdHeader), out var id) && id != Guid.Empty ? id : null;

    /// <summary>
    /// The rate type of a row. Without one it is a flat rate, unless the row has the limits of a tier.
    /// </summary>
    public static string? RateType(DataSyncMappedRow row)
    {
        var cell = row.Get("RateType");
        return cell == null && LimitFields.Keys.Any(t => HasLimits(row, t))
            ? null
            : ShippingDataSyncProcessor.NormalizeRateType(cell);
    }

    public static readonly IReadOnlyDictionary<string, (string Min, string Max)> LimitFields = new Dictionary<string, (string, string)>
    {
        ["price_tier"] = ("MinOrderTotal", "MaxOrderTotal"),
        ["weight_tier"] = ("MinWeightKg", "MaxWeightKg"),
        ["quantity_tier"] = ("MinQuantity", "MaxQuantity")
    };

    private static bool HasLimits(DataSyncMappedRow row, string rateType) =>
        LimitFields.TryGetValue(rateType, out var fields) && (row.Get(fields.Min) != null || row.Get(fields.Max) != null);

    private IEnumerable<ShippingRateEntry> Free() => _entries.Where(e => !_taken.Contains(e));

    private void MatchIds(IReadOnlyList<DataSyncMappedRow> rows)
    {
        // A merchant may copy a row to add a rate and leave the ID in it. The row that did not change is the original.
        foreach (var sameId in rows.Where(r => RateId(r).HasValue).GroupBy(r => RateId(r)!.Value))
        {
            if (_entries.FirstOrDefault(e => e.Id == sameId.Key) is { } entry)
            {
                Take(sameId.FirstOrDefault(r => CanBe(r, entry) && HasRateOf(r, entry)) ?? sameId.First(), entry);
            }
        }
    }

    /// <summary>
    /// Matches the rows of an export from which the column for the type, the country, the state or a limit was removed. Such
    /// a row says less than it seems to: "GB" may be one region of GB. It is only matched when one entry fits, and it is
    /// only new when no entry fits.
    /// </summary>
    private void MatchRowsWithoutKeyColumn(IReadOnlyList<DataSyncMappedRow> rows)
    {
        MatchEach(rows, row => Free().Where(e => CanBe(row, e) && HasRateOf(row, e)).OrderByDescending(e => HasKeyOf(row, e)).FirstOrDefault());
        var left = rows.Where(r => !_matches.ContainsKey(r)).ToList();
        var free = Free().ToList();
        foreach (var row in left)
        {
            if (free.Where(e => CanBe(row, e)).Take(2).ToList() is [var only] && left.Count(r => CanBe(r, only)) == 1)
            {
                Take(row, only);
            }
            else if (_entries.Any(e => CanBe(row, e)))
            {
                _unclear.Add(row);
            }
        }
    }

    private void MatchEach(IReadOnlyList<DataSyncMappedRow> rows, Func<DataSyncMappedRow, ShippingRateEntry?> find, bool takesAgain = false)
    {
        foreach (var row in rows.Where(r => !_matches.ContainsKey(r) && !_unclear.Contains(r)))
        {
            if (find(row) is { } entry && (takesAgain || !_taken.Contains(entry)))
            {
                Take(row, entry);
            }
        }
    }

    private void Take(DataSyncMappedRow row, ShippingRateEntry entry)
    {
        _matches[row] = entry;
        _taken.Add(entry);
    }

    private void FindUnclearRows(IReadOnlyList<DataSyncMappedRow> rows)
    {
        foreach (var row in rows.Where(r => !_matches.ContainsKey(r)))
        {
            // With the ID column, a row without an ID is a new one
            if (RateType(row) == null ||
                (IsOwnRow(row) && !row.HasRawColumn(RateIdHeader) && HasBlankKey(row) && Free().Any(e => CanBe(row, e))))
            {
                _unclear.Add(row);
            }
        }
    }

    private static bool LacksKeyColumn(DataSyncMappedRow row) =>
        !row.HasColumn("RateType") || !row.HasColumn("CountryCode") || !row.HasColumn("RegionCode") ||
        (RateType(row) is { } type && LimitFields.TryGetValue(type, out var fields) && (!row.HasColumn(fields.Min) || !row.HasColumn(fields.Max)));

    /// <summary>
    /// True for a row of our own export, also without its ID columns. In any other file, a blank state simply is the whole
    /// country.
    /// </summary>
    private static bool IsOwnRow(DataSyncMappedRow row) =>
        row.HasRawColumn(RateIdHeader) || Guid.TryParse(row.Get("OptionKey"), out _) ||
        (row.HasColumn("FixedCost") && row.HasColumn("IncludeTaxInThreshold"));

    /// <summary>
    /// True when the row has a blank cell where our export writes what kind of entry it is, or where it applies.
    /// </summary>
    private static bool HasBlankKey(DataSyncMappedRow row) =>
        row.IsBlank("RateType") || row.IsBlank("RegionCode") || row.IsBlank("CountryCode") ||
        (RateType(row) is { } type && LimitFields.TryGetValue(type, out var fields) && (row.IsBlank(fields.Min) || row.IsBlank(fields.Max)));

    /// <summary>
    /// True when the row, read literally, is this entry.
    /// </summary>
    private static bool HasKeyOf(DataSyncMappedRow row, ShippingRateEntry entry) =>
        RateType(row) == entry.RateType && HasPlaceOf(row, entry) && HasLimitsOf(row, entry, blankAgrees: false);

    /// <summary>
    /// True when no filled cell of the row contradicts the entry.
    /// </summary>
    private static bool CanBe(DataSyncMappedRow row, ShippingRateEntry entry) =>
        (row.Get("RateType") == null
            ? LimitFields.Keys.All(t => t == entry.RateType || !HasLimits(row, t))
            : ShippingDataSyncProcessor.NormalizeRateType(row.Get("RateType")) == entry.RateType) &&
        (row.Get("CountryCode") == null || ShippingDataSyncProcessor.NormalizeCountry(row.Get("CountryCode")) == entry.CountryCode) &&
        (row.Get("RegionCode") == null || ShippingDataSyncProcessor.NormalizeRegion(row.Get("RegionCode")) == entry.RegionCode) &&
        HasLimitsOf(row, entry, blankAgrees: true);

    private static bool HasPlaceOf(DataSyncMappedRow row, ShippingRateEntry entry) =>
        ShippingDataSyncProcessor.NormalizeCountry(row.Get("CountryCode")) == entry.CountryCode &&
        ShippingDataSyncProcessor.NormalizeRegion(row.Get("RegionCode")) == entry.RegionCode;

    private static bool HasRateOf(DataSyncMappedRow row, ShippingRateEntry entry) =>
        row.Get("Cost") == null || (entry.Rate.HasValue && DataSyncCellComparer.SameNumber(row.GetDecimal("Cost"), entry.Rate, RateDecimals));

    private static bool HasLimitsOf(DataSyncMappedRow row, ShippingRateEntry entry, bool blankAgrees)
    {
        if (!LimitFields.TryGetValue(entry.RateType, out var fields))
        {
            return true;
        }

        return HasLimit(fields.Min, entry.Min, LowestMin(entry.RateType)) && HasLimit(fields.Max, entry.Max, null);

        bool HasLimit(string field, decimal? current, decimal? defaultValue)
        {
            if (row.Get(field) == null)
            {
                // A file without the column cannot disagree about the upper limit
                return blankAgrees || current == defaultValue || (field == fields.Max && !row.HasColumn(field));
            }

            return DataSyncCellComparer.SameNumber(row.GetDecimal(field), current, entry.RateType == "weight_tier" ? WeightDecimals : RateDecimals);
        }
    }

    /// <summary>
    /// Two tiers of one place cannot start or end at the same limit, so a row with one limit of an existing tier is that
    /// tier with its other limit edited or left blank.
    /// </summary>
    private static bool IsTierWithOtherLimit(DataSyncMappedRow row, ShippingRateEntry entry)
    {
        if (RateType(row) != entry.RateType || !HasPlaceOf(row, entry) || !LimitFields.TryGetValue(entry.RateType, out var fields))
        {
            return false;
        }

        var decimals = entry.RateType == "weight_tier" ? WeightDecimals : RateDecimals;
        return (row.Get(fields.Min) != null && DataSyncCellComparer.SameNumber(row.GetDecimal(fields.Min), entry.Min, decimals)) ||
               (row.Get(fields.Max) != null && DataSyncCellComparer.SameNumber(row.GetDecimal(fields.Max), entry.Max, decimals));
    }

    public static decimal LowestMin(string rateType) => rateType == "quantity_tier" ? 1m : 0m;
}
