namespace Merchello.Core.Accounting.Services.Parameters;

public class AssignCustomOrderStatusParameters
{
    public required Guid OrderId { get; init; }
    public Guid? CustomOrderStatusId { get; init; }
    public string? CustomOrderStatusAlias { get; init; }
    public string? Reason { get; init; }
    public bool SyncMappedOrderStatus { get; init; }
}
