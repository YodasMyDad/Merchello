using System.Globalization;
using System.Text.Json;

namespace Merchello.Core.Shared.Extensions;

/// <summary>
/// Extension methods for safely unwrapping System.Text.Json.JsonElement values
/// that arise from deserializing Dictionary&lt;string, object&gt; properties.
/// </summary>
public static class JsonElementExtensions
{
    /// <summary>
    /// If the value is a <see cref="JsonElement"/>, extracts the underlying CLR value.
    /// Otherwise returns the value unchanged.
    /// </summary>
    public static object? UnwrapJsonElement(this object? value)
    {
        if (value is not JsonElement element) return value;
        return element.ValueKind switch
        {
            JsonValueKind.Number => element.GetDecimal(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.GetRawText()
        };
    }

    /// <summary>
    /// Reads a stored number, or 0 when it is not one. Never go through <see cref="object.ToString"/>: it writes 12.5 as
    /// "12,5" on a German page, and the invariant parser then reads 125.
    /// </summary>
    internal static decimal ToDecimalOrZero(this object? value)
    {
        try
        {
            return Convert.ToDecimal(value.UnwrapJsonElement(), CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return 0m;
        }
    }
}
