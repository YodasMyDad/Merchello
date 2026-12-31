using System.Globalization;
using System.Text.RegularExpressions;
using Merchello.Core.Fulfilment.Models;

namespace Merchello.Core.Fulfilment.Providers.SupplierDirect;

/// <summary>
/// Safely validates and resolves Supplier Direct subject and filename templates.
/// Supports placeholders: {OrderNumber}, {SupplierName}, {OrderId}, {OrderId:&lt;format&gt;}, {Date}, and {Date:&lt;format&gt;}.
/// </summary>
public static partial class SupplierDirectTemplateResolver
{
    private const string DefaultDateFormat = "yyyy-MM-dd";

    [GeneratedRegex(@"\{(?<name>OrderNumber|SupplierName|OrderId|Date)(?::(?<format>[^}]*))?\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    /// <summary>
    /// Validates a template string for forbidden line break characters and valid date/GUID format specifiers.
    /// </summary>
    public static bool TryValidateTemplate(string? template, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrEmpty(template))
        {
            return true;
        }

        if (ContainsLineBreaks(template))
        {
            errorMessage = "Template cannot contain line break characters.";
            return false;
        }

        var sampleDate = DateTime.UtcNow;
        foreach (Match match in PlaceholderRegex().Matches(template))
        {
            var formatGroup = match.Groups["format"];
            if (!formatGroup.Success)
            {
                continue;
            }

            var name = match.Groups["name"].Value;
            var format = formatGroup.Value;

            if (string.Equals(name, "Date", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(format))
                {
                    errorMessage = "Date placeholder format specifier cannot be empty (use {Date} or {Date:yyyy-MM-dd}).";
                    return false;
                }

                try
                {
                    _ = sampleDate.ToString(format, CultureInfo.InvariantCulture);
                }
                catch (FormatException)
                {
                    errorMessage = $"Invalid date format specifier '{format}'.";
                    return false;
                }
            }
            else if (string.Equals(name, "OrderId", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(format))
                {
                    errorMessage = "OrderId placeholder format specifier cannot be empty (use {OrderId} or {OrderId:N}).";
                    return false;
                }

                try
                {
                    _ = Guid.Empty.ToString(format);
                }
                catch (FormatException)
                {
                    errorMessage = $"Invalid OrderId format specifier '{format}'.";
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Resolves placeholders in a template using the provided fulfilment order request.
    /// </summary>
    public static string Resolve(
        string template,
        FulfilmentOrderRequest request,
        string? supplierName = null,
        bool rejectLineBreaks = false)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(request);

        return Resolve(
            template,
            request.OrderNumber,
            request.OrderId,
            request.OrderDateUtc ?? DateTime.UtcNow,
            supplierName,
            rejectLineBreaks);
    }

    /// <summary>
    /// Resolves placeholders in a template using explicit order metadata.
    /// Invalid date or GUID format specifiers fall back safely to their defaults.
    /// </summary>
    public static string Resolve(
        string template,
        string orderNumber,
        Guid orderId,
        DateTime dateUtc,
        string? supplierName = null,
        bool rejectLineBreaks = false)
    {
        ArgumentNullException.ThrowIfNull(template);

        if (rejectLineBreaks && ContainsLineBreaks(template))
        {
            throw new ArgumentException("Template cannot contain line break characters.", nameof(template));
        }

        var resolved = PlaceholderRegex().Replace(template, match =>
        {
            var name = match.Groups["name"].Value;
            var formatGroup = match.Groups["format"];

            if (string.Equals(name, "OrderNumber", StringComparison.OrdinalIgnoreCase))
            {
                return formatGroup.Success ? match.Value : orderNumber ?? string.Empty;
            }

            if (string.Equals(name, "SupplierName", StringComparison.OrdinalIgnoreCase))
            {
                return formatGroup.Success ? match.Value : supplierName ?? string.Empty;
            }

            if (string.Equals(name, "OrderId", StringComparison.OrdinalIgnoreCase))
            {
                if (!formatGroup.Success || string.IsNullOrWhiteSpace(formatGroup.Value))
                {
                    return orderId.ToString("N");
                }

                try
                {
                    return orderId.ToString(formatGroup.Value);
                }
                catch (FormatException)
                {
                    return orderId.ToString("N");
                }
            }

            if (string.Equals(name, "Date", StringComparison.OrdinalIgnoreCase))
            {
                if (!formatGroup.Success || string.IsNullOrWhiteSpace(formatGroup.Value))
                {
                    return dateUtc.ToString(DefaultDateFormat, CultureInfo.InvariantCulture);
                }

                try
                {
                    return dateUtc.ToString(formatGroup.Value, CultureInfo.InvariantCulture);
                }
                catch (FormatException)
                {
                    return dateUtc.ToString(DefaultDateFormat, CultureInfo.InvariantCulture);
                }
            }

            return match.Value;
        });

        if (rejectLineBreaks && ContainsLineBreaks(resolved))
        {
            throw new ArgumentException("Resolved template value cannot contain line break characters.", nameof(template));
        }

        return resolved;
    }

    /// <summary>
    /// Returns true if the supplied string contains carriage return or line feed characters.
    /// </summary>
    public static bool ContainsLineBreaks(string? value)
        => !string.IsNullOrEmpty(value) && (value.Contains('\r') || value.Contains('\n'));
}
