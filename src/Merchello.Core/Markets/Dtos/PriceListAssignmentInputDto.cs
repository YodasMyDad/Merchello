using Merchello.Core.Markets.Models;

namespace Merchello.Core.Markets.Dtos;

public class PriceListAssignmentInputDto
{
    public PriceListAssignmentType AssignmentType { get; set; } = PriceListAssignmentType.Market;
    public Guid? MarketId { get; set; }
    public Guid? CustomerSegmentId { get; set; }
    public Guid? MemberGroupKey { get; set; }
    public string? MemberGroupName { get; set; }
}
