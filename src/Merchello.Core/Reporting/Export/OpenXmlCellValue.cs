using System.Globalization;

namespace Merchello.Core.Reporting.Export;

internal enum OpenXmlCellKind
{
    Text,
    Currency,
    Integer,
    Percentage,
    Decimal,
    Date
}

internal readonly record struct OpenXmlCellValue(
    OpenXmlCellKind Kind,
    string? TextValue,
    decimal? NumericValue,
    bool IsTotalRow = false)
{
    public static OpenXmlCellValue Text(string? value, bool isTotal = false)
        => new(OpenXmlCellKind.Text, value ?? string.Empty, null, isTotal);

    public static OpenXmlCellValue Currency(decimal value, bool isTotal = false)
        => new(OpenXmlCellKind.Currency, null, value, isTotal);

    public static OpenXmlCellValue Currency(decimal? value, bool isTotal = false)
        => value.HasValue
            ? new(OpenXmlCellKind.Currency, null, value.Value, isTotal)
            : new(OpenXmlCellKind.Text, string.Empty, null, isTotal);

    public static OpenXmlCellValue Integer(int value, bool isTotal = false)
        => new(OpenXmlCellKind.Integer, null, value, isTotal);

    public static OpenXmlCellValue Integer(int? value, bool isTotal = false)
        => value.HasValue
            ? new(OpenXmlCellKind.Integer, null, value.Value, isTotal)
            : new(OpenXmlCellKind.Text, string.Empty, null, isTotal);

    public static OpenXmlCellValue Percentage(decimal value, bool isTotal = false)
        => new(OpenXmlCellKind.Percentage, null, value, isTotal);

    public static OpenXmlCellValue Decimal(decimal? value, bool isTotal = false)
        => value.HasValue
            ? new(OpenXmlCellKind.Decimal, null, value.Value, isTotal)
            : new(OpenXmlCellKind.Text, string.Empty, null, isTotal);

    public static OpenXmlCellValue Date(DateTime? value, bool isTotal = false)
        => new(OpenXmlCellKind.Date, value.HasValue ? value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : string.Empty, null, isTotal);
}
