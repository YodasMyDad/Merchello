using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>
/// SHA-256 hash of an exported store configuration, used by the uSync and Deploy packages to refuse content that was
/// changed or damaged after the export.
/// <para>
/// The hash covers what the JSON says, not how it is written. These do not change it: line endings, a byte order mark,
/// indentation, the order of properties, trailing zeros in a number, a property that is <c>null</c> instead of missing,
/// and the export time. It is calculated from the received JSON, never from a deserialized DTO, so a DTO can get new
/// properties without making older files invalid.
/// </para>
/// <para>
/// Refuse a document with <see cref="HasDuplicateProperties"/> before trusting its hash: the hash skips a <c>null</c>
/// that repeats a property, while a reader takes the last one.
/// </para>
/// </summary>
public static class ConfigSyncContentHash
{
    private const string ExportTimeProperty = "exportedAtUtc";

    /// <summary>Calculates the hash of a configuration snapshot (camelCase JSON).</summary>
    public static string Compute(JsonElement snapshot)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, snapshot, isRoot: true);
        }

        return ToHex(buffer.WrittenSpan);
    }

    /// <summary>
    /// Returns true when an object at any level has the same property name twice, also when only the case differs. An
    /// export never writes that.
    /// </summary>
    public static bool HasDuplicateProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                return element.EnumerateObject().Any(x => !names.Add(x.Name) || HasDuplicateProperties(x.Value));

            case JsonValueKind.Array:
                return element.EnumerateArray().Any(HasDuplicateProperties);

            default:
                return false;
        }
    }

    /// <summary>Calculates the hash that releases up to 2.14.2 write: the hash of the text, byte for byte.</summary>
    public static string ComputeFromText(string text) => ToHex(Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// Checks a hash that was written by <see cref="ComputeFromText"/>. Git or an editor may have changed the line
    /// endings since then, so the text is also tried with the line endings of Linux and macOS, and of Windows.
    /// </summary>
    public static bool MatchesText(string text, string expectedHash)
    {
        var unixText = text.Replace("\r\n", "\n");
        return AreEqual(ComputeFromText(text), expectedHash) ||
               AreEqual(ComputeFromText(unixText), expectedHash) ||
               AreEqual(ComputeFromText(unixText.Replace("\n", "\r\n")), expectedHash);
    }

    /// <summary>Compares two hashes. Spaces around them and upper or lower case do not matter.</summary>
    public static bool AreEqual(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) &&
        !string.IsNullOrWhiteSpace(right) &&
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static void Write(Utf8JsonWriter writer, JsonElement element, bool isRoot = false)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject()
                             .Where(x => x.Value.ValueKind != JsonValueKind.Null)
                             .Where(x => !isRoot || x.Name != ExportTimeProperty)
                             .OrderBy(x => x.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;

            case JsonValueKind.Number:
                writer.WriteRawValue(WithoutTrailingZeros(element.GetRawText()));
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary>SQLite and SQL Server return the same decimal with another scale: <c>20.0</c> and <c>20.0000</c>.</summary>
    private static string WithoutTrailingZeros(string number)
    {
        if (!number.Contains('.') || number.Contains('e', StringComparison.OrdinalIgnoreCase))
        {
            return number;
        }

        var trimmed = number.TrimEnd('0').TrimEnd('.');
        return trimmed == "-0" ? "0" : trimmed;
    }

    private static string ToHex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
