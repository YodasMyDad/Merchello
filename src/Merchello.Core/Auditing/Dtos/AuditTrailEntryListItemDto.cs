using Merchello.Core.Auditing.Models;

namespace Merchello.Core.Auditing.Dtos;

public class AuditTrailEntryListItemDto
{
    public Guid Id { get; set; }
    public Guid? StoreId { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public string? EntityReference { get; set; }
    public AuditAction Action { get; set; }
    public string ActionLabel { get; set; } = string.Empty;
    public string ActionCssClass { get; set; } = string.Empty;
    public string? ActionDescription { get; set; }
    public string? FieldName { get; set; }
    public int ChangeCount { get; set; }
    public Guid? UserId { get; set; }
    public string? UserName { get; set; }
    public string? UserEmail { get; set; }
    public string? Source { get; set; }
    public Guid? CorrelationId { get; set; }
    public Guid? ParentEntityId { get; set; }
    public string? ParentEntityType { get; set; }
    public DateTime DateCreated { get; set; }
}
