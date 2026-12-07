using Merchello.Core.Auditing.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Auditing.Factories;

/// <summary>
/// Factory for creating <see cref="AuditTrailEntry"/> records.
/// </summary>
public class AuditTrailEntryFactory
{
    public AuditTrailEntry Create(CreateAuditTrailEntryParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        return new AuditTrailEntry
        {
            Id = GuidExtensions.NewSequentialGuid,
            EntityType = parameters.EntityType,
            EntityId = parameters.EntityId,
            EntityReference = parameters.EntityReference,
            Action = parameters.Action,
            ActionDescription = parameters.ActionDescription,
            UserId = parameters.UserId,
            UserName = parameters.UserName,
            UserEmail = parameters.UserEmail,
            Source = parameters.Source,
            DateCreated = DateTime.UtcNow,
            ExtendedData = parameters.ExtendedData != null
                ? new Dictionary<string, object>(parameters.ExtendedData)
                : []
        };
    }
}
