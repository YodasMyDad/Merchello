namespace Merchello.Core.Email.Dtos;

/// <summary>
/// Diagnostic status of Umbraco SMTP configuration for sending emails.
/// </summary>
public class EmailSmtpStatusDto
{
    public bool IsConfigured { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? FromAddress { get; set; }
    public string? DeliveryMethod { get; set; }
    public string Message { get; set; } = string.Empty;
}
