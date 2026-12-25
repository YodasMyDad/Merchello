using Merchello.Core.Shared.Models;

namespace Merchello.Core.Mcp.Proposals;

/// <summary>
/// The steps in which a proposal is saved, and how far it got. A handler that saves more than once adds every step
/// before it runs them, so the person can be told exactly what was saved and what was not when it stops halfway.
/// </summary>
internal sealed class McpProposalProgress
{
    private const int MaxNames = 10;

    private readonly List<(string Name, Func<Task<CrudResult<object>?>> Save)> _steps = [];
    private int _saved;
    private string? _unknownProgress;
    private (IReadOnlyList<string> Saved, IReadOnlyList<string> NotSaved)? _found;

    /// <summary>
    /// Whether a failure can have left something behind.
    /// </summary>
    public bool MayBePartlySaved => _saved > 0 || _unknownProgress != null || _found?.Saved.Count > 0;

    /// <summary>
    /// Set by a handler that waits before it does anything. When the request is cancelled in that time, the proposal can
    /// be approved again.
    /// </summary>
    public bool IsNothingStarted { get; set; }

    /// <summary>
    /// What to tell when no step was saved. For a service that still leaves a trace of a failed attempt.
    /// </summary>
    public string NothingSavedText { get; set; } = "Nothing was saved.";

    /// <summary>
    /// For a service that saves several times by itself and does not say how far it got.
    /// </summary>
    public void SetUnknown(string text)
    {
        IsNothingStarted = false;
        _unknownProgress = text;
    }

    /// <summary>
    /// For a service that does not say how far it got, when the handler has looked up afterwards what is there.
    /// </summary>
    public void SetFound(IReadOnlyList<string> saved, IReadOnlyList<string> notSaved)
    {
        _unknownProgress = null;
        _found = (saved, notSaved);
    }

    /// <summary>
    /// For an action that turned out to have done nothing after all.
    /// </summary>
    public void SetCertain(string nothingSavedText)
    {
        _unknownProgress = null;
        NothingSavedText = nothingSavedText;
    }

    /// <summary>
    /// Adds a step. The name has to read well in "These changes were saved: ...".
    /// </summary>
    public void AddStep<T>(string name, string fallbackError, Func<Task<CrudResult<T>>> save, Action<T>? saved = null) =>
        _steps.Add((name, async () =>
        {
            var result = await save();
            if (!result.Success || (saved != null && result.ResultObject == null))
            {
                return McpProposalResult.NotApplied(result, fallbackError);
            }

            saved?.Invoke(result.ResultObject!);
            return null;
        }));

    /// <summary>
    /// Adds a step whose service only says whether it worked.
    /// </summary>
    public void AddStep(string name, string error, Func<Task<bool>> save) =>
        _steps.Add((name, async () => await save() ? null : McpProposalResult.NotApplied(error)));

    /// <summary>
    /// Runs the steps in order. Returns the errors of the step that failed, or null when all are saved.
    /// </summary>
    public async Task<CrudResult<object>?> RunStepsAsync()
    {
        foreach (var step in _steps)
        {
            var failed = await step.Save();
            if (failed != null)
            {
                return failed;
            }

            _saved++;
        }

        return null;
    }

    /// <summary>
    /// What was saved and what was not, for the person and the audit entry.
    /// </summary>
    /// <param name="isCertain">
    /// False when the current step ended with an exception or was cancelled: it may have been saved.
    /// </param>
    public string Describe(bool isCertain)
    {
        const string checkFirst = "Check the records before you ask for a new proposal, so that nothing is created twice.";
        if (_found is { Saved.Count: > 0 } found)
        {
            var known = $"These changes were saved: {Names(found.Saved)}.";
            return found.NotSaved.Count > 0
                ? $"{known}\nThese changes were not saved: {Names(found.NotSaved)}.\n{checkFirst}"
                : $"{known}\n{checkFirst}";
        }

        if (_found != null || (isCertain && !MayBePartlySaved))
        {
            return NothingSavedText;
        }

        if (_steps.Count == 0)
        {
            return $"{_unknownProgress ?? "It is not certain whether the changes were saved."}\n{checkFirst}";
        }

        var lines = new List<string>();
        var open = _steps.Skip(_saved).Select(s => s.Name).ToList();
        if (_saved > 0)
        {
            lines.Add($"These changes were saved: {Names(_steps.Take(_saved).Select(s => s.Name))}.");
        }

        if (!isCertain && open.Count > 0)
        {
            lines.Add($"It is not certain whether this change was saved: {open[0]}.");
            open.RemoveAt(0);
        }

        if (open.Count > 0)
        {
            lines.Add($"These changes were not saved: {Names(open)}.");
        }

        lines.Add(checkFirst);
        return string.Join('\n', lines);
    }

    private static string Names(IEnumerable<string> steps)
    {
        var names = steps.ToList();
        return names.Count <= MaxNames
            ? string.Join("; ", names)
            : $"{string.Join("; ", names.Take(MaxNames))}; and {names.Count - MaxNames} more";
    }
}
