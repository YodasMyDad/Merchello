namespace Merchello.Tests.Customers;

/// <summary>
/// One place in the product source that puts a value in a string-to-object dictionary.
/// </summary>
internal sealed record ExtendedDataWrite(string File, int Line, string Target, string Key, bool IsConstantKey);
