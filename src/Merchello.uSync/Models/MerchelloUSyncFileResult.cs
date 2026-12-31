using Merchello.Core.ConfigSync.Dtos;

namespace Merchello.uSync.Models;

/// <summary>
/// What happened to one Merchello config file in a report or import run.
/// </summary>
public class MerchelloUSyncFileResult
{
    /// <summary>File name without the folder, for example <c>default.json</c>.</summary>
    public required string FileName { get; init; }

    /// <summary>Store the file belongs to. Null when the file could not be read.</summary>
    public string? StoreKey { get; set; }

    /// <summary>Changes that were made, or that an import would make. Null when the file was refused.</summary>
    public ConfigSyncDiffResultDto? Diff { get; set; }

    /// <summary>Why the file was refused and what to do about it. Null when the file is fine.</summary>
    public string? Error { get; set; }

    public bool Success => Error is null;

    /// <summary>True when the import changed something, or would change something.</summary>
    public bool HasChanges => Diff is { } diff && diff.CreateCount + diff.UpdateCount > 0;
}
