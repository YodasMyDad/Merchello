using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Finds the things in a proposed value that a reviewer can easily miss.
/// </summary>
internal static partial class McpProposalValueInspector
{
    /// <summary>Values longer than this get a <see cref="McpProposalAlert.LongValue"/> alert.</summary>
    public const int LongValueLength = 500;

    /// <summary>
    /// Values with more lines than this get a <see cref="McpProposalAlert.ManyLines"/> alert. The review screen shortens
    /// a value at the same two limits (<c>long-text.ts</c>).
    /// </summary>
    public const int ManyLinesCount = 12;

    public static List<McpProposalAlert> Inspect(string? oldValue, string? newValue)
    {
        var alerts = new List<McpProposalAlert>();
        if (string.IsNullOrEmpty(newValue))
        {
            return alerts;
        }

        var characters = newValue.EnumerateRunes().ToList();
        var invisible = characters
            .Where((_, i) => IsInvisible(characters, i))
            .Select(r => $"U+{r.Value:X4}")
            .Distinct()
            .ToList();
        if (invisible.Count > 0)
        {
            alerts.Add(new McpProposalAlert
            {
                Code = McpProposalAlert.InvisibleCharacters,
                Detail = string.Join(", ", invisible)
            });
        }

        var lookalikes = newValue
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Trim(',', ';', '<', '>', '(', ')', '"', '\''))
            .Distinct(StringComparer.Ordinal)
            .Where(IsLookalike)
            .Select(DescribeLookalike)
            .ToList();
        if (lookalikes.Count > 0)
        {
            alerts.Add(new McpProposalAlert
            {
                Code = McpProposalAlert.LookalikeCharacters,
                Detail = string.Join(", ", lookalikes)
            });
        }

        var oldAddresses = FindEmailAddresses(oldValue);
        var added = FindEmailAddresses(newValue)
            .Where(address => !oldAddresses.Contains(address))
            .ToList();
        if (added.Count > 0)
        {
            alerts.Add(new McpProposalAlert
            {
                Code = McpProposalAlert.NewEmailAddress,
                Detail = string.Join(", ", added)
            });
        }

        if (newValue.Length > LongValueLength)
        {
            alerts.Add(new McpProposalAlert
            {
                Code = McpProposalAlert.LongValue,
                Detail = newValue.Length.ToString(CultureInfo.InvariantCulture)
            });
        }

        var lines = CountLines(newValue);
        if (lines > ManyLinesCount)
        {
            alerts.Add(new McpProposalAlert
            {
                Code = McpProposalAlert.ManyLines,
                Detail = lines.ToString(CultureInfo.InvariantCulture)
            });
        }

        return alerts;
    }

    private static int CountLines(string value) => value.ReplaceLineEndings("\n").Count(c => c == '\n') + 1;

    /// <summary>
    /// Whether the character takes no space on screen, looks like a normal space, or changes the reading order.
    /// Normal spaces, tabs and line breaks are not included.
    /// </summary>
    public static bool IsInvisible(Rune rune)
    {
        if (rune.Value is ' ' or '\t' or '\n' or '\r')
        {
            return false;
        }

        // Fillers and joiners that Unicode does not classify as format characters.
        if (rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x2800 or 0x3164 or 0xFFA0 or 0xFFFD
            or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF))
        {
            return true;
        }

        return Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.SpaceSeparator
            or UnicodeCategory.PrivateUse
            or UnicodeCategory.OtherNotAssigned;
    }

    /// <summary>
    /// Whether nobody can see the character where it stands. A sign that joins emoji, or that Persian and Indic spelling
    /// needs between two letters, changes what is on screen there, so it is not hidden. Anywhere else it is.
    /// Keep in step with <c>visible-text.ts</c>.
    /// </summary>
    public static bool IsInvisible(IReadOnlyList<Rune> text, int index) => IsInvisible(text[index]) && !JoinsNeighbours(text, index);

    private static bool JoinsNeighbours(IReadOnlyList<Rune> text, int index)
    {
        if (index == 0)
        {
            return false;
        }

        var previous = text[index - 1];
        Rune? next = index + 1 < text.Count ? text[index + 1] : null;
        switch (text[index].Value)
        {
            case VariationText or VariationEmoji:
                return IsSymbol(previous) || (next?.Value == Keycap && previous.Value is (>= '0' and <= '9') or '#' or '*');
            case Joiner when next is { } symbol && IsSymbol(symbol):
                return IsSymbol(previous) || previous.Value is VariationEmoji or (>= 0x1F3FB and <= 0x1F3FF);
            case Joiner or NonJoiner:
                return next is { } letter && GetJoiningScript(previous) is > 0 and var script && script == GetJoiningScript(letter);
            default:
                return false;
        }
    }

    private const int NonJoiner = 0x200C;
    private const int Joiner = 0x200D;
    private const int VariationText = 0xFE0E;
    private const int VariationEmoji = 0xFE0F;
    private const int Keycap = 0x20E3;

    private static bool IsSymbol(Rune rune) =>
        !IsInvisible(rune) &&
        (rune.Value is 0x203C or 0x2049 ||
         (rune.Value >= 0x2100 && Rune.GetUnicodeCategory(rune) is UnicodeCategory.OtherSymbol or UnicodeCategory.MathSymbol) ||
         rune.Value is 0xA9 or 0xAE);

    /// <summary>The script when its letters change shape next to a joining sign, or 0.</summary>
    private static int GetJoiningScript(Rune rune)
    {
        var isLetter = Rune.IsLetter(rune) ||
            Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
        return !isLetter || IsInvisible(rune) ? 0 : rune.Value switch
        {
            (>= 0x0600 and <= 0x08FF) or (>= 0xFB50 and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFE) => 1,
            >= 0x0900 and <= 0x0DFF => 2,
            >= 0x1000 and <= 0x109F => 3,
            >= 0x1780 and <= 0x17FF => 4,
            _ => 0
        };
    }

    /// <summary>
    /// The word with its false letters and their codes. On screen the word looks the same as the real one.
    /// </summary>
    private static string DescribeLookalike(string word)
    {
        var letters = word.EnumerateRunes()
            .Where(r => !IsInvisible(r) && (IsAddress(word) ? r.Value > 0x7F : IsOtherScript(r.Value)))
            .Distinct()
            .Select(r => $"{r} U+{r.Value:X4}")
            .ToList();
        return letters.Count == 0 ? word : $"{word} ({string.Join(", ", letters)})";
    }

    private static bool IsLookalike(string word)
    {
        if (IsAddress(word) && word.Any(c => c > 0x7F))
        {
            return true;
        }

        if (word.Contains("xn--", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var hasLatin = false;
        var hasOther = false;
        foreach (var rune in word.EnumerateRunes().Where(Rune.IsLetter))
        {
            var value = rune.Value;
            hasLatin |= value <= 0x024F || value is >= 0x1E00 and <= 0x1EFF;
            hasOther |= IsOtherScript(value);
        }

        return hasLatin && hasOther;
    }

    private static bool IsAddress(string word) =>
        word.Contains('@') || word.Contains("://", StringComparison.Ordinal) ||
        word.StartsWith("www.", StringComparison.OrdinalIgnoreCase);

    // Scripts with letters that look like Latin letters
    private static bool IsOtherScript(int value) =>
        value is (>= 0x0370 and <= 0x058F)   // Greek, Cyrillic, Armenian
            or (>= 0x13A0 and <= 0x13FF)     // Cherokee
            or (>= 0x1F00 and <= 0x1FFF)     // Greek extended
            or (>= 0xFF21 and <= 0xFF5A)     // Full-width Latin
            or (>= 0x1D400 and <= 0x1D7FF);  // Mathematical letters

    private static HashSet<string> FindEmailAddresses(string? value) =>
        string.IsNullOrEmpty(value)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : EmailAddressRegex().Matches(value).Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"[^\s@<>()\[\],;:""']+@[^\s@<>()\[\],;:""']+", RegexOptions.CultureInvariant)]
    private static partial Regex EmailAddressRegex();
}
