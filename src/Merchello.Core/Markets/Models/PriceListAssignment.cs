using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Markets.Models;

/// <summary>
/// Assigns a <see cref="PriceList"/> to a <see cref="Market"/>, <see cref="PriceListAssignmentType.CustomerSegment"/>,
/// or Umbraco <see cref="PriceListAssignmentType.MemberGroup"/>.
/// </summary>
public class PriceListAssignment
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    public Guid PriceListId { get; set; }

    public PriceListAssignmentType AssignmentType { get; set; } = PriceListAssignmentType.Market;

    public Guid? MarketId { get; set; }

    public Guid? CustomerSegmentId { get; set; }

    public Guid? MemberGroupKey { get; set; }

    public string? MemberGroupName { get; set; }

    public PriceList? PriceList { get; set; }
}
