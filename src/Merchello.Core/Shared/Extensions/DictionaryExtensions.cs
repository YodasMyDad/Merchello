using System.Globalization;
using System.Text.Json;

namespace Merchello.Core.Shared.Extensions;

public static class DictionaryExtensions
{
    public static object? GetDictValue(this Dictionary<string, object> data, string key)
    {
        if (data.TryGetValue(key, out var value))
        {
            return value.UnwrapJsonElement();
        }
        return null;
    }

    /// <summary>
    /// Gets a value from a dict and returns
    /// </summary>
    /// <param name="data"></param>
    /// <param name="key"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static T? GetDictValue<T>(this Dictionary<string, object> data, string key)
    {
        if (data.TryGetValue(key, out var dictValue))
        {
            return ConvertValue<T>(dictValue);
        }
        return default(T);
    }

    private static T? ConvertValue<T>(object? value)
    {
        var unwrapped = value.UnwrapJsonElement();
        if (unwrapped == null)
        {
            return default(T);
        }

        if (unwrapped is T directValue)
        {
            return directValue;
        }

        if (typeof(T) == typeof(string))
        {
            return (T)ReturnAsObject(unwrapped.ToString())!;
        }
        if (typeof(T) == typeof(Guid))
        {
            if (Guid.TryParse(unwrapped.ToString(), out var result))
            {
                return (T)ReturnAsObject(result)!;
            }
            return default(T);
        }
        if (typeof(T) == typeof(decimal))
        {
            var stringValue = unwrapped.ToString();
            if (string.IsNullOrEmpty(stringValue))
            {
                return (T)ReturnAsObject(0M)!;
            }
            return (T)Convert.ChangeType(unwrapped, typeof(T), CultureInfo.InvariantCulture);
        }
        if (typeof(T) == typeof(bool))
        {
            var returnValue = unwrapped.ToBool();
            return (T)ReturnAsObject(returnValue)!;
        }
        if (typeof(T) == typeof(List<int>))
        {
            return (T)StringExtensions.SplitStringUsing<int>(unwrapped.ToString());
        }
        if (typeof(T) == typeof(List<string>))
        {
            var valueString = unwrapped.ToString().RemoveAllLineBreaks();
            return (T)StringExtensions.SplitStringUsing<string>(valueString);
        }
        if (typeof(T) == typeof(List<Guid>))
        {
            return (T)StringExtensions.SplitStringGuid(unwrapped.ToString());
        }

        return (T)Convert.ChangeType(unwrapped, typeof(T), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Returns anything as object
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="s"></param>
    /// <returns></returns>
    private static object? ReturnAsObject<T>(T? s)
    {
        return s;
    }

    /// <summary>
    /// Converts object to dictionary
    /// </summary>
    /// <param name="obj"></param>
    /// <returns></returns>
    public static Dictionary<string, string>? ToDictionary(this object obj)
    {
        var json = JsonSerializer.Serialize(obj);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(json);
    }

    /// <summary>
    /// Gets and converts data stored in Dictionary(string, object), used mainly for extended data
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="extendedData">The dictionary</param>
    /// <param name="key">The key for the data</param>
    /// <returns>T</returns>
    public static T? Get<T>(this Dictionary<string, object> extendedData, string key)
    {
        if (extendedData.TryGetValue(key, out var rawValue))
        {
            if (rawValue is T direct)
            {
                return direct;
            }

            if (rawValue is JsonElement jsonElement)
            {
                if (typeof(T) == typeof(string))
                {
                    var unwrappedStr = jsonElement.UnwrapJsonElement()?.ToString();
                    return (T?)(object?)unwrappedStr;
                }

                if (jsonElement.ValueKind == JsonValueKind.String)
                {
                    var str = jsonElement.GetString();
                    if (!string.IsNullOrWhiteSpace(str))
                    {
                        return JsonSerializer.Deserialize<T>(str);
                    }
                    return default;
                }

                return jsonElement.Deserialize<T>();
            }

            var unwrapped = rawValue.UnwrapJsonElement();
            if (unwrapped is T unwrappedTyped)
            {
                return unwrappedTyped;
            }

            var value = unwrapped?.ToString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return JsonSerializer.Deserialize<T>(value);
            }
        }

        return default;
    }

    public static string? Get(this Dictionary<string, object> extendedData, string key)
    {
        if (extendedData.TryGetValue(key, out var value))
        {
            return value.UnwrapJsonElement()?.ToString();
        }

        return null;
    }

    /// <summary>
    /// Adds or updates an item in the dictionary
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="extendedData"></param>
    /// <param name="key"></param>
    /// <param name="item"></param>
    public static void AddOrUpdate<T>(this Dictionary<string, object> extendedData, string key, T item)
    {
        if (item != null)
        {
            if (extendedData.ContainsKey(key))
            {
                extendedData[key] = item;
            }
            else
            {
                extendedData.Add(key, item);
            }
        }
    }
}
