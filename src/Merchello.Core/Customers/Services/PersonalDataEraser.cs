using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Merchello.Core.Customers.Services;

/// <summary>
/// Removes one person's values from stored text. In JSON only values change, also in JSON inside JSON, so whoever reads it
/// still can. IDs, aliases, statuses, dates and numbers stay as they are, although a part of one can look like a name. A phone number is
/// removed there too, but only when it is the whole value.
/// </summary>
internal sealed partial class PersonalDataEraser
{
    /// <summary>A shorter name is found in too many other places.</summary>
    private const int MinValueLength = 3;

    /// <summary>Without zeros in front. A shorter number can be an amount or a count.</summary>
    private const int MinPhoneDigits = 6;

    private static readonly HashSet<string> TechnicalWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "ids", "guid", "guids", "uuid", "key", "keys", "alias", "aliases", "status", "statuses", "state", "states", "type", "types",
        "kind", "code", "codes", "currency", "token", "tokens", "hash", "sku", "skus", "session", "sessions", "utc"
    };

    /// <summary>Staff and customers type these as well, and then there is seldom a digit in them.</summary>
    private static readonly HashSet<string> ReferenceWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "reference", "references", "ref", "refs", "number", "numbers"
    };

    // Other letters than A to Z stay readable, and the text does not get too long for its column
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly List<PersonalValue> _values;
    private readonly HashSet<string> _phoneDigits;
    private readonly string _placeholder;

    /// <param name="emails">The addresses of the person.</param>
    /// <param name="fullName">The name, or empty.</param>
    /// <param name="otherValues">Other names, phone numbers and streets.</param>
    /// <param name="placeholder">What takes their place.</param>
    public PersonalDataEraser(IEnumerable<string> emails, string? fullName, IEnumerable<string>? otherValues, string placeholder)
    {
        _placeholder = placeholder;
        var addresses = emails.Where(e => !string.IsNullOrWhiteSpace(e)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The longest first: "Sam Collector (Driving Licence)" before "Sam Collector"
        _values = addresses
            .Concat((otherValues ?? []).Append(fullName ?? string.Empty).Where(v => !string.IsNullOrWhiteSpace(v) && v.Length >= MinValueLength))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(v => v.Length)
            .Select(v => new PersonalValue(v, addresses.Contains(v), IsName: char.IsLetter(v[0]) && !addresses.Contains(v)))
            .ToList();

        // A JSON number has no "+" and no zeros in front
        _phoneDigits = _values
            .Where(v => !v.IsEmail && !v.Text.Any(char.IsLetter))
            .Select(v => string.Concat(v.Text.Where(char.IsAsciiDigit)).TrimStart('0'))
            .Where(digits => digits.Length >= MinPhoneDigits)
            .ToHashSet();
    }

    /// <param name="text">Plain text, or JSON.</param>
    /// <param name="name">The name of the property that holds it, when it has one.</param>
    public string EraseText(string text, string? name = null)
    {
        if (_values.Count == 0 || string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        return text.AsSpan().TrimStart()[0] is '{' or '[' or '"' && TryEraseJson(text, name, out var json)
            ? json
            : Erase(text, onlyDistinct: IsTechnical(name, text));
    }

    public Dictionary<string, object> EraseExtendedData(IEnumerable<KeyValuePair<string, object>> extendedData)
    {
        var erased = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in extendedData)
        {
            erased[EraseName(name, erased.ContainsKey)] = value switch
            {
                null or bool or Guid or DateTime or DateTimeOffset => value!,
                string text => EraseText(text, name),
                JsonElement { ValueKind: JsonValueKind.String } text => EraseText(text.GetString()!, name),
                JsonElement element => EraseElement(element, name),
                Enum => value,
                _ when value is decimal || value.GetType().IsPrimitive => IsPhone(Convert.ToString(value, CultureInfo.InvariantCulture)!) ? 0 : value,
                _ => EraseElement(JsonSerializer.SerializeToElement(value), name)
            };
        }

        return erased;
    }

    private JsonElement EraseElement(JsonElement element, string? name) =>
        TryEraseJson(element.GetRawText(), name, out var json) ? JsonSerializer.Deserialize<JsonElement>(json) : element;

    /// <returns>False when the text is not JSON.</returns>
    private bool TryEraseJson(string text, string? name, out string erased)
    {
        erased = text;
        try
        {
            using var document = JsonDocument.Parse(text);
            using var stream = new MemoryStream();
            bool isChanged;
            using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            {
                isChanged = Write(writer, document.RootElement, name);
            }

            if (isChanged)
            {
                erased = Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
            }

            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) // The second is for half a surrogate pair
        {
            return false;
        }
    }

    private bool Write(Utf8JsonWriter writer, JsonElement element, string? name)
    {
        var isChanged = false;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                HashSet<string> names = [];
                foreach (var property in element.EnumerateObject())
                {
                    var newName = EraseName(property.Name, names.Contains);
                    names.Add(newName);
                    writer.WritePropertyName(newName);
                    isChanged |= Write(writer, property.Value, property.Name) || newName != property.Name;
                }

                writer.WriteEndObject();
                return isChanged;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    isChanged |= Write(writer, item, name);
                }

                writer.WriteEndArray();
                return isChanged;
            case JsonValueKind.String when element.GetString() is { } text && EraseText(text, name) is var erased && erased != text:
                writer.WriteStringValue(erased);
                return true;
            case JsonValueKind.Number when IsPhone(element.GetRawText()):
                writer.WriteNumberValue(0); // Still a number, for whoever reads it
                return true;
            default:
                writer.WriteRawValue(element.GetRawText());
                return false;
        }
    }

    /// <summary>
    /// A name in JSON says what the value is, unless it is itself an address or a full name: "jo@example.com": 3.
    /// </summary>
    private string EraseName(string name, Func<string, bool> isTaken)
    {
        var erased = Erase(name, onlyDistinct: true);
        if (erased == name)
        {
            return name;
        }

        var unique = erased;
        for (var number = 2; isTaken(unique); number++)
        {
            unique = $"{erased} {number}";
        }

        return unique;
    }

    private bool IsPhone(string number) => _phoneDigits.Contains(number);

    private string Erase(string text, bool onlyDistinct)
    {
        foreach (var value in _values.Where(v => v.IsDistinct || !onlyDistinct))
        {
            text = value switch
            {
                { IsEmail: true } => PersonalDataText.ReplaceEmail(text, value.Text, _placeholder),
                { IsName: true } => PersonalDataText.ReplaceName(text, value.Text, _placeholder),
                // A phone number or a street. The same digits inside a longer number are something else, such as an order ID.
                _ => PersonalDataText.ReplaceValue(text, value.Text, _placeholder)
            };
        }

        return text;
    }

    /// <summary>
    /// Whether the value is an ID, an alias or a status, going by the last word of its name: "ProviderAlias", "event_ids".
    /// </summary>
    private static bool IsTechnical(string? name, string value)
    {
        if (value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (Guid.TryParse(value, out _))
        {
            return true;
        }

        var words = name == null ? [] : Words().Matches(name).Select(m => m.Value).ToList();
        return words.Count > 0 &&
               (TechnicalWords.Contains(words[^1]) || (ReferenceWords.Contains(words[^1]) && value.Any(char.IsAsciiDigit)));
    }

    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+")]
    private static partial Regex Words();

    /// <param name="Text">What to look for.</param>
    /// <param name="IsEmail">An email address.</param>
    /// <param name="IsName">A name, or a street that starts with one.</param>
    private sealed record PersonalValue(string Text, bool IsEmail, bool IsName)
    {
        /// <summary>It can only be this person's. A single name can also be a part of an ID, an alias or a status.</summary>
        public bool IsDistinct => !IsName || Text.Any(char.IsWhiteSpace);
    }
}
