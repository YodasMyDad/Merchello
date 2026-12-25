using System.Text.RegularExpressions;

namespace Merchello.Tests.Checkout.Contract;

/// <summary>
/// Reads the interfaces and API calls that the contract test compares out of the checkout client's TypeScript.
/// It understands the plain style those files are written in, not all of TypeScript.
/// </summary>
internal sealed partial class TypeScriptSource
{
    private readonly Dictionary<string, TypeScriptInterface> _interfaces = [];

    public TypeScriptSource(params IEnumerable<string> sources)
    {
        foreach (var source in sources.Select(x => Comment().Replace(x, string.Empty)))
        {
            foreach (Match match in InterfaceStart().Matches(source))
            {
                var body = ReadBlock(source, match.Index + match.Length - 1);
                var bases = match.Groups["bases"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                _interfaces[match.Groups["name"].Value] = new TypeScriptInterface(match.Groups["name"].Value, bases, ReadProperties(body));
            }

            Calls.AddRange(ReadCalls(source));
        }
    }

    public List<TypeScriptApiCall> Calls { get; } = [];

    public TypeScriptInterface? FindInterface(string name) => _interfaces.GetValueOrDefault(name);

    /// <summary>Reads <c>a: string; b?: { c: number };</c>.</summary>
    public static List<TypeScriptProperty> ReadProperties(string body) =>
        [.. SplitTopLevel(body, ";\n").Select(x => Property().Match(x)).Where(x => x.Success)
            .Select(x => new TypeScriptProperty(x.Groups["name"].Value, x.Groups["optional"].Success, x.Groups["type"].Value.Trim()))];

    /// <summary>Splits on a separator that is not inside brackets.</summary>
    public static IEnumerable<string> SplitTopLevel(string text, string separators)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var isArrow = text[i] == '>' && i > 0 && text[i - 1] == '=';
            depth += text[i] switch { '{' or '<' or '(' or '[' => 1, '}' or '>' or ')' or ']' when !isArrow => -1, _ => 0 };
            if (depth == 0 && separators.Contains(text[i]))
            {
                yield return text[start..i].Trim();
                start = i + 1;
            }
        }

        yield return text[start..].Trim();
    }

    private static IEnumerable<TypeScriptApiCall> ReadCalls(string source)
    {
        var methods = Method().Matches(source);
        for (var i = 0; i < methods.Count; i++)
        {
            var text = source[methods[i].Index..(i + 1 < methods.Count ? methods[i + 1].Index : source.Length)];
            var url = Url().Match(text);
            if (!url.Success)
            {
                continue;
            }

            var path = (url.Groups["base"].Value == "CHECKOUT" ? "api/merchello/checkout" : "api/merchello/storefront") + url.Groups["path"].Value;
            // Everything after the path is a query string, whether written out or added by an expression.
            path = path.Split('?')[0].Split("${qs")[0];
            var body = Body().Match(text) is { Success: true } match ? match.Groups["body"].Value : null;
            yield return new TypeScriptApiCall(
                methods[i].Groups["name"].Value,
                Verb().Match(text) is { Success: true } verb ? verb.Groups["verb"].Value : "GET",
                Expression().Replace(path, "{}"),
                ReadBodyType(text, body),
                Response().Match(text) is { Success: true } response ? response.Groups["fetch"].Value + response.Groups["cast"].Value : null);
        }
    }

    private static string? ReadBodyType(string method, string? body)
    {
        if (body == null)
        {
            return null;
        }

        if (body.StartsWith("payload", StringComparison.Ordinal))
        {
            var parameters = ReadBlock(method, method.IndexOf('('));
            var payload = SplitTopLevel(parameters, ",").Select(x => Property().Match(x)).Single(x => x.Groups["name"].Value == "payload");
            return payload.Groups["type"].Value.Trim();
        }

        // An object literal: only its keys are known here. TypeScript has already checked the values.
        var literal = ReadBlock(body, body.IndexOf('{'));
        return "{" + string.Concat(SplitTopLevel(literal, ",").Where(x => x.Length > 0).Select(x => $"{x.Split(':')[0].Trim()}: unknown;")) + "}";
    }

    /// <summary>Returns the text between the bracket at <paramref name="open"/> and the one that closes it.</summary>
    private static string ReadBlock(string text, int open)
    {
        var (opening, closing) = text[open] == '(' ? ('(', ')') : ('{', '}');
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            depth += text[i] == opening ? 1 : text[i] == closing ? -1 : 0;
            if (depth == 0)
            {
                return text[(open + 1)..i];
            }
        }

        throw new FormatException($"No closing bracket for: {text[open..Math.Min(text.Length, open + 80)]}");
    }

    [GeneratedRegex(@"/\*.*?\*/|(?<=\n)[ \t]*//[^\n]*", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(@"export interface (?<name>\w+)(?: extends (?<bases>[^{]+))? \{")]
    private static partial Regex InterfaceStart();

    [GeneratedRegex(@"^(?<name>\w+)(?<optional>\?)?:(?<type>.+)$", RegexOptions.Singleline)]
    private static partial Regex Property();

    [GeneratedRegex(@"public async (?<name>\w+)\(")]
    private static partial Regex Method();

    [GeneratedRegex(@"`\$\{(?<base>CHECKOUT|STOREFRONT)_BASE_URL\}(?<path>[^`]*)")]
    private static partial Regex Url();

    [GeneratedRegex(@"\$\{[^}]*\}")]
    private static partial Regex Expression();

    [GeneratedRegex(@"method: ""(?<verb>\w+)""")]
    private static partial Regex Verb();

    [GeneratedRegex(@"JSON\.stringify\((?<body>.*?)\),\n", RegexOptions.Singleline)]
    private static partial Regex Body();

    [GeneratedRegex(@"fetchJson<(?<fetch>[^(]+)>\(|data as (?<cast>\w+\[\])")]
    private static partial Regex Response();
}
