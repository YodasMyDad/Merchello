namespace Merchello.Core.Customers.Models;

/// <summary>
/// Strategy for combining internal merchant <c>Notes</c> during customer merge.
/// </summary>
public enum MergeNotesStrategy
{
    /// <summary>
    /// Appends the source customer's notes beneath the target customer's notes.
    /// </summary>
    AppendSource = 0,

    /// <summary>
    /// Keeps only the target customer's notes.
    /// </summary>
    KeepTarget = 1,

    /// <summary>
    /// Replaces target notes with the source customer's notes.
    /// </summary>
    TakeSource = 2
}
