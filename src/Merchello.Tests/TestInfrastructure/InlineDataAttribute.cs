using System.Globalization;
using System.Reflection;
using Xunit.Sdk;

namespace Merchello.Tests;

/// <summary>
/// Takes the place of xUnit's own attribute in every test here. C# cannot write a decimal in an attribute, so
/// <c>14.4</c> is a double, and since .NET 11 a cast makes 14.400000000000000355… of it. A decimal parameter gets
/// the number as it is written.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class InlineDataAttribute(params object?[]? data) : DataAttribute
{
    public override IEnumerable<object?[]> GetData(MethodInfo testMethod)
    {
        var parameters = testMethod.GetParameters();
        yield return [.. (data ?? [null]).Select((value, i) =>
            value is double number && i < parameters.Length && IsDecimal(parameters[i].ParameterType)
                ? decimal.Parse(number.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture)
                : value)];
    }

    private static bool IsDecimal(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(decimal);
}
