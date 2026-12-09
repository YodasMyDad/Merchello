using Merchello.Core.Markets.Models;

namespace Merchello.Core.Markets.Dtos;

public class PriceListAssignmentDto
{
    public Guid Id { get; set; }
    public PriceListAssignmentType AssignmentType { get; set; }
    public Guid? MarketId { get; set; }
    public Guid? CustomerSegmentId { get; set; }
    public Guid? MemberGroupKey { get; set; }
    public string? MemberGroupName { get; set; }
}
