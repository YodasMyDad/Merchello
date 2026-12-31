namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// Something about a proposed value that a reviewer can easily miss (hidden characters, look-alike
/// addresses, extra recipients). The text shown to people is localised in the Backoffice by <see cref="Code"/>.
/// </summary>
public sealed class McpProposalAlert
{
    /// <summary>The value contains characters that are not visible on screen.</summary>
    public const string InvisibleCharacters = "invisibleCharacters";

    /// <summary>The value contains letters that look like other letters, for example in an address.</summary>
    public const string LookalikeCharacters = "lookalikeCharacters";

    /// <summary>The value adds an email address that the old value did not contain.</summary>
    public const string NewEmailAddress = "newEmailAddress";

    /// <summary>The value is long, so the reviewer has to read on.</summary>
    public const string LongValue = "longValue";

    /// <summary>The value has many lines, so its end can be far below what the reviewer sees first.</summary>
    public const string ManyLines = "manyLines";

    public required string Code { get; init; }

    /// <summary>
    /// The characters, words or addresses the alert is about. Untrusted text: escape it.
    /// </summary>
    public string? Detail { get; init; }
}
