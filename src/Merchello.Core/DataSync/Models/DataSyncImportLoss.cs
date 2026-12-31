namespace Merchello.Core.DataSync.Models;

/// <summary>
/// One existing value that an import clears, or one existing record that it removes.
/// </summary>
/// <param name="Key">Identifies the record, the field and the old value, without containing them.</param>
/// <param name="Record">What has the value, or what is removed.</param>
/// <param name="Part">One of several values or records that are saved together with <paramref name="Record"/>.</param>
/// <param name="Column">The column header of a cleared value, or null for a removed record.</param>
/// <param name="RemovalKind">The kind of a removed record, or null for a cleared value.</param>
internal sealed record DataSyncImportLoss(string Key, object Record, object? Part, string? Column, DataSyncRemovalKind? RemovalKind)
{
    /// <summary>
    /// True when a person confirmed exactly this loss, so that the import carries it out.
    /// </summary>
    public required bool IsConfirmed { get; set; }

    /// <summary>
    /// True when the import could not save the record after all.
    /// </summary>
    public bool IsNotSaved { get; set; }
}
