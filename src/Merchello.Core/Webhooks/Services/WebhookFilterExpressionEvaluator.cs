using System.Globalization;
using System.Text.Json;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// Safe, bounded, deterministic filter expression parser and evaluator for webhook subscriptions.
/// Supports conjunctions (<c>&amp;&amp;</c>) of simple JSON path comparisons against the webhook envelope
/// or <c>data</c> payload (e.g. <c>currencyCode == 'GBP'</c>, <c>$.data.total &gt;= 100</c>,
/// <c>order.status != 'Cancelled'</c>). Never compiles code or uses backtracking regexes.
/// </summary>
internal static class WebhookFilterExpressionEvaluator
{
    private const int MaxClauses = 10;
    private const int MaxPathDepth = 8;

    internal enum FilterOperator
    {
        Equals,
        NotEquals,
        GreaterThan,
        GreaterThanOrEqual,
        LessThan,
        LessThanOrEqual
    }

    internal enum LiteralKind
    {
        String,
        Number,
        Boolean,
        Null
    }

    internal sealed record FilterClause(
        string[] PathSegments,
        FilterOperator Operator,
        LiteralKind LiteralKind,
        string? StringValue,
        decimal? NumericValue,
        bool? BoolValue);

    public static bool TryParse(
        string? expression,
        out IReadOnlyList<FilterClause> clauses,
        out string? error)
    {
        clauses = [];
        error = null;

        if (string.IsNullOrWhiteSpace(expression))
        {
            return true;
        }

        var parts = SplitClauses(expression, out var splitError);
        if (splitError != null)
        {
            error = splitError;
            return false;
        }

        if (parts.Count == 0)
        {
            return true;
        }

        if (parts.Count > MaxClauses)
        {
            error = $"Filter expression supports at most {MaxClauses} conditions joined by '&&'.";
            return false;
        }

        var parsed = new List<FilterClause>(parts.Count);
        foreach (var rawClause in parts)
        {
            if (!TryParseClause(rawClause, out var clause, out var clauseError) || clause == null)
            {
                error = clauseError ?? "Invalid filter expression syntax.";
                return false;
            }

            parsed.Add(clause);
        }

        clauses = parsed;
        return true;
    }

    public static bool Evaluate(string? expression, string serializedEnvelopeJson, out string? parseError)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            parseError = null;
            return true;
        }

        if (!TryParse(expression, out var clauses, out parseError))
        {
            // Fail closed when an invalid expression is stored
            return false;
        }

        if (clauses.Count == 0)
        {
            return true;
        }

        using var doc = JsonDocument.Parse(serializedEnvelopeJson);
        var root = doc.RootElement;
        JsonElement dataElement = default;
        var hasData = root.ValueKind == JsonValueKind.Object &&
                      TryGetPropertyIgnoreCase(root, "data", out dataElement);

        foreach (var clause in clauses)
        {
            if (!TryResolveValue(root, hasData ? dataElement : null, clause.PathSegments, out var value))
            {
                if (!EvaluateMissing(clause))
                {
                    return false;
                }

                continue;
            }

            if (!EvaluateClause(value, clause))
            {
                return false;
            }
        }

        return true;
    }

    private static List<string> SplitClauses(string expression, out string? error)
    {
        error = null;
        var results = new List<string>();
        var start = 0;
        char? quote = null;

        for (var i = 0; i < expression.Length; i++)
        {
            var ch = expression[i];
            if (quote.HasValue)
            {
                if (ch == '\\' && i + 1 < expression.Length)
                {
                    i++;
                    continue;
                }

                if (ch == quote.Value)
                {
                    quote = null;
                }

                continue;
            }

            if (ch is '\'' or '"')
            {
                quote = ch;
                continue;
            }

            if (ch == '&' && i + 1 < expression.Length && expression[i + 1] == '&')
            {
                var segment = expression[start..i].Trim();
                if (string.IsNullOrWhiteSpace(segment))
                {
                    error = "Filter expression contains an empty condition near '&&'.";
                    return [];
                }

                results.Add(segment);
                i++;
                start = i + 1;
            }
        }

        if (quote.HasValue)
        {
            error = "Filter expression contains an unterminated string literal.";
            return [];
        }

        var tail = expression[start..].Trim();
        if (string.IsNullOrWhiteSpace(tail))
        {
            error = "Filter expression cannot end with '&&'.";
            return [];
        }

        results.Add(tail);
        return results;
    }

    private static bool TryParseClause(string clauseText, out FilterClause? clause, out string? error)
    {
        clause = null;
        error = null;

        var opIndex = -1;
        var opLength = 0;
        FilterOperator op = default;
        char? quote = null;

        for (var i = 0; i < clauseText.Length; i++)
        {
            var ch = clauseText[i];
            if (quote.HasValue)
            {
                if (ch == '\\' && i + 1 < clauseText.Length)
                {
                    i++;
                    continue;
                }

                if (ch == quote.Value)
                {
                    quote = null;
                }

                continue;
            }

            if (ch is '\'' or '"')
            {
                quote = ch;
                continue;
            }

            if (i + 1 < clauseText.Length)
            {
                var two = clauseText.AsSpan(i, 2);
                if (two.Equals("==", StringComparison.Ordinal))
                {
                    opIndex = i; opLength = 2; op = FilterOperator.Equals; break;
                }
                if (two.Equals("!=", StringComparison.Ordinal))
                {
                    opIndex = i; opLength = 2; op = FilterOperator.NotEquals; break;
                }
                if (two.Equals(">=", StringComparison.Ordinal))
                {
                    opIndex = i; opLength = 2; op = FilterOperator.GreaterThanOrEqual; break;
                }
                if (two.Equals("<=", StringComparison.Ordinal))
                {
                    opIndex = i; opLength = 2; op = FilterOperator.LessThanOrEqual; break;
                }
            }

            if (ch == '>')
            {
                opIndex = i; opLength = 1; op = FilterOperator.GreaterThan; break;
            }
            if (ch == '<')
            {
                opIndex = i; opLength = 1; op = FilterOperator.LessThan; break;
            }
        }

        if (opIndex < 0)
        {
            error = $"Invalid filter condition '{clauseText}'. Expected '<path> <operator> <value>' using ==, !=, >, >=, <, or <=.";
            return false;
        }

        var pathRaw = clauseText[..opIndex].Trim();
        var valueRaw = clauseText[(opIndex + opLength)..].Trim();

        if (pathRaw.StartsWith("$.", StringComparison.Ordinal))
        {
            pathRaw = pathRaw[2..];
        }
        else if (pathRaw.StartsWith('$'))
        {
            error = $"Invalid JSON path '{pathRaw}'. Use '$.field' or 'field' notation.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(pathRaw))
        {
            error = "Filter condition is missing a property path.";
            return false;
        }

        var segments = pathRaw.Split('.');
        if (segments.Length > MaxPathDepth)
        {
            error = $"Filter path '{pathRaw}' exceeds maximum depth of {MaxPathDepth}.";
            return false;
        }

        foreach (var seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg) || !IsValidIdentifier(seg))
            {
                error = $"Invalid filter path segment '{seg}'. Segments must contain only letters, digits, underscores, or hyphens.";
                return false;
            }
        }

        if (!TryParseLiteral(valueRaw, out var kind, out var stringVal, out var numericVal, out var boolVal, out var literalError))
        {
            error = literalError;
            return false;
        }

        if (op is FilterOperator.GreaterThan or FilterOperator.GreaterThanOrEqual or FilterOperator.LessThan or FilterOperator.LessThanOrEqual &&
            kind != LiteralKind.Number)
        {
            error = $"Ordering operators (>, >=, <, <=) require a numeric literal value (found '{valueRaw}').";
            return false;
        }

        clause = new FilterClause(segments, op, kind, stringVal, numericVal, boolVal);
        return true;
    }

    private static bool IsValidIdentifier(string segment)
    {
        if (segment.Length == 0 || segment.Length > 100)
        {
            return false;
        }

        foreach (var ch in segment)
        {
            if (!char.IsLetterOrDigit(ch) && ch is not '_' and not '-')
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseLiteral(
        string raw,
        out LiteralKind kind,
        out string? stringValue,
        out decimal? numericValue,
        out bool? boolValue,
        out string? error)
    {
        kind = default;
        stringValue = null;
        numericValue = null;
        boolValue = null;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Filter condition is missing a comparison value.";
            return false;
        }

        if ((raw.StartsWith('\'') && raw.EndsWith('\'') && raw.Length >= 2) ||
            (raw.StartsWith('"') && raw.EndsWith('"') && raw.Length >= 2))
        {
            var quoteChar = raw[0];
            var inner = raw[1..^1];
            var sb = new System.Text.StringBuilder(inner.Length);
            for (var i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '\\' && i + 1 < inner.Length)
                {
                    i++;
                    sb.Append(inner[i]);
                }
                else if (inner[i] == quoteChar)
                {
                    error = $"Unexpected unescaped quote in literal '{raw}'.";
                    return false;
                }
                else
                {
                    sb.Append(inner[i]);
                }
            }

            kind = LiteralKind.String;
            stringValue = sb.ToString();
            return true;
        }

        if (raw.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            kind = LiteralKind.Null;
            return true;
        }

        if (raw.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            kind = LiteralKind.Boolean;
            boolValue = true;
            return true;
        }

        if (raw.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            kind = LiteralKind.Boolean;
            boolValue = false;
            return true;
        }

        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var num))
        {
            kind = LiteralKind.Number;
            numericValue = num;
            return true;
        }

        // Allow bare unquoted simple tokens (e.g. GBP, Paid, order.created)
        if (raw.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.'))
        {
            kind = LiteralKind.String;
            stringValue = raw;
            return true;
        }

        error = $"Invalid filter literal value '{raw}'. Wrap strings containing spaces or punctuation in quotes.";
        return false;
    }

    private static bool TryResolveValue(
        JsonElement envelopeRoot,
        JsonElement? dataElement,
        string[] segments,
        out JsonElement resolved)
    {
        // Prefer resolving directly from envelope root if the path starts with a top-level envelope key
        // (e.g. "data.currencyCode", "topic", "api_version"), otherwise resolve under "data".
        if (TryWalkPath(envelopeRoot, segments, out resolved))
        {
            return true;
        }

        if (dataElement.HasValue && TryWalkPath(dataElement.Value, segments, out resolved))
        {
            return true;
        }

        resolved = default;
        return false;
    }

    private static bool TryWalkPath(JsonElement start, string[] segments, out JsonElement resolved)
    {
        var current = start;
        foreach (var segment in segments)
        {
            if (current.ValueKind != JsonValueKind.Object ||
                !TryGetPropertyIgnoreCase(current, segment, out var next))
            {
                resolved = default;
                return false;
            }

            current = next;
        }

        resolved = current;
        return true;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        if (obj.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool EvaluateMissing(FilterClause clause)
    {
        return clause.Operator switch
        {
            FilterOperator.Equals => clause.LiteralKind == LiteralKind.Null,
            FilterOperator.NotEquals => clause.LiteralKind != LiteralKind.Null,
            _ => false
        };
    }

    private static bool EvaluateClause(JsonElement value, FilterClause clause)
    {
        if (clause.LiteralKind == LiteralKind.Null)
        {
            var isNull = value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;
            return clause.Operator switch
            {
                FilterOperator.Equals => isNull,
                FilterOperator.NotEquals => !isNull,
                _ => false
            };
        }

        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return clause.Operator == FilterOperator.NotEquals;
        }

        switch (clause.LiteralKind)
        {
            case LiteralKind.Boolean:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return clause.Operator == FilterOperator.NotEquals;
                }

                var actualBool = value.GetBoolean();
                return clause.Operator switch
                {
                    FilterOperator.Equals => actualBool == clause.BoolValue,
                    FilterOperator.NotEquals => actualBool != clause.BoolValue,
                    _ => false
                };

            case LiteralKind.Number:
                decimal actualNum;
                if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var decVal))
                {
                    actualNum = decVal;
                }
                else if (value.ValueKind == JsonValueKind.String &&
                         decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedNum))
                {
                    actualNum = parsedNum;
                }
                else
                {
                    return clause.Operator == FilterOperator.NotEquals;
                }

                var cmp = actualNum.CompareTo(clause.NumericValue!.Value);
                return clause.Operator switch
                {
                    FilterOperator.Equals => cmp == 0,
                    FilterOperator.NotEquals => cmp != 0,
                    FilterOperator.GreaterThan => cmp > 0,
                    FilterOperator.GreaterThanOrEqual => cmp >= 0,
                    FilterOperator.LessThan => cmp < 0,
                    FilterOperator.LessThanOrEqual => cmp <= 0,
                    _ => false
                };

            case LiteralKind.String:
                var actualStr = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => null
                };

                if (actualStr == null)
                {
                    return clause.Operator == FilterOperator.NotEquals;
                }

                var matches = string.Equals(actualStr, clause.StringValue, StringComparison.OrdinalIgnoreCase);
                return clause.Operator switch
                {
                    FilterOperator.Equals => matches,
                    FilterOperator.NotEquals => !matches,
                    _ => false
                };

            default:
                return false;
        }
    }
}
