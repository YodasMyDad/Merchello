namespace Merchello.Core.DataSync.Models;

/// <summary>
/// The outcome of reading a number from an import file.
/// </summary>
/// <param name="Value">The number, or null when the text is not a number.</param>
/// <param name="IsAmbiguous">True when the text could also be read as a different number, such as "1,250".</param>
public readonly record struct DataSyncParsedNumber(decimal? Value, bool IsAmbiguous)
{
    public bool IsValid => Value.HasValue;
}
