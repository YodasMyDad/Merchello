using System.Globalization;
using System.Text;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Finds and replaces one person's values in text, as whole values only. "jo@example.com" is not in
/// "maryjo@example.com", and a phone number is not in a longer number. Values are also found when the text is JSON, a URL
/// or HTML, where "@", "+" or a line break look different.
/// </summary>
internal static class PersonalDataText
{
    /// <summary>
    /// Characters that connect two words to one local part. After a word, "mary.jo" is always one person.
    /// </summary>
    private const string JoiningCharacters = "._+-'";

    /// <summary>
    /// These are allowed in a local part too, but almost everyone uses them to separate things.
    /// </summary>
    private const string SeparatingCharacters = "=?|{}`";

    private const string OtherLocalPartCharacters = "&%!#$*/^~";
    private const int MaxLocalPartLength = 64;
    private const int MaxDomainLength = 255;

    // None of these is a top-level domain.
    private static readonly HashSet<string> FileExtensions =
        new(["csv", "tsv", "txt", "xls", "xlsx", "json", "xml", "pdf", "doc", "docx", "eml"], StringComparer.OrdinalIgnoreCase);

    private const int MinPhoneDigits = 7;
    private const int MinDifferentPhoneDigits = 3;
    private const int MinStreetLength = 6;
    private const int MinNameLengthWithEnding = 4;

    public static bool ContainsEmail(string? text, IReadOnlyCollection<string> emails) =>
        FindEmail(text, emails) != PersonalDataMatch.None;

    /// <summary>
    /// Whether the letters of one of the addresses are in the text at all, also as part of a longer address or word:
    /// "Refund-jo@example.com". For text that belongs to this person, to tell staff what <see cref="ReplaceEmail"/> left.
    /// </summary>
    public static bool ContainsEmailInsideText(string? text, IReadOnlyCollection<string> emails) =>
        MayHoldEmail(text) &&
        GetReadings(text!)
            .Select(reading => Decode(text!, reading).Text)
            .Any(decoded => emails.Any(email => email.Length > 0 && decoded.Contains(email, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The best match of one of the addresses.
    /// </summary>
    public static PersonalDataMatch FindEmail(string? text, IReadOnlyCollection<string> emails)
    {
        var best = PersonalDataMatch.None;
        if (!MayHoldEmail(text))
        {
            return best;
        }

        foreach (var reading in GetReadings(text!))
        {
            var decoded = Decode(text!, reading).Text;
            foreach (var match in emails
                         .Where(reading.CanHold)
                         .SelectMany(email => FindWhole(decoded, email, ClassifyEmail))
                         .Select(m => m.Match))
            {
                if (match == PersonalDataMatch.Certain && reading.IsLikely)
                {
                    return match;
                }

                best = PersonalDataMatch.Possible;
            }
        }

        return best;
    }

    /// <summary>
    /// Replaces the address where it is certain, and leaves every other form alone.
    /// </summary>
    public static string ReplaceEmail(string text, string email, string replacement) =>
        ReplaceWhole(text, email, replacement, GetReadings(text).Where(r => r.IsLikely), ClassifyEmail);

    public static string ReplaceValue(string text, string value, string replacement) =>
        ReplaceWhole(text, value, replacement, GetReadings(text).Where(r => r.IsPercentDecoded), ClassifyValue);

    /// <summary>
    /// Replaces a name where it is a word of its own: "Ali" is not in "Alipay" or "Natalie". A full name may have an ending,
    /// as some languages give it. Where words are written without spaces, every place counts.
    /// </summary>
    public static string ReplaceName(string text, string name, string replacement)
    {
        if (!text.AsSpan().ContainsAny("\\%&") && !text.Contains(name, StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        var mayHaveEnding = name.Length - name.LastIndexOf(' ') > MinNameLengthWithEnding && name.Contains(' ');
        return ReplaceWhole(
            text,
            name,
            replacement,
            GetReadings(text).Where(r => r.IsPercentDecoded),
            (decoded, start, end) => IsInsideWord(decoded, start) || (!mayHaveEnding && IsInsideWord(decoded, end))
                ? PersonalDataMatch.None
                : PersonalDataMatch.Certain);
    }

    /// <summary>
    /// Every email address in the text, in lower case, also those that are only possible.
    /// </summary>
    public static IEnumerable<string> FindEmails(string? text) => FindEmailMatches(text).Select(m => m.Email);

    /// <summary>
    /// The same, with how sure each one is. Finds exactly what <see cref="FindEmail"/> finds, for a caller that does not
    /// know the address.
    /// </summary>
    public static IEnumerable<(string Email, PersonalDataMatch Match)> FindEmailMatches(string? text)
    {
        if (!MayHoldEmail(text))
        {
            yield break;
        }

        foreach (var reading in GetReadings(text!))
        {
            var decoded = Decode(text!, reading).Text;
            for (var at = decoded.IndexOf('@'); at >= 0; at = decoded.IndexOf('@', at + 1))
            {
                var domainEnds = FindDomainEnds(decoded, at);
                if (domainEnds.Count == 0)
                {
                    continue;
                }

                for (var start = at - 1; start >= 0 && at - start <= MaxLocalPartLength && IsLocalPartCharacter(decoded[start]); start--)
                {
                    var startMatch = ClassifyStart(decoded, start);
                    if (startMatch == PersonalDataMatch.None)
                    {
                        continue;
                    }

                    foreach (var (end, endMatch) in domainEnds)
                    {
                        var email = decoded[start..end].ToLowerInvariant();
                        if (reading.CanHold(email))
                        {
                            yield return (email, reading.IsLikely ? Min(startMatch, endMatch) : PersonalDataMatch.Possible);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Whether a phone number can identify someone. "0000000" and "1234567" only fill in a form.
    /// </summary>
    public static bool IsDistinctivePhone(string? phone)
    {
        var digits = (phone ?? string.Empty).Where(char.IsAsciiDigit).ToArray();
        return digits.Length >= MinPhoneDigits &&
               digits.Distinct().Count() >= MinDifferentPhoneDigits &&
               !Enumerable.Range(1, digits.Length - 1).All(i => (digits[i] - digits[i - 1] + 10) % 10 == 1) &&
               !Enumerable.Range(1, digits.Length - 1).All(i => (digits[i - 1] - digits[i] + 10) % 10 == 1);
    }

    /// <summary>
    /// Whether the first line of an address can identify someone.
    /// </summary>
    public static bool IsDistinctiveStreet(string? street) =>
        street?.Trim() is { Length: >= MinStreetLength } value &&
        value.Any(char.IsLetter) &&
        value.Where(char.IsLetterOrDigit).Distinct().Count() >= 4;

    // Most lines of a file have none of these, and decoding costs time.
    private static bool MayHoldEmail(string? text) => text?.AsSpan().ContainsAny("@%\\&") == true;

    private static List<(int End, PersonalDataMatch Match)> FindDomainEnds(string text, int at)
    {
        List<(int, PersonalDataMatch)> ends = [];
        for (var end = at + 1; end < text.Length && end - at <= MaxDomainLength && IsDomainCharacter(text[end]); end++)
        {
            if (IsWordCharacter(text[end]) && ClassifyEnd(text, end + 1) is var match and not PersonalDataMatch.None)
            {
                ends.Add((end + 1, match));
            }
        }

        return ends;
    }

    private static string ReplaceWhole(
        string text,
        string value,
        string replacement,
        IEnumerable<Reading> readings,
        Func<string, int, int, PersonalDataMatch> classify)
    {
        foreach (var reading in readings.ToList())
        {
            var decoded = Decode(text, reading);
            var matches = FindWhole(decoded.Text, value, classify).Where(m => m.Match == PersonalDataMatch.Certain).ToList();
            if (matches.Count == 0)
            {
                continue;
            }

            var result = new StringBuilder();
            var position = 0;
            foreach (var (index, _) in matches)
            {
                result.Append(text, position, decoded.Starts[index] - position).Append(replacement);
                position = decoded.Starts[index + value.Length];
            }

            text = result.Append(text, position, text.Length - position).ToString();
        }

        return text;
    }

    private static IEnumerable<(int Index, PersonalDataMatch Match)> FindWhole(
        string text,
        string value,
        Func<string, int, int, PersonalDataMatch> classify)
    {
        if (value.Length == 0)
        {
            yield break;
        }

        var index = text.IndexOf(value, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var match = classify(text, index, index + value.Length);
            if (match != PersonalDataMatch.None)
            {
                yield return (index, match);
            }

            var next = match == PersonalDataMatch.None ? index + 1 : index + value.Length;
            index = next < text.Length ? text.IndexOf(value, next, StringComparison.OrdinalIgnoreCase) : -1;
        }
    }

    /// <summary>
    /// The one definition of where an address starts and ends.
    /// </summary>
    private static PersonalDataMatch ClassifyEmail(string text, int start, int end) =>
        Min(ClassifyStart(text, start), ClassifyEnd(text, end));

    private static PersonalDataMatch Min(PersonalDataMatch first, PersonalDataMatch second) => first < second ? first : second;

    private static PersonalDataMatch ClassifyStart(string text, int start)
    {
        if (start == 0 || !IsLocalPartCharacter(text[start - 1]))
        {
            return PersonalDataMatch.Certain;
        }

        if (IsWordCharacter(text[start - 1]))
        {
            return PersonalDataMatch.None;
        }

        // Everything before the address that could belong to its local part, and the last word in that.
        var runStart = start - 1;
        while (runStart > 0 && IsLocalPartCharacter(text[runStart - 1]))
        {
            runStart--;
        }

        var wordEnd = start - 1;
        while (wordEnd > runStart && !IsWordCharacter(text[wordEnd - 1]))
        {
            wordEnd--;
        }

        var left = text[start - 1];
        var isAfterWord = wordEnd > runStart;
        var isAfterSeparator = text.AsSpan(wordEnd, start - wordEnd).ContainsAny(SeparatingCharacters);
        if (!isAfterWord || isAfterSeparator)
        {
            // A name rarely starts with one of these, but it can.
            return left is '_' or '-' or '+' ? PersonalDataMatch.Possible : PersonalDataMatch.Certain;
        }

        if (runStart > 1 && text[runStart - 1] == '@' && IsWordCharacter(text[runStart - 2]))
        {
            return PersonalDataMatch.Certain; // "ann@example.com/jo@example.com"
        }

        if (JoiningCharacters.Contains(left))
        {
            return PersonalDataMatch.None;
        }

        // "a/jo@example.com" can be an address, "https://shop.example/jo@example.com" cannot.
        return left == '/' && text.AsSpan(runStart, wordEnd - runStart).Contains('/')
            ? PersonalDataMatch.Certain
            : PersonalDataMatch.Possible;
    }

    private static PersonalDataMatch ClassifyEnd(string text, int end)
    {
        if (end == text.Length || !IsDomainCharacter(text[end]))
        {
            return PersonalDataMatch.Certain;
        }

        if (IsWordCharacter(text[end]))
        {
            return PersonalDataMatch.None;
        }

        var next = end;
        while (next < text.Length && text[next] is '.' or '-')
        {
            next++;
        }

        var joining = text.AsSpan(end, next - end);
        if (next == text.Length || !IsWordCharacter(text[next]) || (joining.Length > 1 && joining.Contains('.')))
        {
            return PersonalDataMatch.Certain; // The end of a sentence, or "..."
        }

        if (text[end] == '.')
        {
            return StartsFileExtension(text, end)
                ? PersonalDataMatch.Certain
                : ClassifySentence(text, end);
        }

        // "example.com-shop.org" is a domain. "example.com-old" is not, but it is too close to one to be sure.
        for (var dot = next; dot < text.Length && IsDomainCharacter(text[dot]); dot++)
        {
            if (text[dot] == '.' && dot + 1 < text.Length && IsWordCharacter(text[dot + 1]) && !StartsFileExtension(text, dot))
            {
                return PersonalDataMatch.None;
            }
        }

        return PersonalDataMatch.Possible;
    }

    /// <summary>
    /// People forget the space: "jo@example.com.Thanks". But "jo@example.com.Au" can be a longer domain.
    /// </summary>
    private static PersonalDataMatch ClassifySentence(string text, int dot)
    {
        var word = text[(dot + 1)..FindWordEnd(text, dot + 1)];
        if (!char.IsUpper(word[0]) || (char.IsUpper(text[dot - 1]) && !word.Any(char.IsLower)))
        {
            return PersonalDataMatch.None;
        }

        return word.Length == 2 ? PersonalDataMatch.Possible : PersonalDataMatch.Certain;
    }

    private static PersonalDataMatch ClassifyValue(string text, int start, int end)
    {
        const string joining = "-_.";
        var before = start - 1;
        while (before >= 0 && joining.Contains(text[before]))
        {
            before--;
        }

        while (end < text.Length && joining.Contains(text[end]) && !StartsNewSentence(text, end))
        {
            end++;
        }

        return (before >= 0 && IsWordCharacter(text[before])) || (end < text.Length && IsWordCharacter(text[end]))
            ? PersonalDataMatch.None
            : PersonalDataMatch.Certain;
    }

    /// <summary>
    /// Whether a word goes on here, so that a name that starts or ends here is only a part of it.
    /// </summary>
    private static bool IsInsideWord(string text, int position) =>
        position > 0 && position < text.Length &&
        IsWordCharacter(text[position - 1]) && IsWordCharacter(text[position]) &&
        !IsWrittenWithoutSpaces(text[position - 1]) && !IsWrittenWithoutSpaces(text[position]);

    // Thai, Lao, Burmese, Khmer, Chinese and Japanese. Korean adds endings to names.
    private static bool IsWrittenWithoutSpaces(char c) =>
        c is (>= '\u0E00' and <= '\u0EFF') or (>= '\u1000' and <= '\u109F') or (>= '\u1780' and <= '\u17FF') or
            (>= '\u2E80' and <= '\uDFFF') or (>= '\uF900' and <= '\uFAFF');

    private static bool StartsNewSentence(string text, int dot) =>
        text[dot] == '.' && dot > 0 && dot + 1 < text.Length && !char.IsUpper(text[dot - 1]) && char.IsUpper(text[dot + 1]);

    /// <summary>
    /// "jo@example.com.csv" is a file, not an address.
    /// </summary>
    private static bool StartsFileExtension(string text, int dot) =>
        FileExtensions.Contains(text[(dot + 1)..FindWordEnd(text, dot + 1)]);

    private static int FindWordEnd(string text, int start)
    {
        while (start < text.Length && IsWordCharacter(text[start]))
        {
            start++;
        }

        return start;
    }

    private static bool IsLocalPartCharacter(char c) =>
        IsWordCharacter(c) || JoiningCharacters.Contains(c) || SeparatingCharacters.Contains(c) || OtherLocalPartCharacters.Contains(c);

    private static bool IsDomainCharacter(char c) => IsWordCharacter(c) || c is '.' or '-';

    private static bool IsWordCharacter(char c) =>
        char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.Surrogate;

    /// <summary>
    /// The text without escapes, and where each character starts in the original. The last entry is the end of the text.
    /// </summary>
    private readonly record struct Decoded(string Text, int[] Starts);

    /// <summary>
    /// One way to undo the escapes in a text. What only an unlikely reading finds is never certain.
    /// </summary>
    private readonly record struct Reading(bool IsEscapedText, bool IsPercentDecoded, bool IsLikely)
    {
        // "%" can be part of an address. Otherwise an escape that is left in place only hides what follows it.
        public bool CanHold(string email) => IsPercentDecoded || email.Contains('%');
    }

    /// <summary>
    /// "\n" is a line break in JSON, and part of a name in "SHOP\nick@example.com".
    /// </summary>
    private static IEnumerable<Reading> GetReadings(string text)
    {
        var isJson = text.Contains("\":", StringComparison.Ordinal) || text.AsSpan().TrimStart().StartsWith("[");
        yield return new Reading(isJson, IsPercentDecoded: true, IsLikely: true);
        if (text.Contains('\\'))
        {
            yield return new Reading(!isJson, IsPercentDecoded: true, IsLikely: false);
        }

        if (text.Contains('%'))
        {
            yield return new Reading(isJson, IsPercentDecoded: false, IsLikely: false);
        }
    }

    private static Decoded Decode(string text, Reading reading)
    {
        var result = new StringBuilder(text.Length);
        var starts = new List<int>(text.Length + 1);
        for (var i = 0; i < text.Length;)
        {
            var (character, length) = text[i] switch
            {
                '\\' => ReadBackslashes(text, i, reading.IsEscapedText),
                '%' when reading.IsPercentDecoded => ReadPercent(text, i),
                '&' => ReadEntity(text, i),
                _ => (text[i], 1)
            };
            starts.Add(i);
            result.Append(character);
            i += length;
        }

        starts.Add(text.Length);
        return new Decoded(result.ToString(), [.. starts]);
    }

    // JSON inside JSON has more than one backslash.
    private static (char Character, int Length) ReadBackslashes(string text, int start, bool isEscapedText)
    {
        var end = start;
        while (end < text.Length && text[end] == '\\')
        {
            end++;
        }

        if (end < text.Length)
        {
            if (text[end] == 'u' && TryReadHex(text, end + 1, 4, out var code))
            {
                return ((char)code, end + 5 - start);
            }

            if (text[end] is '"' or '/' or '\'')
            {
                return (text[end], end + 1 - start);
            }

            if (isEscapedText && text[end] is ('n' or 'r' or 't' or 'b' or 'f'))
            {
                return (' ', end + 1 - start);
            }
        }

        return ('\\', end - start);
    }

    private static (char Character, int Length) ReadPercent(string text, int start)
    {
        // A URL inside a URL: "%2540" is "%40" is "@".
        var digits = start + 1;
        while (digits + 3 < text.Length && text[digits] == '2' && text[digits + 1] == '5' && TryReadHex(text, digits + 2, 2, out _))
        {
            digits += 2;
        }

        if (!TryReadHex(text, digits, 2, out var code))
        {
            return ('%', 1);
        }

        // A byte of a letter such as "é". Which one does not matter: it is not the end of a value.
        return (code < 0x80 ? (char)code : 'é', digits + 2 - start);
    }

    private static (char Character, int Length) ReadEntity(string text, int start)
    {
        var end = text.IndexOf(';', start, Math.Min(10, text.Length - start));
        if (end < 0)
        {
            return ('&', 1);
        }

        var name = text[(start + 1)..end];
        char? character = name switch
        {
            "amp" => '&',
            "quot" => '"',
            "apos" => '\'',
            "lt" => '<',
            "gt" => '>',
            "nbsp" => ' ',
            _ when name.StartsWith("#x", StringComparison.OrdinalIgnoreCase) &&
                   ushort.TryParse(name.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) => (char)hex,
            _ when name.StartsWith('#') &&
                   ushort.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) => (char)number,
            _ => null
        };
        return character is { } decoded ? (decoded, end + 1 - start) : ('&', 1);
    }

    private static bool TryReadHex(string text, int start, int length, out int value)
    {
        value = 0;
        return start + length <= text.Length &&
               int.TryParse(text.AsSpan(start, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }
}
