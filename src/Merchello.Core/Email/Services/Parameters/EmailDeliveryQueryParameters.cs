using Merchello.Core.Shared.Models.Enums;

namespace Merchello.Core.Email.Services.Parameters;

/// <summary>
/// Query parameters for paginated email delivery logs.
/// </summary>
public class EmailDeliveryQueryParameters
{
    public Guid? ConfigurationId { get; set; }
    public string? Topic { get; set; }
    public OutboundDeliveryStatus? Status { get; set; }
    public List<OutboundDeliveryStatus>? Statuses { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
}
