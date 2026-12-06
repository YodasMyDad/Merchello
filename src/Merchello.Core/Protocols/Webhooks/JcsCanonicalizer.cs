using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Merchello.Core.Protocols.Webhooks;

/// <summary>
/// Implements RFC 8785 JSON Canonicalization Scheme (JCS) for deterministic JSON serialization
/// required by UCP AP2 Mandates (merchant_authorization detached JWS).
/// </summary>
public static class JcsCanonicalizer
{
    public static byte[] CanonicalizeToUtf8Bytes(JsonNode node)
        => Encoding.UTF8.GetBytes(Canonicalize(node));

    public static string Canonicalize(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return Canonicalize(document.RootElement);
    }

    public static byte[] CanonicalizeToUtf8Bytes(JsonElement element)
        => Encoding.UTF8.GetBytes(Canonicalize(element));

    public static string Canonicalize(JsonElement element)
    {
        var sb = new StringBuilder(256);
        WriteElement(sb, element);
        return sb.ToString();
    }

    private static void WriteElement(StringBuilder sb, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var props = element.EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal)
                    .ToList();
                for (var i = 0; i < props.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    WriteString(sb, props[i].Name);
                    sb.Append(':');
                    WriteElement(sb, props[i].Value);
                }
                sb.Append('}');
                break;

            case JsonValueKind.Array:
                sb.Append('[');
                var idx = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (idx++ > 0)
                    {
                        sb.Append(',');
                    }
                    WriteElement(sb, item);
                }
                sb.Append(']');
                break;

            case JsonValueKind.String:
                WriteString(sb, element.GetString() ?? string.Empty);
                break;

            case JsonValueKind.Number:
                WriteNumber(sb, element);
                break;

            case JsonValueKind.True:
                sb.Append("true");
                break;

            case JsonValueKind.False:
                sb.Append("false");
                break;

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            default:
                sb.Append("null");
                break;
        }
    }

    private static void WriteString(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                    {
                        sb.Append("\\u");
                        sb.Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        sb.Append('"');
    }

    private static void WriteNumber(StringBuilder sb, JsonElement element)
    {
        // Fast path for exact 64-bit integers (covers all minor-unit currency amounts & quantities)
        if (element.TryGetInt64(out var intVal))
        {
            sb.Append(intVal.ToString(CultureInfo.InvariantCulture));
            return;
        }

        // IEEE 754 double serialization per ECMAScript / RFC 8785 §3.2.2.3
        var d = element.GetDouble();
        if (double.IsNaN(d) || double.IsInfinity(d))
        {
            throw new InvalidOperationException("Non-finite numbers are not valid in RFC 8785 JCS.");
        }

        if (d == 0d)
        {
            sb.Append('0');
            return;
        }

        // .NET Core 3+ uses Grisu3/Dragonbox shortest round-trip format matching ECMAScript Number::toString
        // Normalize exponent format (e.g., E+ -> e+, remove leading zero in exponent)
        var abs = Math.Abs(d);
        if (abs >= 1e-6 && abs < 1e21)
        {
            var str = d.ToString("R", CultureInfo.InvariantCulture);
            if (!str.Contains('E') && !str.Contains('e'))
            {
                sb.Append(str);
                return;
            }

            // Convert scientific back to decimal for [1e-6, 1e21) per ES6 Number::toString
            if (decimal.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var dec))
            {
                var decStr = dec.ToString("0.#############################", CultureInfo.InvariantCulture);
                sb.Append(decStr);
                return;
            }
        }

        var expStr = d.ToString("R", CultureInfo.InvariantCulture).Replace('E', 'e');
        // Strip leading zero from exponent (e.g. e+05 -> e+5, e-07 -> e-7)
        var eIdx = expStr.IndexOf('e');
        if (eIdx >= 0 && eIdx + 2 < expStr.Length)
        {
            var mantissa = expStr[..eIdx];
            var sign = expStr[eIdx + 1];
            var expDigits = expStr[(eIdx + 2)..].TrimStart('0');
            if (string.IsNullOrEmpty(expDigits))
            {
                expDigits = "0";
            }
            sb.Append(mantissa).Append('e').Append(sign).Append(expDigits);
            return;
        }

        sb.Append(expStr);
    }
}
