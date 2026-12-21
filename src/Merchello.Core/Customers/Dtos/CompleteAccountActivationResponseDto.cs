namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Storefront response DTO returned when completing customer account activation.
/// </summary>
public class CompleteAccountActivationResponseDto
{
    public bool Success { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? MaskedEmail { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ErrorMessageKey { get; set; }
    public List<string> ValidationErrors { get; set; } = [];
    public string? AccountUrl { get; set; }
}
