namespace Merchello.Core.Customers.Services;

/// <summary>
/// How sure it is that a text holds someone's address.
/// </summary>
internal enum PersonalDataMatch
{
    None,

    /// <summary>
    /// The text can also be read as someone else's address: "_jo@example.com" is Jo in Markdown, or another person. Never
    /// change this. Tell staff.
    /// </summary>
    Possible,

    Certain
}
