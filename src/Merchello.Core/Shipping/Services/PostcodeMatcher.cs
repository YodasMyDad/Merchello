using System.Globalization;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Services.Interfaces;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// Service for matching postcodes against postcode rules.
/// Uses "most specific rule wins" logic for determining which rule applies.
/// </summary>
public partial class PostcodeMatcher : IPostcodeMatcher
{
    /// <summary>
    /// Normalizes a postcode for comparison (uppercase, no spaces/hyphens).
    /// </summary>
    public static string Normalize(string postcode) =>
        postcode.Trim().ToUpperInvariant().Replace(" ", "").Replace("-", "");

    /// <summary>
    /// Validates a postcode rule pattern for the specified match type.
    /// </summary>
    public static bool TryValidatePattern(PostcodeMatchType matchType, string? pattern, out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            errorMessage = "Postcode pattern is required";
            return false;
        }

        var trimmed = pattern.Trim();

        switch (matchType)
        {
            case PostcodeMatchType.Prefix:
            case PostcodeMatchType.Exact:
                if (string.IsNullOrEmpty(Normalize(trimmed)))
                {
                    errorMessage = "Postcode pattern must contain alphanumeric characters";
                    return false;
                }

                errorMessage = null;
                return true;

            case PostcodeMatchType.OutcodeRange:
                if (!TryParseOutcodeRange(trimmed, out _, out _, out _))
                {
                    errorMessage = "Invalid UK outcode range pattern. Expected format like 'IV21-IV28' or 'SW1A-SW1H' with matching area prefix and start <= end.";
                    return false;
                }

                errorMessage = null;
                return true;

            case PostcodeMatchType.NumericRange:
                if (!TryParseNumericRange(trimmed, out _, out _, out _, out _))
                {
                    errorMessage = "Invalid numeric postcode range pattern. Expected non-negative numeric format like '20010-21000' with start <= end.";
                    return false;
                }

                errorMessage = null;
                return true;

            default:
                errorMessage = $"Unsupported postcode match type: {matchType}";
                return false;
        }
    }

    /// <summary>
    /// Normalizes a rule pattern for duplicate detection across whitespace/casing differences.
    /// </summary>
    public static string NormalizePatternForComparison(PostcodeMatchType matchType, string pattern)
    {
        var trimmed = pattern.Trim();
        return matchType switch
        {
            PostcodeMatchType.OutcodeRange when trimmed.Split('-', 2) is { Length: 2 } parts =>
                $"{Normalize(parts[0])}-{Normalize(parts[1])}",
            PostcodeMatchType.NumericRange when trimmed.Split('-', 2) is { Length: 2 } parts =>
                $"{parts[0].Replace(" ", "").Trim()}-{parts[1].Replace(" ", "").Trim()}",
            _ => Normalize(trimmed)
        };
    }

    /// <inheritdoc />
    public bool IsMatch(string postalCode, ShippingPostcodeRuleSnapshot rule)
    {
        if (string.IsNullOrWhiteSpace(postalCode) || string.IsNullOrWhiteSpace(rule.Pattern))
            return false;

        var normalized = Normalize(postalCode);
        var pattern = rule.Pattern.Trim();

        return rule.MatchType switch
        {
            PostcodeMatchType.Prefix => MatchPrefix(normalized, pattern),
            PostcodeMatchType.OutcodeRange => MatchOutcodeRange(normalized, pattern),
            // For numeric range, trim and uppercase (preserve hyphens for ZIP+4 and international codes)
            PostcodeMatchType.NumericRange => MatchNumericRange(postalCode.Trim().ToUpperInvariant(), pattern),
            PostcodeMatchType.Exact => MatchExact(normalized, pattern),
            _ => false
        };
    }

    /// <inheritdoc />
    public PostcodeMatchResult EvaluateRules(
        string? postalCode,
        string countryCode,
        IReadOnlyCollection<ShippingPostcodeRuleSnapshot> rules)
    {
        // No postcode or no rules = no match (skip rule evaluation)
        if (string.IsNullOrWhiteSpace(postalCode) || rules.Count == 0)
            return new PostcodeMatchResult(false, 0m, null);

        // Filter to rules for this country and find matching rules
        var matchingRules = rules
            .Where(r => string.Equals(r.CountryCode, countryCode, StringComparison.OrdinalIgnoreCase))
            .Where(r => IsMatch(postalCode, r))
            .Select(r => (Rule: r, Specificity: GetSpecificity(r), RangeSpan: GetRangeSpan(r)))
            .OrderByDescending(x => x.Specificity)
            .ThenBy(x => x.RangeSpan) // Narrower ranges win over wider ranges at same specificity
            .ThenBy(x => x.Rule.Action) // Block (0) before Surcharge (10) at same specificity and span
            .ThenByDescending(x => x.Rule.Surcharge) // Deterministic tie-breaker when identical specificity/action
            .ToList();

        if (matchingRules.Count == 0)
            return new PostcodeMatchResult(false, 0m, null);

        // Most specific rule wins
        var winner = matchingRules[0].Rule;

        return winner.Action switch
        {
            PostcodeRuleAction.Block => new PostcodeMatchResult(true, 0m, winner),
            PostcodeRuleAction.Surcharge => new PostcodeMatchResult(false, winner.Surcharge, winner),
            _ => new PostcodeMatchResult(false, 0m, null)
        };
    }

    /// <summary>
    /// Gets the specificity score for a rule. Higher = more specific.
    /// </summary>
    private static int GetSpecificity(ShippingPostcodeRuleSnapshot rule)
    {
        return rule.MatchType switch
        {
            // Exact match is most specific
            PostcodeMatchType.Exact => 100,

            // Range matches are moderately specific (tie-broken by narrower range span)
            PostcodeMatchType.OutcodeRange => 50,
            PostcodeMatchType.NumericRange => 50,

            // Prefix: longer normalized prefixes are more specific (capped below Range tier)
            PostcodeMatchType.Prefix => 10 + Math.Min(Normalize(rule.Pattern).Length, 39),

            _ => 0
        };
    }

    /// <summary>
    /// Gets the span size of a range rule for tie-breaking overlapping ranges.
    /// Smaller span = narrower/more specific range. Non-range rules return 0.
    /// </summary>
    private static long GetRangeSpan(ShippingPostcodeRuleSnapshot rule)
    {
        return rule.MatchType switch
        {
            PostcodeMatchType.OutcodeRange when TryParseOutcodeRange(rule.Pattern.Trim(), out _, out var startOrdinal, out var endOrdinal) =>
                (long)(endOrdinal - startOrdinal) + 1L,
            PostcodeMatchType.NumericRange when TryParseNumericRange(rule.Pattern.Trim(), out var startNum, out var endNum, out _, out _) =>
                endNum - startNum >= long.MaxValue - 1L ? long.MaxValue : (endNum - startNum) + 1L,
            _ => 0L
        };
    }

    /// <summary>
    /// Matches postcodes starting with the pattern.
    /// </summary>
    private static bool MatchPrefix(string normalized, string pattern)
    {
        var normalizedPattern = Normalize(pattern);
        if (string.IsNullOrEmpty(normalizedPattern))
            return false;

        return normalized.StartsWith(normalizedPattern, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Matches UK postcodes within an outcode range (e.g., "IV21-IV28", "SW1A-SW1H").
    /// </summary>
    private static bool MatchOutcodeRange(string normalized, string pattern)
    {
        try
        {
            if (!TryParseOutcodeRange(pattern, out var rangePrefix, out var startOrdinal, out var endOrdinal))
                return false;

            // Extract the outcode from the postcode (UK format: outcode + valid 3-char incode)
            var outcode = ExtractUkOutcode(normalized);
            if (string.IsNullOrEmpty(outcode))
                return false;

            if (!TryParseUkOutcode(outcode, out var outcodePrefix, out var outcodeNum, out var outcodeSub))
                return false;

            if (!string.Equals(outcodePrefix, rangePrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            var outcodeOrdinal = ToUkOutcodeOrdinal(outcodeNum, outcodeSub, isUpperBound: false);
            return outcodeOrdinal >= startOrdinal && outcodeOrdinal <= endOrdinal;
        }
        catch
        {
            // Invalid pattern format - treat as no match
            return false;
        }
    }

    /// <summary>
    /// Matches numeric zip/postal codes within a range (e.g., "20010-21000", "00100-00199").
    /// Supports US ZIP+4 ("90210-1234"), spaced numeric postcodes ("111 22"), and hyphenated
    /// numeric postcodes ("00-001", "100-0001") while guarding leading-zero length mismatches.
    /// </summary>
    private static bool MatchNumericRange(string trimmedUpperPostcode, string pattern)
    {
        try
        {
            if (!TryParseNumericRange(pattern, out var startNum, out var endNum, out var startDigits, out var endDigits))
                return false;

            var numericPostcode = ExtractNumericPostcodeForRange(trimmedUpperPostcode, startDigits.Length, endDigits.Length);
            if (string.IsNullOrEmpty(numericPostcode))
                return false;

            // If range uses fixed-width leading zeros (e.g. "00100-00199"), require matching digit length
            // so shorter codes like "185" do not accidentally match 5-digit leading-zero ranges.
            if (startDigits.Length == endDigits.Length &&
                startDigits[0] == '0' &&
                numericPostcode.Length != startDigits.Length)
            {
                return false;
            }

            if (!long.TryParse(numericPostcode, NumberStyles.None, CultureInfo.InvariantCulture, out var postcodeNum))
                return false;

            return postcodeNum >= startNum && postcodeNum <= endNum;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Matches exact postcode (normalized, case/space insensitive).
    /// </summary>
    private static bool MatchExact(string normalized, string pattern)
    {
        return string.Equals(normalized, Normalize(pattern), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses a UK outcode range pattern (e.g., "IV21-IV28" or "SW1A-SW1H") into prefix and inclusive ordinal bounds.
    /// </summary>
    private static bool TryParseOutcodeRange(string pattern, out string prefix, out int startOrdinal, out int endOrdinal)
    {
        prefix = string.Empty;
        startOrdinal = 0;
        endOrdinal = 0;

        var parts = pattern.Split('-', 2);
        if (parts.Length != 2)
            return false;

        var startOutcode = Normalize(parts[0]);
        var endOutcode = Normalize(parts[1]);

        if (!TryParseUkOutcode(startOutcode, out var startPrefix, out var startNum, out var startSub) ||
            !TryParseUkOutcode(endOutcode, out var endPrefix, out var endNum, out var endSub))
        {
            return false;
        }

        if (!string.Equals(startPrefix, endPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        startOrdinal = ToUkOutcodeOrdinal(startNum, startSub, isUpperBound: false);
        endOrdinal = ToUkOutcodeOrdinal(endNum, endSub, isUpperBound: true);

        if (startOrdinal > endOrdinal)
            return false;

        prefix = startPrefix;
        return true;
    }

    /// <summary>
    /// Converts a parsed UK outcode into a comparable ordinal index (27 slots per district: plain + A..Z).
    /// Numeric-only upper bounds include all sub-districts of that district (e.g. SW1-SW10 includes SW1A..SW10Z),
    /// while lettered bounds (e.g. SW1A-SW1H) bound sub-districts precisely.
    /// </summary>
    private static int ToUkOutcodeOrdinal(int districtNumber, char? subDistrict, bool isUpperBound)
    {
        var subOffset = subDistrict.HasValue
            ? (subDistrict.Value - 'A') + 1
            : (isUpperBound ? 26 : 0);
        return (districtNumber * 27) + subOffset;
    }

    /// <summary>
    /// Parses a numeric range pattern (e.g., "20010-21000") into inclusive non-negative integer bounds.
    /// </summary>
    private static bool TryParseNumericRange(
        string pattern,
        out long startNum,
        out long endNum,
        out string startDigits,
        out string endDigits)
    {
        startNum = 0;
        endNum = 0;
        startDigits = string.Empty;
        endDigits = string.Empty;

        var parts = pattern.Split('-', 2);
        if (parts.Length != 2)
            return false;

        startDigits = parts[0].Replace(" ", "").Trim();
        endDigits = parts[1].Replace(" ", "").Trim();

        if (string.IsNullOrEmpty(startDigits) || string.IsNullOrEmpty(endDigits))
            return false;

        if (!IsAllAsciiDigits(startDigits) || !IsAllAsciiDigits(endDigits))
            return false;

        if (!long.TryParse(startDigits, NumberStyles.None, CultureInfo.InvariantCulture, out startNum) ||
            !long.TryParse(endDigits, NumberStyles.None, CultureInfo.InvariantCulture, out endNum))
        {
            return false;
        }

        return startNum <= endNum;
    }

    /// <summary>
    /// Extracts the numeric postcode string appropriate for comparing against a numeric range of [minLen..maxLen] digits.
    /// Handles spaced codes ("111 22" -> "11122"), hyphenated codes ("00-001" -> "00001", "100-0001" -> "1000001"),
    /// and US ZIP+4 ("90210-1234" -> "90210" when matching a 5-digit range).
    /// </summary>
    private static string ExtractNumericPostcodeForRange(string trimmedUpperPostcode, int startLen, int endLen)
    {
        var noSpaces = trimmedUpperPostcode.Replace(" ", "");
        if (string.IsNullOrEmpty(noSpaces))
            return string.Empty;

        if (noSpaces.Contains('-'))
        {
            var combinedDigits = noSpaces.Replace("-", "");
            var minLen = Math.Min(startLen, endLen);
            var maxLen = Math.Max(startLen, endLen);

            if (IsAllAsciiDigits(combinedDigits) &&
                combinedDigits.Length >= minLen &&
                combinedDigits.Length <= maxLen)
            {
                return combinedDigits;
            }
        }

        return ExtractLeadingDigits(noSpaces);
    }

    private static bool IsAllAsciiDigits(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }

        return value.Length > 0;
    }

    /// <summary>
    /// Extracts the outcode from a UK postcode.
    /// UK postcodes: outcode (2-4 chars) + incode (3 chars: digit + 2 letters, e.g., "1AB").
    /// e.g., "IV21 1AB" -> "IV21", "SW1A 1AA" -> "SW1A".
    /// </summary>
    private static string ExtractUkOutcode(string normalized)
    {
        // Outcode-only input (2-4 chars, e.g., "E1", "IV21", "SW1A")
        if (normalized.Length <= 4)
            return normalized;

        // Full UK postcodes are 5-7 chars ending with a 3-char incode: [0-9][A-Z]{2}
        if (normalized.Length > 7)
            return string.Empty;

        if (!char.IsAsciiDigit(normalized[^3]) ||
            !char.IsAsciiLetter(normalized[^2]) ||
            !char.IsAsciiLetter(normalized[^1]))
        {
            return string.Empty;
        }

        return normalized[..^3];
    }

    /// <summary>
    /// Parses a UK outcode into prefix letters, numeric part, and optional sub-district letter.
    /// e.g., "IV21" -> ("IV", 21, null), "SW1A" -> ("SW", 1, 'A'), "EC1" -> ("EC", 1, null).
    /// </summary>
    private static bool TryParseUkOutcode(string outcode, out string prefix, out int number, out char? subDistrict)
    {
        prefix = string.Empty;
        number = 0;
        subDistrict = null;

        if (string.IsNullOrWhiteSpace(outcode))
        {
            return false;
        }

        // Find where letters end and numbers begin
        var prefixEnd = 0;
        for (var i = 0; i < outcode.Length; i++)
        {
            if (char.IsAsciiLetter(outcode[i]))
                prefixEnd = i + 1;
            else
                break;
        }

        // UK outcode area is 1-2 letters
        if (prefixEnd is < 1 or > 2)
        {
            return false;
        }

        var remainder = outcode[prefixEnd..];

        // Extract just the numeric portion (handles outcodes like "SW1A" where A is after the number)
        var numericPart = ExtractLeadingDigits(remainder);
        if (numericPart.Length is < 1 or > 2 ||
            !int.TryParse(numericPart, NumberStyles.None, CultureInfo.InvariantCulture, out number))
        {
            return false;
        }

        // Any suffix after digits may only be a single trailing ASCII letter (e.g. SW1A)
        var trailing = remainder[numericPart.Length..];
        if (trailing.Length > 1)
        {
            return false;
        }

        if (trailing.Length == 1)
        {
            if (!char.IsAsciiLetter(trailing[0]))
            {
                return false;
            }

            subDistrict = char.ToUpperInvariant(trailing[0]);
        }

        prefix = outcode[..prefixEnd].ToUpperInvariant();
        return true;
    }

    /// <summary>
    /// Extracts leading ASCII digits from a string.
    /// </summary>
    private static string ExtractLeadingDigits(string input)
    {
        var digits = new System.Text.StringBuilder();
        foreach (var c in input)
        {
            if (char.IsAsciiDigit(c))
                digits.Append(c);
            else
                break;
        }
        return digits.ToString();
    }
}
