using System.Globalization;
using System.Text.RegularExpressions;
using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Pure stateless rule validator and evaluator for automated (Smart) product collections.
/// Evaluates lightweight <see cref="SmartCollectionProductSnapshot"/> instances in memory
/// to stay 100% SQLite- and SQL Server-safe (avoiding SQLite <c>ef_min</c>/<c>ef_compare</c> limits).
/// </summary>
public static partial class CollectionRuleEvaluator
{
    public const int MaxRulesPerCollection = 50;

    private const NumberStyles RuleDecimalNumberStyles =
        NumberStyles.AllowDecimalPoint |
        NumberStyles.AllowLeadingSign |
        NumberStyles.AllowLeadingWhite |
        NumberStyles.AllowTrailingWhite;

    [GeneratedRegex(@"^-?(?<days>\d{1,5})d$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RelativeDaysRegex();

    public static IReadOnlyList<CollectionRuleOperator> GetSupportedOperators(CollectionRuleField field) =>
        field switch
        {
            CollectionRuleField.Price or CollectionRuleField.CompareAtPrice or CollectionRuleField.DateCreated =>
            [
                CollectionRuleOperator.Equals,
                CollectionRuleOperator.NotEquals,
                CollectionRuleOperator.GreaterThan,
                CollectionRuleOperator.LessThan
            ],
            CollectionRuleField.OnSale or CollectionRuleField.InStock =>
            [
                CollectionRuleOperator.Equals,
                CollectionRuleOperator.NotEquals
            ],
            CollectionRuleField.Tag or CollectionRuleField.Vendor or CollectionRuleField.ProductType or CollectionRuleField.Title =>
            [
                CollectionRuleOperator.Equals,
                CollectionRuleOperator.NotEquals,
                CollectionRuleOperator.Contains,
                CollectionRuleOperator.StartsWith
            ],
            _ => []
        };

    public static CollectionRuleValidationResult ValidateRules(IReadOnlyCollection<CollectionRule>? rules)
    {
        var errors = new List<string>();
        if (rules == null || rules.Count == 0)
        {
            errors.Add("Automated collections require at least one rule.");
            return new CollectionRuleValidationResult { Errors = errors };
        }

        if (rules.Count > MaxRulesPerCollection)
        {
            errors.Add($"Automated collections can have at most {MaxRulesPerCollection} rules.");
            return new CollectionRuleValidationResult { Errors = errors };
        }

        var index = 0;
        foreach (var rule in rules)
        {
            index++;
            if (rule == null)
            {
                errors.Add($"Rule {index} is null.");
                continue;
            }

            if (!Enum.IsDefined(rule.Field))
            {
                errors.Add($"Rule {index} specifies an unsupported field.");
                continue;
            }

            if (!Enum.IsDefined(rule.Operator))
            {
                errors.Add($"Rule {index} specifies an unsupported operator.");
                continue;
            }

            var supportedOps = GetSupportedOperators(rule.Field);
            if (!supportedOps.Contains(rule.Operator))
            {
                errors.Add($"Rule {index}: operator '{rule.Operator}' is not supported for field '{rule.Field}'.");
                continue;
            }

            var rawValue = rule.Value?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                errors.Add($"Rule {index}: value is required for '{rule.Field}'.");
                continue;
            }

            switch (rule.Field)
            {
                case CollectionRuleField.Price:
                case CollectionRuleField.CompareAtPrice:
                    if (!decimal.TryParse(rawValue, RuleDecimalNumberStyles, CultureInfo.InvariantCulture, out var numericValue) ||
                        numericValue < 0m)
                    {
                        errors.Add($"Rule {index}: '{rule.Field}' requires a valid non-negative number.");
                    }
                    break;

                case CollectionRuleField.OnSale:
                case CollectionRuleField.InStock:
                    if (!bool.TryParse(rawValue, out _))
                    {
                        errors.Add($"Rule {index}: '{rule.Field}' requires 'true' or 'false'.");
                    }
                    break;

                case CollectionRuleField.DateCreated:
                    if (!TryParseDateRuleValue(rawValue, DateTime.UtcNow, out _, out _, out _))
                    {
                        errors.Add($"Rule {index}: 'DateCreated' requires an ISO date (YYYY-MM-DD) or relative days (e.g. 30d).");
                    }
                    break;
            }
        }

        return new CollectionRuleValidationResult { Errors = errors };
    }

    public static bool Evaluate(
        SmartCollectionProductSnapshot product,
        CollectionRuleMatchMode matchMode,
        IReadOnlyCollection<CollectionRule>? rules,
        DateTime utcNow)
    {
        if (rules == null || rules.Count == 0)
        {
            return false;
        }

        if (matchMode == CollectionRuleMatchMode.Any)
        {
            foreach (var rule in rules)
            {
                if (EvaluateRule(product, rule, utcNow))
                {
                    return true;
                }
            }

            return false;
        }

        foreach (var rule in rules)
        {
            if (!EvaluateRule(product, rule, utcNow))
            {
                return false;
            }
        }

        return true;
    }

    public static bool EvaluateRule(
        SmartCollectionProductSnapshot product,
        CollectionRule? rule,
        DateTime utcNow)
    {
        if (rule == null)
        {
            return false;
        }

        var value = rule.Value?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return rule.Field switch
        {
            CollectionRuleField.Price => EvaluatePrice(product.Variants, rule.Operator, value),
            CollectionRuleField.CompareAtPrice => EvaluateCompareAtPrice(product.Variants, rule.Operator, value),
            CollectionRuleField.OnSale => EvaluateOnSale(product.Variants, rule.Operator, value),
            CollectionRuleField.InStock => EvaluateBoolean(product.IsInStock, rule.Operator, value),
            CollectionRuleField.Tag => EvaluateTags(product.Tags, rule.Operator, value),
            CollectionRuleField.Vendor => EvaluateString(product.Vendor, rule.Operator, value),
            CollectionRuleField.ProductType => EvaluateProductType(product, rule.Operator, value),
            CollectionRuleField.Title => EvaluateString(product.RootName, rule.Operator, value),
            CollectionRuleField.DateCreated => EvaluateDateCreated(product.Variants, rule.Operator, value, utcNow),
            _ => false
        };
    }

    private static bool EvaluatePrice(
        IReadOnlyCollection<SmartCollectionVariantSnapshot> variants,
        CollectionRuleOperator op,
        string rawValue)
    {
        if (variants.Count == 0 ||
            !decimal.TryParse(rawValue, RuleDecimalNumberStyles, CultureInfo.InvariantCulture, out var target))
        {
            return false;
        }

        return op switch
        {
            CollectionRuleOperator.Equals => variants.Any(v => v.Price == target),
            CollectionRuleOperator.NotEquals => variants.All(v => v.Price != target),
            CollectionRuleOperator.GreaterThan => variants.Any(v => v.Price > target),
            CollectionRuleOperator.LessThan => variants.Any(v => v.Price < target),
            _ => false
        };
    }

    private static bool EvaluateCompareAtPrice(
        IReadOnlyCollection<SmartCollectionVariantSnapshot> variants,
        CollectionRuleOperator op,
        string rawValue)
    {
        if (variants.Count == 0 ||
            !decimal.TryParse(rawValue, RuleDecimalNumberStyles, CultureInfo.InvariantCulture, out var target))
        {
            return false;
        }

        return op switch
        {
            CollectionRuleOperator.Equals => variants.Any(v => v.OnSale && v.PreviousPrice.HasValue && v.PreviousPrice.Value == target),
            CollectionRuleOperator.NotEquals => variants.All(v => !v.OnSale || !v.PreviousPrice.HasValue || v.PreviousPrice.Value != target),
            CollectionRuleOperator.GreaterThan => variants.Any(v => v.OnSale && v.PreviousPrice.HasValue && v.PreviousPrice.Value > target),
            CollectionRuleOperator.LessThan => variants.Any(v => v.OnSale && v.PreviousPrice.HasValue && v.PreviousPrice.Value < target),
            _ => false
        };
    }

    private static bool EvaluateOnSale(
        IReadOnlyCollection<SmartCollectionVariantSnapshot> variants,
        CollectionRuleOperator op,
        string rawValue)
    {
        var isOnSale = variants.Any(v => v.OnSale);
        return EvaluateBoolean(isOnSale, op, rawValue);
    }

    private static bool EvaluateBoolean(bool actual, CollectionRuleOperator op, string rawValue)
    {
        if (!bool.TryParse(rawValue, out var expected))
        {
            return false;
        }

        return op switch
        {
            CollectionRuleOperator.Equals => actual == expected,
            CollectionRuleOperator.NotEquals => actual != expected,
            _ => false
        };
    }

    private static bool EvaluateTags(
        IReadOnlyCollection<string> tags,
        CollectionRuleOperator op,
        string value)
    {
        return op switch
        {
            CollectionRuleOperator.Equals => tags.Any(t => string.Equals(t, value, StringComparison.OrdinalIgnoreCase)),
            CollectionRuleOperator.NotEquals => !tags.Any(t => string.Equals(t, value, StringComparison.OrdinalIgnoreCase)),
            CollectionRuleOperator.Contains => tags.Any(t => t.Contains(value, StringComparison.OrdinalIgnoreCase)),
            CollectionRuleOperator.StartsWith => tags.Any(t => t.StartsWith(value, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    private static bool EvaluateProductType(
        SmartCollectionProductSnapshot product,
        CollectionRuleOperator op,
        string value)
    {
        var isGuid = Guid.TryParse(value, out var parsedId);

        bool ExactMatches() =>
            (isGuid && product.ProductTypeId == parsedId) ||
            string.Equals(product.ProductTypeAlias, value, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(product.ProductTypeName, value, StringComparison.OrdinalIgnoreCase);

        return op switch
        {
            CollectionRuleOperator.Equals => ExactMatches(),
            CollectionRuleOperator.NotEquals => !ExactMatches(),
            CollectionRuleOperator.Contains =>
                (!string.IsNullOrEmpty(product.ProductTypeName) && product.ProductTypeName.Contains(value, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(product.ProductTypeAlias) && product.ProductTypeAlias.Contains(value, StringComparison.OrdinalIgnoreCase)),
            CollectionRuleOperator.StartsWith =>
                (!string.IsNullOrEmpty(product.ProductTypeName) && product.ProductTypeName.StartsWith(value, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(product.ProductTypeAlias) && product.ProductTypeAlias.StartsWith(value, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
    }

    private static bool EvaluateString(string? actual, CollectionRuleOperator op, string value)
    {
        var text = actual?.Trim() ?? string.Empty;
        return op switch
        {
            CollectionRuleOperator.Equals => string.Equals(text, value, StringComparison.OrdinalIgnoreCase),
            CollectionRuleOperator.NotEquals => !string.Equals(text, value, StringComparison.OrdinalIgnoreCase),
            CollectionRuleOperator.Contains => text.Contains(value, StringComparison.OrdinalIgnoreCase),
            CollectionRuleOperator.StartsWith => text.StartsWith(value, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static bool EvaluateDateCreated(
        IReadOnlyCollection<SmartCollectionVariantSnapshot> variants,
        CollectionRuleOperator op,
        string rawValue,
        DateTime utcNow)
    {
        if (variants.Count == 0)
        {
            return false;
        }

        if (!TryParseDateRuleValue(rawValue, utcNow, out var targetUtc, out var isDateOnly, out var isRelativeDays))
        {
            return false;
        }

        var productCreatedUtc = variants
            .Select(v => NormalizeToUtc(v.DateCreated))
            .Min();

        if (isRelativeDays)
        {
            return op switch
            {
                CollectionRuleOperator.Equals => productCreatedUtc.Date == targetUtc.Date,
                CollectionRuleOperator.NotEquals => productCreatedUtc.Date != targetUtc.Date,
                CollectionRuleOperator.GreaterThan => productCreatedUtc >= targetUtc,
                CollectionRuleOperator.LessThan => productCreatedUtc < targetUtc,
                _ => false
            };
        }

        if (isDateOnly)
        {
            return op switch
            {
                CollectionRuleOperator.Equals => productCreatedUtc.Date == targetUtc.Date,
                CollectionRuleOperator.NotEquals => productCreatedUtc.Date != targetUtc.Date,
                CollectionRuleOperator.GreaterThan => productCreatedUtc.Date > targetUtc.Date,
                CollectionRuleOperator.LessThan => productCreatedUtc.Date < targetUtc.Date,
                _ => false
            };
        }

        return op switch
        {
            CollectionRuleOperator.Equals => productCreatedUtc.Date == targetUtc.Date,
            CollectionRuleOperator.NotEquals => productCreatedUtc.Date != targetUtc.Date,
            CollectionRuleOperator.GreaterThan => productCreatedUtc > targetUtc,
            CollectionRuleOperator.LessThan => productCreatedUtc < targetUtc,
            _ => false
        };
    }

    internal static bool TryParseDateRuleValue(
        string rawValue,
        DateTime utcNow,
        out DateTime targetUtc,
        out bool isDateOnly,
        out bool isRelativeDays)
    {
        targetUtc = default;
        isDateOnly = false;
        isRelativeDays = false;

        var trimmed = rawValue.Trim();
        var relMatch = RelativeDaysRegex().Match(trimmed);
        if (relMatch.Success &&
            int.TryParse(relMatch.Groups["days"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var days) &&
            days > 0)
        {
            targetUtc = utcNow.AddDays(-days);
            isRelativeDays = true;
            return true;
        }

        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            targetUtc = dateOnly.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            isDateOnly = true;
            return true;
        }

        if (DateTime.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsedDateTime))
        {
            targetUtc = DateTime.SpecifyKind(parsedDateTime, DateTimeKind.Utc);
            isDateOnly = !trimmed.Contains('T', StringComparison.OrdinalIgnoreCase) &&
                         !trimmed.Contains(':', StringComparison.Ordinal);
            return true;
        }

        return false;
    }

    private static DateTime NormalizeToUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
}
