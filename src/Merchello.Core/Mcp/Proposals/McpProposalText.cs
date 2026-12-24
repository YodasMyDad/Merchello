using System.Text;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Puts text that did not come from Merchello into a sentence of Merchello. An assistant can put anything in a name,
/// also line breaks and a sentence that looks like one of ours, so such text is always shown as a short quote.
/// </summary>
internal static class McpProposalText
{
    public const int MaxQuoteLength = 80;

    /// <summary>
    /// For the name of a field that Merchello does not know. Real names are short, and a sentence has to be cut off.
    /// </summary>
    public const int MaxNameLength = 32;

    /// <summary>Longest text of one error of a service. Such an error can repeat a proposed value.</summary>
    public const int MaxMessageLength = 1000;

    private const char Cut = '…';

    // Every sign that looks like one of the two quotation marks (Unicode confusables), the marks themselves included
    private const string SingleQuotes =
        "'`´\u02B9\u02BB\u02BC\u02BD\u02BE\u02BF\u02C8\u02CA\u02CB\u02F4\u0374\u0384\u055A\u055D\u05F3\u07F4\u07F5\u1FBD\u1FBF\u1FEF\u1FFD\u1FFE" +
        "\u2018\u201A\u201B\u2032\u2035\u2039\u203A\u275B\u275C\uA78B\uA78C\uFF07\uFF40";

    private const string DoubleQuotes =
        "\"\u02BA\u02DD\u02EE\u02F6\u05F4\u201C\u201E\u201F\u2033\u2034\u2036\u2037\u2057\u275D\u275E\u301D\u301E\u301F\u3003\uFF02";

    /// <summary>
    /// The text in quotation marks, on one line, shortened, without characters that nobody can see. Quotation marks in
    /// the text itself, and signs that look like them, are replaced, so it cannot end the quote.
    /// </summary>
    public static string Quote(string? text, int maxLength = MaxQuoteLength) =>
        $"'{string.Concat(OneLine(text, maxLength).Select(ReplaceQuote))}'";

    private static char ReplaceQuote(char character) =>
        SingleQuotes.Contains(character) ? '’' : DoubleQuotes.Contains(character) ? '”' : character;

    /// <summary>
    /// The first quotes, and how many more there are.
    /// </summary>
    public static string QuoteAll(IEnumerable<string?> texts, int maxCount, int maxLength = MaxQuoteLength)
    {
        var all = texts.ToList();
        var quotes = string.Join(", ", all.Take(maxCount).Select(t => Quote(t, maxLength)));
        return all.Count > maxCount ? $"{quotes} and {all.Count - maxCount} more" : quotes;
    }

    /// <summary>
    /// The text on one line, without characters that nobody can see, and shortened to <paramref name="maxLength"/>.
    /// </summary>
    public static string OneLine(string? text, int maxLength)
    {
        var line = new StringBuilder();
        var characters = (text ?? string.Empty).EnumerateRunes().ToList();
        for (var i = 0; i < characters.Count; i++)
        {
            var rune = characters[i];
            var isSpace = Rune.IsWhiteSpace(rune) || rune.Value < ' ';
            if (!isSpace && McpProposalValueInspector.IsInvisible(characters, i))
            {
                continue;
            }

            if (isSpace && (line.Length == 0 || line[^1] == ' '))
            {
                continue;
            }

            var part = isSpace ? " " : rune.ToString();
            if (line.Length + part.Length > maxLength)
            {
                return CutOff(line, maxLength);
            }

            line.Append(part);
        }

        return line.ToString().TrimEnd();
    }

    /// <summary>
    /// A country and region for a sentence. Codes stay as they are; any other text is quoted.
    /// </summary>
    public static string Destination(string? countryCode, string? regionCode)
    {
        const int longestCode = 13;
        var destination = string.IsNullOrWhiteSpace(regionCode) ? countryCode ?? string.Empty : $"{countryCode}-{regionCode}";
        return destination.Length <= longestCode && destination.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '*')
            ? destination
            : Quote(destination, 30);
    }

    private static string CutOff(StringBuilder line, int maxLength)
    {
        while (line.Length > maxLength - 1)
        {
            line.Length -= char.IsLowSurrogate(line[^1]) ? 2 : 1;
        }

        // A joining sign at the end has nothing left to join
        return $"{line.ToString().TrimEnd(' ', '\u200C', '\u200D')}{Cut}";
    }
}
