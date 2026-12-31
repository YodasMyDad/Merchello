namespace Merchello.Tests.Mcp.Review;

/// <param name="IsOptionalReference">Points at another record that this one can do without, so it is a choice somebody made.</param>
internal sealed record DatabaseValue(string? Text, Type Type, bool IsKey, bool IsOptionalReference = false);
