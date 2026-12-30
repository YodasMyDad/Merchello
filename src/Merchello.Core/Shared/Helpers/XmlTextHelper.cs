using System.Text;

namespace Merchello.Core.Shared.Helpers;

internal static class XmlTextHelper
{
    /// <summary>
    /// The text without the characters that XML 1.0 cannot hold: most control characters and halves of surrogate pairs.
    /// </summary>
    public static string RemoveInvalidCharacters(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch))
            {
                // Preserve valid UTF-16 surrogate pairs (XML 1.0 supplementary chars U+10000..U+10FFFF)
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    sb.Append(ch);
                    sb.Append(value[i + 1]);
                    i++;
                }

                continue;
            }

            if (ch is '\t' or '\n' or '\r' or (>= '\u0020' and <= '\uD7FF') or (>= '\uE000' and <= '\uFFFD'))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }
}
