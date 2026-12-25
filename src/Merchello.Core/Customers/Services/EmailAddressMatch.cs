namespace Merchello.Core.Customers.Services;

/// <summary>
/// Says whether two email addresses are the same one. Use it wherever an address gives an account or a buyer something.
/// A comparison in the database is not enough: SQL Server compares text by its collation, where jo@straße.example is
/// jo@strasse.example, and that can be the address of somebody else.
/// </summary>
internal static class EmailAddressMatch
{
    /// <summary>
    /// True for the same address, apart from upper and lower case and spaces around it. Two missing addresses do not match.
    /// </summary>
    public static bool IsSame(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) &&
        !string.IsNullOrWhiteSpace(second) &&
        string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);
}
