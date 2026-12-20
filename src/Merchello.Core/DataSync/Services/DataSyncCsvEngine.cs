using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;

namespace Merchello.Core.DataSync.Services;

public partial class DataSyncCsvEngine : IDataSyncCsvEngine
{
    // Windows-1252 mapping for bytes 0x80..0x9F (all other byte values map 1:1 to Unicode U+0000..U+00FF)
    private static readonly char[] Cp1252HighChars =
    [
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178'
    ];

    private static readonly Dictionary<char, byte> UnicodeToCp1252High = BuildReverseCp1252Map();

    private static readonly char[] CandidateDelimiters = [',', ';', '\t', '|'];

    private static readonly HashSet<string> IdentifierHeaderHints = new(StringComparer.OrdinalIgnoreCase)
    {
        "sku", "barcode", "barcodes", "gtin", "ean", "upc", "isbn", "phone", "zip", "postal", "id", "hs code"
    };

    private static readonly HashSet<string> HtmlHeaderHints = new(StringComparer.OrdinalIgnoreCase)
    {
        "body (html)", "bodyhtml", "description", "description (html)", "html"
    };

    [GeneratedRegex(@"^\d+(?:\.\d+)?[Ee][+-]?\d+$", RegexOptions.Compiled)]
    private static partial Regex ScientificNotationRegex();

    [GeneratedRegex(@"<img\b[^>]*?\bsrc\s*=\s*[""'](?<url>https?://cdn\.shopify\.com/[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ShopifyCdnImgRegex();

    [GeneratedRegex(@"^([a-zA-Z])-(\d+[a-zA-Z]?)$", RegexOptions.Compiled)]
    private static partial Regex HyphenatedSizeSlugRegex();

    [GeneratedRegex(@"^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.Compiled)]
    private static partial Regex LowercaseSlugRegex();

    [GeneratedRegex(@"^[\s\p{Sc}]*(-?\d[\d,\s]*\.?\d*)\s*[\p{Sc}]*$", RegexOptions.Compiled)]
    private static partial Regex CurrencyAmountRegex();

    public async Task<DataSyncTableDocument> ParseAndInspectAsync(
        Stream stream,
        DataSyncImportOptionsDto? options = null,
        IReadOnlyList<DataSyncCellOverrideDto>? overrides = null,
        CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, cancellationToken);
        return ParseAndInspectBytes(ms.ToArray(), options, overrides);
    }

    public DataSyncTableDocument ParseAndInspectBytes(
        byte[] bytes,
        DataSyncImportOptionsDto? options = null,
        IReadOnlyList<DataSyncCellOverrideDto>? overrides = null)
    {
        var enabledFixes = new HashSet<string>(
            options?.EnabledAutoFixes ?? [],
            StringComparer.OrdinalIgnoreCase);

        var health = new DataSyncFileHealthDto();

        // 1. Decode bytes with encoding/BOM/NUL inspection
        var text = DecodeBytes(bytes, health);

        // 2. Inspect line endings & replacement chars
        DetectLineEndingsAndControlChars(text, health);

        // 3. Detect delimiter
        var delimiter = DetectDelimiter(text);
        health.DetectedDelimiter = delimiter == '\t' ? "\\t" : delimiter.ToString();

        // 4. Parse RFC-4180 records
        var rawRecords = ParseRecords(text, delimiter, out var unclosedQuote);
        health.UnclosedQuoteDetected = unclosedQuote;

        if (rawRecords.Count == 0)
        {
            BuildSuggestions(health, enabledFixes, options);
            return new DataSyncTableDocument
            {
                Headers = [],
                Rows = [],
                FileHealth = health
            };
        }

        // 5. Extract and deduplicate headers
        var rawHeaders = rawRecords[0];
        var headers = new List<string>(rawHeaders.Count);
        var seenHeaders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var duplicateHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rawHeaders.Count; i++)
        {
            var header = CleanHeader(rawHeaders[i]);
            if (string.IsNullOrWhiteSpace(header))
            {
                header = $"Column_{i + 1}";
            }

            if (seenHeaders.TryGetValue(header, out var count))
            {
                duplicateHeaders.Add(header);
                count++;
                seenHeaders[header] = count;
                headers.Add($"{header} ({count})");
            }
            else
            {
                seenHeaders[header] = 1;
                headers.Add(header);
            }
        }

        health.DuplicateHeaders = [.. duplicateHeaders];

        // 6. Inspect cells and apply enabled auto-fixes
        var rows = new List<DataSyncTableRow>(Math.Max(0, rawRecords.Count - 1));
        var embeddedCdnUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var repairMojibake = enabledFixes.Contains(DataSyncAutoFixCodes.RepairMojibake);
        var cleanInvisible = enabledFixes.Contains(DataSyncAutoFixCodes.CleanInvisibleUnicode);
        var stripLeadingApostrophe = enabledFixes.Contains(DataSyncAutoFixCodes.StripLeadingApostrophes);
        var stripCurrency = enabledFixes.Contains(DataSyncAutoFixCodes.StripCurrencySymbols);

        for (var r = 1; r < rawRecords.Count; r++)
        {
            var record = rawRecords[r];
            // Skip completely empty trailing rows
            if (record.Count == 1 && string.IsNullOrEmpty(record[0]))
            {
                continue;
            }

            if (record.Count != headers.Count)
            {
                health.WidthMismatchRowCount++;
            }

            var values = new Dictionary<string, string?>(headers.Count, StringComparer.OrdinalIgnoreCase);
            for (var c = 0; c < headers.Count; c++)
            {
                var header = headers[c];
                var cell = c < record.Count ? record[c] : null;

                if (!string.IsNullOrEmpty(cell))
                {
                    // Mojibake inspection & optional repair
                    var repaired = RepairMojibake(cell, out var mojibakeHits);
                    if (mojibakeHits > 0)
                    {
                        health.MojibakeHitCount += mojibakeHits;
                        if (repairMojibake)
                        {
                            cell = repaired;
                        }
                    }

                    // Invisible unicode inspection & optional repair
                    var cleaned = CleanInvisibleUnicode(cell, out var invisibleHits);
                    if (invisibleHits > 0)
                    {
                        health.InvisibleUnicodeCount += invisibleHits;
                        if (cleanInvisible)
                        {
                            cell = cleaned;
                        }
                    }

                    // Leading apostrophe inspection & optional repair (e.g. Shopify Excel-safe phones/zips)
                    if (cell.Length >= 2 && cell[0] == '\'' && (char.IsDigit(cell[1]) || cell[1] == '+' || cell[1] == '('))
                    {
                        health.LeadingApostropheCount++;
                        if (stripLeadingApostrophe)
                        {
                            cell = cell[1..];
                        }
                    }

                    // Scientific notation inspection on identifier-like columns
                    if (IsIdentifierHeader(header) && ScientificNotationRegex().IsMatch(cell.Trim()))
                    {
                        health.ScientificNotationCount++;
                    }

                    // Embedded Shopify CDN images in HTML columns
                    if (IsHtmlHeader(header) && cell.Contains("cdn.shopify.com", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (Match match in ShopifyCdnImgRegex().Matches(cell))
                        {
                            var url = match.Groups["url"].Value;
                            if (!string.IsNullOrWhiteSpace(url))
                            {
                                embeddedCdnUrls.Add(url);
                            }
                        }
                    }

                    // Optional currency symbol stripping on price/money columns
                    if (stripCurrency && IsMoneyHeader(header))
                    {
                        cell = StripCurrencySymbol(cell);
                    }
                }

                values[header] = cell;
            }

            // Spreadsheet row number: row 1 is header, row 2 is first data record
            rows.Add(new DataSyncTableRow(r + 1, values));
        }

        health.EmbeddedShopifyCdnImageCount = embeddedCdnUrls.Count;

        // 7. Apply inline cell overrides last (user edits always take precedence)
        if (overrides is { Count: > 0 })
        {
            var rowsByNumber = rows.ToDictionary(x => x.RowNumber);
            foreach (var cellOverride in overrides)
            {
                if (rowsByNumber.TryGetValue(cellOverride.RowNumber, out var targetRow) &&
                    !string.IsNullOrWhiteSpace(cellOverride.ColumnName))
                {
                    targetRow[cellOverride.ColumnName] = cellOverride.Value;
                }
            }
        }

        // 8. Build actionable auto-fix suggestions
        BuildSuggestions(health, enabledFixes, options);

        return new DataSyncTableDocument
        {
            Headers = headers,
            Rows = rows,
            FileHealth = health
        };
    }

    public string RepairMojibake(string input, out int replacements)
    {
        replacements = 0;
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        // Fast path: check if any character could be a UTF-8 lead byte in CP1252 (0xC2..0xF4)
        var hasCandidate = false;
        for (var i = 0; i < input.Length; i++)
        {
            if (TryCharToCp1252Byte(input[i], out var b) && b is >= 0xC2 and <= 0xF4)
            {
                hasCandidate = true;
                break;
            }
        }

        if (!hasCandidate)
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        Span<byte> utf8Buf = stackalloc byte[4];
        var index = 0;

        while (index < input.Length)
        {
            if (TryCharToCp1252Byte(input[index], out var b0) && b0 is >= 0xC2 and <= 0xF4)
            {
                var expectedLen = b0 switch
                {
                    <= 0xDF => 2,
                    <= 0xEF => 3,
                    _ => 4
                };

                if (index + expectedLen <= input.Length &&
                    TryExtractUtf8Sequence(input, index, expectedLen, utf8Buf, out var decodedRune))
                {
                    // Guard against decoding into C1 control characters (U+0080..U+009F) or U+FFFD
                    if (decodedRune.Value >= 0xA0 && decodedRune.Value != 0xFFFD)
                    {
                        sb.Append(decodedRune.ToString());
                        replacements++;
                        index += expectedLen;
                        continue;
                    }
                }
            }

            sb.Append(input[index]);
            index++;
        }

        return replacements > 0 ? sb.ToString() : input;
    }

    public string CleanInvisibleUnicode(string input, out int replacements)
    {
        replacements = 0;
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        var needsClean = false;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch is '\u00A0' or '\u200B' or '\u200C' or '\uFEFF' or '\u00AD' or '\u2028' or '\u2029')
            {
                needsClean = true;
                break;
            }
        }

        if (!needsClean)
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            switch (ch)
            {
                case '\u00A0':
                    sb.Append(' ');
                    replacements++;
                    break;
                case '\u2028':
                case '\u2029':
                    sb.Append('\n');
                    replacements++;
                    break;
                case '\u200B':
                case '\u200C':
                case '\uFEFF':
                case '\u00AD':
                    replacements++;
                    break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        return sb.ToString();
    }

    public string NormalizeOptionValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var trimmed = value.Trim();

        // Handle martial arts / apparel size slugs like "a-0", "a-1", "a-2", "a-2l", "m-0" -> "A0", "A1", "A2", "A2L", "M0"
        var sizeMatch = HyphenatedSizeSlugRegex().Match(trimmed);
        if (sizeMatch.Success)
        {
            return (sizeMatch.Groups[1].Value + sizeMatch.Groups[2].Value).ToUpperInvariant();
        }

        // Only normalize values that clearly look like lowercase Shopify category-metafield slugs (e.g. "white", "royal-blue")
        if (LowercaseSlugRegex().IsMatch(trimmed) && trimmed.Any(char.IsLetter))
        {
            var parts = trimmed.Split('-', StringSplitOptions.RemoveEmptyEntries);
            return string.Join(' ', parts.Select(p =>
                p.Length == 1
                    ? p.ToUpperInvariant()
                    : char.ToUpperInvariant(p[0]) + p[1..]));
        }

        return trimmed;
    }

    public async Task WriteCsvAsync(
        Stream output,
        IReadOnlyList<string> headers,
        IEnumerable<IReadOnlyDictionary<string, string?>> rows,
        bool sanitizeFormulas = true,
        CancellationToken cancellationToken = default)
    {
        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), bufferSize: 16384, leaveOpen: true);

        await writer.WriteLineAsync(string.Join(',', headers.Select(h => FormatCsvCell(h, sanitizeFormulas))));

        var sb = new StringBuilder(512);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.Clear();

            for (var i = 0; i < headers.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                row.TryGetValue(headers[i], out var value);
                sb.Append(FormatCsvCell(value, sanitizeFormulas));
            }

            await writer.WriteLineAsync(sb.ToString());
        }

        await writer.FlushAsync(cancellationToken);
    }

    public async Task<int> WriteCsvAsync(
        Stream output,
        IReadOnlyList<string> headers,
        IAsyncEnumerable<IReadOnlyDictionary<string, string?>> rows,
        bool sanitizeFormulas = true,
        CancellationToken cancellationToken = default)
    {
        await using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), bufferSize: 16384, leaveOpen: true);

        await writer.WriteLineAsync(string.Join(',', headers.Select(h => FormatCsvCell(h, sanitizeFormulas))));

        var sb = new StringBuilder(512);
        var rowCount = 0;
        await foreach (var row in rows.WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.Clear();

            for (var i = 0; i < headers.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                row.TryGetValue(headers[i], out var value);
                sb.Append(FormatCsvCell(value, sanitizeFormulas));
            }

            await writer.WriteLineAsync(sb.ToString());
            rowCount++;

            if (rowCount % 500 == 0)
            {
                await writer.FlushAsync(cancellationToken);
            }
        }

        await writer.FlushAsync(cancellationToken);
        return rowCount;
    }

    public string FormatCsvCell(string? value, bool sanitizeFormulas = true)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var output = value;

        if (sanitizeFormulas && ShouldNeutralizeFormula(output))
        {
            output = "'" + output;
        }

        var requiresQuotes = output.IndexOfAny([',', '"', '\r', '\n']) >= 0;
        if (!requiresQuotes)
        {
            return output;
        }

        return "\"" + output.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static bool ShouldNeutralizeFormula(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var first = value[0];
        if (first is '=' or '@' or '\t' or '\r' or '\n')
        {
            return true;
        }

        var trimmedStart = value.TrimStart();
        if (trimmedStart.Length > 0)
        {
            var trimmedFirst = trimmedStart[0];
            if (trimmedFirst is '=' or '@')
            {
                return true;
            }

            if (trimmedFirst is '+' or '-')
            {
                // Allow plain signed numbers (e.g. "-12.50") without breaking spreadsheet numeric columns
                return !decimal.TryParse(trimmedStart, NumberStyles.Number, CultureInfo.InvariantCulture, out _);
            }
        }

        return false;
    }

    private static string DecodeBytes(byte[] bytes, DataSyncFileHealthDto health)
    {
        if (bytes.Length == 0)
        {
            health.DetectedEncoding = "UTF-8";
            health.IsValidUtf8 = true;
            return string.Empty;
        }

        // UTF-8 BOM
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            health.HasBom = true;
            if (TryDecodeStrictUtf8(bytes.AsSpan(3), out var decoded))
            {
                health.DetectedEncoding = "UTF-8 (BOM)";
                health.IsValidUtf8 = true;
                return StripNulBytes(decoded, health);
            }

            health.DetectedEncoding = "Windows-1252";
            health.IsValidUtf8 = false;
            return StripNulBytes(DecodeCp1252(bytes.AsSpan(3)), health);
        }

        // UTF-16 LE BOM
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            health.HasBom = true;
            health.DetectedEncoding = "UTF-16 LE";
            health.IsValidUtf8 = false;
            return StripNulBytes(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), health);
        }

        // UTF-16 BE BOM
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            health.HasBom = true;
            health.DetectedEncoding = "UTF-16 BE";
            health.IsValidUtf8 = false;
            return StripNulBytes(Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), health);
        }

        // Strict UTF-8 check
        if (TryDecodeStrictUtf8(bytes, out var utf8Text))
        {
            health.DetectedEncoding = "UTF-8";
            health.IsValidUtf8 = true;
            return StripNulBytes(utf8Text, health);
        }

        // Fallback to Windows-1252 (most common Excel legacy export encoding)
        health.DetectedEncoding = "Windows-1252";
        health.IsValidUtf8 = false;
        return StripNulBytes(DecodeCp1252(bytes), health);
    }

    private static string StripNulBytes(string text, DataSyncFileHealthDto health)
    {
        if (!text.Contains('\0'))
        {
            return text;
        }

        health.HasNulBytes = true;
        return text.Replace("\0", string.Empty, StringComparison.Ordinal);
    }

    private static bool TryDecodeStrictUtf8(ReadOnlySpan<byte> bytes, out string decoded)
    {
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        try
        {
            decoded = strictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            decoded = string.Empty;
            return false;
        }
    }

    private static string DecodeCp1252(ReadOnlySpan<byte> bytes)
    {
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            chars[i] = b is >= 0x80 and <= 0x9F
                ? Cp1252HighChars[b - 0x80]
                : (char)b;
        }

        return new string(chars);
    }

    private static bool TryCharToCp1252Byte(char ch, out byte b)
    {
        if (ch <= 0x7F)
        {
            b = (byte)ch;
            return true;
        }

        if (ch is >= '\u00A0' and <= '\u00FF')
        {
            b = (byte)ch;
            return true;
        }

        return UnicodeToCp1252High.TryGetValue(ch, out b);
    }

    private static bool TryExtractUtf8Sequence(
        string input,
        int startIndex,
        int length,
        Span<byte> utf8Buf,
        out Rune decodedRune)
    {
        decodedRune = default;

        for (var i = 0; i < length; i++)
        {
            if (!TryCharToCp1252Byte(input[startIndex + i], out var b))
            {
                return false;
            }

            if (i > 0 && (b < 0x80 || b > 0xBF))
            {
                return false;
            }

            utf8Buf[i] = b;
        }

        var status = Rune.DecodeFromUtf8(utf8Buf[..length], out decodedRune, out var bytesConsumed);
        return status == System.Buffers.OperationStatus.Done && bytesConsumed == length;
    }

    private static void DetectLineEndingsAndControlChars(string text, DataSyncFileHealthDto health)
    {
        var hasCrlf = false;
        var hasLfOnly = false;
        var replacementCount = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\uFFFD')
            {
                replacementCount++;
            }
            else if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    hasCrlf = true;
                    i++;
                }
            }
            else if (ch == '\n')
            {
                hasLfOnly = true;
            }
        }

        health.HasMixedLineEndings = hasCrlf && hasLfOnly;
        health.ReplacementCharCount = replacementCount;
    }

    private static char DetectDelimiter(string text)
    {
        // Sample up to first 12 logical lines outside quoted strings
        var sampleLines = new List<string>(12);
        var inQuotes = false;
        var lineStart = 0;

        for (var i = 0; i < text.Length && sampleLines.Count < 12; i++)
        {
            var ch = text[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && (ch == '\n' || ch == '\r'))
            {
                if (i > lineStart)
                {
                    var line = text[lineStart..i];
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        sampleLines.Add(line);
                    }
                }

                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                lineStart = i + 1;
            }
        }

        if (sampleLines.Count == 0 && text.Length > lineStart)
        {
            var last = text[lineStart..];
            if (!string.IsNullOrWhiteSpace(last))
            {
                sampleLines.Add(last);
            }
        }

        if (sampleLines.Count == 0)
        {
            return ',';
        }

        var bestDelimiter = ',';
        var bestScore = -1d;

        foreach (var candidate in CandidateDelimiters)
        {
            var counts = sampleLines.Select(l => CountDelimiterOutsideQuotes(l, candidate)).ToList();
            var headerCount = counts[0];
            if (headerCount <= 0)
            {
                continue;
            }

            var matchingLines = counts.Count(c => c == headerCount);
            var consistency = (double)matchingLines / counts.Count;
            // Favor consistent delimiter counts across rows, with slight preference for comma on ties
            var score = (consistency * 100d) + Math.Min(headerCount, 50) + (candidate == ',' ? 0.5d : 0d);

            if (score > bestScore)
            {
                bestScore = score;
                bestDelimiter = candidate;
            }
        }

        return bestDelimiter;
    }

    private static int CountDelimiterOutsideQuotes(string line, char delimiter)
    {
        var count = 0;
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && ch == delimiter)
            {
                count++;
            }
        }

        return count;
    }

    private static List<List<string>> ParseRecords(string text, char delimiter, out bool unclosedQuote)
    {
        var records = new List<List<string>>();
        var currentRecord = new List<string>();
        var currentField = new StringBuilder();
        var inQuotes = false;
        var fieldStarted = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        currentField.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    currentField.Append(ch);
                }

                continue;
            }

            if (ch == '"' && !fieldStarted)
            {
                inQuotes = true;
                fieldStarted = true;
            }
            else if (ch == delimiter)
            {
                currentRecord.Add(currentField.ToString());
                currentField.Clear();
                fieldStarted = false;
            }
            else if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                currentRecord.Add(currentField.ToString());
                currentField.Clear();
                fieldStarted = false;
                records.Add(currentRecord);
                currentRecord = [];
            }
            else
            {
                currentField.Append(ch);
                fieldStarted = true;
            }
        }

        unclosedQuote = inQuotes;

        if (fieldStarted || currentRecord.Count > 0 || currentField.Length > 0)
        {
            currentRecord.Add(currentField.ToString());
            records.Add(currentRecord);
        }

        return records;
    }

    private static string CleanHeader(string raw) =>
        raw.Trim().TrimStart('\uFEFF');

    private static bool IsIdentifierHeader(string header) =>
        IdentifierHeaderHints.Any(hint => header.Contains(hint, StringComparison.OrdinalIgnoreCase));

    private static bool IsHtmlHeader(string header) =>
        HtmlHeaderHints.Any(hint => header.Equals(hint, StringComparison.OrdinalIgnoreCase)) ||
        header.Contains("html", StringComparison.OrdinalIgnoreCase);

    private static bool IsMoneyHeader(string header) =>
        header.Contains("price", StringComparison.OrdinalIgnoreCase) ||
        header.Contains("cost", StringComparison.OrdinalIgnoreCase) ||
        header.Contains("total", StringComparison.OrdinalIgnoreCase) ||
        header.Contains("tax", StringComparison.OrdinalIgnoreCase) ||
        header.Contains("shipping", StringComparison.OrdinalIgnoreCase) ||
        header.Contains("discount", StringComparison.OrdinalIgnoreCase) ||
        header.Contains("refund", StringComparison.OrdinalIgnoreCase) ||
        header.Contains("balance", StringComparison.OrdinalIgnoreCase);

    private static string StripCurrencySymbol(string value)
    {
        var match = CurrencyAmountRegex().Match(value.Trim());
        if (!match.Success)
        {
            return value;
        }

        var numeric = match.Groups[1].Value.Replace(",", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal);
        return decimal.TryParse(numeric, NumberStyles.Number, CultureInfo.InvariantCulture, out _)
            ? numeric
            : value;
    }

    private static void BuildSuggestions(
        DataSyncFileHealthDto health,
        HashSet<string> enabledFixes,
        DataSyncImportOptionsDto? options)
    {
        if (!health.IsValidUtf8)
        {
            health.Suggestions.Add(new DataSyncAutoFixSuggestionDto
            {
                Code = DataSyncAutoFixCodes.TranscodeUtf8,
                Title = $"Transcoded {health.DetectedEncoding} to UTF-8",
                Description = $"File was encoded as {health.DetectedEncoding} instead of UTF-8. Merchello automatically decoded it to UTF-8 so accented characters import cleanly.",
                AffectedCount = 1,
                Applied = true,
                Severity = DataSyncIssueSeverity.Info
            });
        }

        if (health.MojibakeHitCount > 0)
        {
            health.Suggestions.Add(new DataSyncAutoFixSuggestionDto
            {
                Code = DataSyncAutoFixCodes.RepairMojibake,
                Title = "Repair corrupted UTF-8 characters (mojibake)",
                Description = $"Detected {health.MojibakeHitCount} double-encoded sequence(s) (e.g. CafÃ© or â€™) that can be safely restored to UTF-8.",
                AffectedCount = health.MojibakeHitCount,
                Applied = enabledFixes.Contains(DataSyncAutoFixCodes.RepairMojibake),
                Severity = DataSyncIssueSeverity.Warning
            });
        }

        if (health.InvisibleUnicodeCount > 0)
        {
            health.Suggestions.Add(new DataSyncAutoFixSuggestionDto
            {
                Code = DataSyncAutoFixCodes.CleanInvisibleUnicode,
                Title = "Clean non-breaking spaces & zero-width characters",
                Description = $"Detected {health.InvisibleUnicodeCount} non-breaking space or invisible Unicode character(s) that can cause search/SKU mismatches.",
                AffectedCount = health.InvisibleUnicodeCount,
                Applied = enabledFixes.Contains(DataSyncAutoFixCodes.CleanInvisibleUnicode),
                Severity = DataSyncIssueSeverity.Info
            });
        }

        if (health.LeadingApostropheCount > 0)
        {
            health.Suggestions.Add(new DataSyncAutoFixSuggestionDto
            {
                Code = DataSyncAutoFixCodes.StripLeadingApostrophes,
                Title = "Strip leading apostrophes from phone/postal fields",
                Description = $"Detected {health.LeadingApostropheCount} value(s) prefixed with an Excel-escape apostrophe (e.g. '+44...).",
                AffectedCount = health.LeadingApostropheCount,
                Applied = enabledFixes.Contains(DataSyncAutoFixCodes.StripLeadingApostrophes),
                Severity = DataSyncIssueSeverity.Info
            });
        }

        if (health.EmbeddedShopifyCdnImageCount > 0)
        {
            health.Suggestions.Add(new DataSyncAutoFixSuggestionDto
            {
                Code = DataSyncAutoFixCodes.LocalizeBodyHtmlImages,
                Title = "Download & re-host embedded Shopify CDN images in descriptions",
                Description = $"Found {health.EmbeddedShopifyCdnImageCount} Shopify CDN image URL(s) inside HTML product descriptions. Re-hosting into Umbraco Media prevents broken images after closing Shopify.",
                AffectedCount = health.EmbeddedShopifyCdnImageCount,
                Applied = options?.LocalizeBodyHtmlImages ?? true,
                Severity = DataSyncIssueSeverity.Warning
            });
        }
    }

    private static Dictionary<char, byte> BuildReverseCp1252Map()
    {
        var map = new Dictionary<char, byte>(32);
        for (var i = 0; i < Cp1252HighChars.Length; i++)
        {
            map[Cp1252HighChars[i]] = (byte)(0x80 + i);
        }

        return map;
    }
}
