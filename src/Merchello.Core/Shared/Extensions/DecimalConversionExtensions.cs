using System.Globalization;

namespace Merchello.Core.Shared.Extensions;

/// <summary>
/// Converts boxed CLR values (including <see cref="double"/> and <see cref="float"/>) to
/// <see cref="decimal"/> using round-trip decimal formatting (<c>G15</c>/<c>G7</c>) so .NET 11's
/// exact binary-to-decimal casts do not introduce floating-point tail artifacts (e.g. <c>1.65d</c>).
/// </summary>
public static class DecimalConversionExtensions
{
    public static bool TryConvertToDecimal(object? value, out decimal result)
    {
        result = 0m;
        value = value.UnwrapJsonElement();
        if (value is null)
        {
            return false;
        }

        switch (value)
        {
            case decimal d:
                result = d;
                return true;
            case int i:
                result = i;
                return true;
            case long l:
                result = l;
                return true;
            case short s:
                result = s;
                return true;
            case byte b:
                result = b;
                return true;
            case uint ui:
                result = ui;
                return true;
            case ulong ul:
                result = ul;
                return true;
            case double dbl:
                return TryFromDouble(dbl, out result);
            case float f:
                return TryFromFloat(f, out result);
            case string str:
                return decimal.TryParse(str, NumberStyles.Number, CultureInfo.InvariantCulture, out result);
            default:
                return decimal.TryParse(
                    Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Number,
                    CultureInfo.InvariantCulture,
                    out result);
        }
    }

    public static bool TryFromDouble(double value, out decimal result)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            result = 0m;
            return false;
        }

        return decimal.TryParse(
            value.ToString("G15", CultureInfo.InvariantCulture),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out result);
    }

    public static bool TryFromFloat(float value, out decimal result)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            result = 0m;
            return false;
        }

        return decimal.TryParse(
            value.ToString("G7", CultureInfo.InvariantCulture),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out result);
    }
}
