using Merchello.Core.ConfigSync.Dtos;

namespace Merchello.Deploy.Models;

/// <summary>
/// Thrown at the end of a package import in which one or more artifacts failed. The other artifacts were processed.
/// </summary>
public class MerchelloDeployImportException(
    IReadOnlyList<string> errors,
    IReadOnlyList<ConfigSyncDiffResultDto> results) : InvalidOperationException(
    $"{errors.Count} of {errors.Count + results.Count} artifacts in the Deploy package failed. {string.Join(" ", errors)}")
{
    /// <summary>One message for every artifact that failed.</summary>
    public IReadOnlyList<string> Errors { get; } = errors;

    /// <summary>Results of the artifacts that succeeded.</summary>
    public IReadOnlyList<ConfigSyncDiffResultDto> Results { get; } = results;
}
