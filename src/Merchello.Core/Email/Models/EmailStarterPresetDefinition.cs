namespace Merchello.Core.Email.Models;

/// <summary>
/// Definition of a built-in starter email configuration preset.
/// </summary>
public sealed record EmailStarterPresetDefinition(
    string Name,
    string Topic,
    string TemplatePath,
    string ToExpression,
    string SubjectExpression,
    string Description,
    IReadOnlyList<string>? AttachmentAliases = null);
