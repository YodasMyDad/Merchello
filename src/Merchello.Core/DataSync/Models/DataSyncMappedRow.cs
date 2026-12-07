using System.Globalization;

namespace Merchello.Core.DataSync.Models;

public class DataSyncMappedRow(DataSyncTableRow rawRow, IReadOnlyDictionary<string, string> targetToSourceMap)
{
    public int RowNumber => rawRow.RowNumber;
    public DataSyncTableRow RawRow => rawRow;

    public string? Get(string targetField)
    {
        if (!targetToSourceMap.TryGetValue(targetField, out var sourceHeader))
        {
            return null;
        }

        var value = rawRow[sourceHeader];
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public string? GetRaw(string targetField)
    {
        if (!targetToSourceMap.TryGetValue(targetField, out var sourceHeader))
        {
            return null;
        }

        return rawRow[sourceHeader];
    }

    public string? GetSourceColumn(string targetField) =>
        targetToSourceMap.TryGetValue(targetField, out var sourceHeader) ? sourceHeader : null;

    public decimal? GetDecimal(string targetField)
    {
        var raw = Get(targetField);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    public int? GetInt(string targetField)
    {
        var raw = Get(targetField);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var dec) &&
            dec == Math.Truncate(dec) &&
            dec is >= int.MinValue and <= int.MaxValue)
        {
            return (int)dec;
        }

        return null;
    }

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

    public DateTime? GetDateTimeUtc(string targetField)
    {
        var raw = Get(targetField);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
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
