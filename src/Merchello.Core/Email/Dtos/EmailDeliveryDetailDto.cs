namespace Merchello.Core.Email.Dtos;

/// <summary>
/// DTO for detailed email outbound delivery inspection including rendered body and headers.
/// </summary>
public class EmailDeliveryDetailDto : EmailDeliveryDto
{
    public string? EmailBody { get; set; }
    public string? Cc { get; set; }
    public string? Bcc { get; set; }
    public string? ReplyTo { get; set; }
    public List<string> AttachmentNames { get; set; } = [];
    public bool IsBodyRedacted { get; set; }

    /// <summary>Recipients, subject and body are hidden because the reader may not read customers.</summary>
    public bool IsCustomerDataHidden { get; set; }
}
