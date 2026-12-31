using System.Globalization;

namespace Merchello.Core.DataSync.Models;

public class DataSyncMappedRow(DataSyncTableRow rawRow, IReadOnlyDictionary<string, string> targetToSourceMap)
{
    /// <summary>
    /// Lists the columns that a row does not have, for sources whose rows have different fields.
    /// </summary>
    public const string NotSentHeader = "Merchello Not Sent";
    public const char NotSentSeparator = '|';

    public int RowNumber => rawRow.RowNumber;
    public DataSyncTableRow RawRow => rawRow;

    public string? Get(string targetField)
    {
        if (!targetToSourceMap.TryGetValue(targetField, out var sourceHeader))
        {
            return null;
        }

        return Clean(rawRow[sourceHeader]);
    }

    /// <summary>
    /// True when the file has a column for this field. A field without a column is never changed by an import.
    /// </summary>
    public bool HasColumn(string targetField) =>
        targetToSourceMap.TryGetValue(targetField, out var sourceHeader) && HasRawColumn(sourceHeader);

    /// <summary>
    /// True when the file has a column for this field and this row leaves it empty.
    /// </summary>
    public bool IsBlank(string targetField) => HasColumn(targetField) && Get(targetField) == null;

    /// <summary>
    /// True when the row has this column. A cell that was filled in later counts, also when the source did not send it.
    /// </summary>
    public bool HasRawColumn(string header) =>
        rawRow.Values.TryGetValue(header, out var value) && (!string.IsNullOrWhiteSpace(value) || !IsNotSent(header));

    private bool IsNotSent(string header) =>
        !string.IsNullOrEmpty(rawRow[NotSentHeader]) &&
        rawRow[NotSentHeader]!.Split(NotSentSeparator).Contains(header, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when the cell is the current value without the apostrophe that the automatic correction took off. Files of
    /// earlier releases do not mark an apostrophe that the merchant typed.
    /// </summary>
    public bool IsWithoutApostropheOf(string targetField, string? current) =>
        targetToSourceMap.TryGetValue(targetField, out var sourceHeader) &&
        rawRow.IsWithoutApostrophe(sourceHeader) &&
        DataSyncCellComparer.SameText($"'{rawRow[sourceHeader]}", current);

    /// <summary>
    /// Reads a column that has no target field, such as the price column of a market.
    /// </summary>
    public string? GetFromColumn(string header) => Clean(rawRow[header]);

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : DataSyncCellEscaping.Unescape(value).Trim();

    public string? GetRaw(string targetField)
    {
        if (!targetToSourceMap.TryGetValue(targetField, out var sourceHeader))
        {
            return null;
        }

        return rawRow[sourceHeader] is { } value ? DataSyncCellEscaping.Unescape(value) : null;
    }

    public string? GetSourceColumn(string targetField) =>
        targetToSourceMap.TryGetValue(targetField, out var sourceHeader) ? sourceHeader : null;

    public decimal? GetDecimal(string targetField) => DataSyncNumberParser.Parse(Get(targetField)).Value;

    public int? GetInt(string targetField) => ToInt(Get(targetField));

    /// <summary>
    /// Reads a whole number. Returns null for fractions and for numbers that are too large to store.
    /// </summary>
    public static int? ToInt(string? raw) =>
        DataSyncNumberParser.Parse(raw).Value is { } value &&
        value == Math.Truncate(value) &&
        value is >= int.MinValue and <= int.MaxValue
            ? (int)value
            : null;

    public bool? GetBool(string targetField)
    {
        var raw = Get(targetField);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "yes" or "y" or "on" or "subscribed" => true,
            "false" or "0" or "no" or "n" or "off" or "not_subscribed" => false,
            _ => null
        };
    }

    public DateTime? GetDateTimeUtc(string targetField) => ParseDateTimeUtc(Get(targetField));

    public static DateTime? ParseDateTimeUtc(string? raw)
    {
        raw = raw?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        // Judge.me and our own review export write "2026-01-31 09:00:00 UTC"
        if (raw.EndsWith(" UTC", StringComparison.OrdinalIgnoreCase) || raw.EndsWith(" GMT", StringComparison.OrdinalIgnoreCase))
        {
            raw = raw[..^4].TrimEnd();
        }

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            return dto.UtcDateTime;
        }

        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }

        return null;
    }

    public static Dictionary<string, string> BuildTargetMap(IEnumerable<Dtos.DataSyncColumnMappingDto> mappings)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in mappings)
        {
            if (!string.IsNullOrWhiteSpace(mapping.TargetField) &&
                !string.IsNullOrWhiteSpace(mapping.SourceHeader) &&
                !map.ContainsKey(mapping.TargetField))
            {
                map[mapping.TargetField] = mapping.SourceHeader;
            }
        }

        return map;
    }
}
