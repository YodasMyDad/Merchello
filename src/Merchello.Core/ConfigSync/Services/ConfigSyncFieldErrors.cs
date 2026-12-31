using Merchello.Core.Auditing.Models;

namespace Merchello.Core.ConfigSync.Services;

/// <summary>
/// Passes on the errors of settings that the import changes. A wrong value that the target has already is not the fault of the
/// file, so it does not stand in the way of another change.
/// </summary>
/// <param name="addError">Receives the errors.</param>
/// <param name="changes">What the import changes, or <c>null</c> for something new, of which everything is checked.</param>
internal sealed class ConfigSyncFieldErrors(Action<string> addError, IEnumerable<FieldChange>? changes)
{
    private readonly HashSet<string>? _changed = changes?.Select(c => c.FieldName).ToHashSet(StringComparer.Ordinal);

    public bool IsChanged(params string[] fields) => _changed == null || fields.Any(_changed.Contains);

    /// <param name="message">The error.</param>
    /// <param name="fields">The settings that it is about, named as in <see cref="ConfigSyncFieldDiff"/>.</param>
    public void Add(string message, params string[] fields)
    {
        if (IsChanged(fields))
        {
            addError(message);
        }
    }
}
