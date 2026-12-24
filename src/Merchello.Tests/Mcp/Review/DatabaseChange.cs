namespace Merchello.Tests.Mcp.Review;

/// <param name="Kind"><c>insert</c>, <c>update</c> or <c>delete</c>.</param>
internal sealed record DatabaseChange(string Table, string Column, string Kind, string? OldText, string? NewText, Type Type, bool IsOptionalReference = false)
{
    /// <summary>In place of a column name: a row that links two records was added or removed.</summary>
    public const string Link = "(link)";

    public override string ToString() => $"{Kind} {Table}.{Column}: '{OldText}' -> '{NewText}'";
}
