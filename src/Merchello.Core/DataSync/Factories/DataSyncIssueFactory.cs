using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Factories;

public class DataSyncIssueFactory
{
    public DataSyncIssue Create(
        Guid runId,
        DataSyncIssueSeverity severity,
        DataSyncStage stage,
        string code,
        string message,
        int? rowNumber = null,
        string? entityKey = null,
        string? field = null,
        string? rawValue = null,
        string? suggestedValue = null,
        string? autoFixCode = null)
    {
        return new DataSyncIssue
        {
            Id = GuidExtensions.NewSequentialGuid,
            RunId = runId,
            Severity = severity,
            Stage = stage,
            Code = code,
            Message = Truncate(message, 2000) ?? string.Empty,
            RowNumber = rowNumber,
            EntityKey = Truncate(entityKey, 300),
            Field = Truncate(field, 200),
            RawValue = Truncate(rawValue, 1000),
            SuggestedValue = Truncate(suggestedValue, 1000),
            AutoFixCode = Truncate(autoFixCode, 100),
            DateCreatedUtc = DateTime.UtcNow
        };
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
