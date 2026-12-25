namespace Merchello.Core.Settings.Services.Parameters;

/// <summary>
/// Adds a binding (no <see cref="Id"/>), edits it, or removes it (no <see cref="Value"/>).
/// </summary>
public class StoreDomainChange
{
    public Guid? Id { get; init; }

    public StoreDomainInput? Value { get; init; }

    /// <summary>
    /// Null skips the check for changes by others.
    /// </summary>
    public StoreDomainInput? ExpectedValue { get; init; }
}
