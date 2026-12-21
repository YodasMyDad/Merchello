namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Storefront request DTO for completing customer account activation with a chosen password.
/// </summary>
public class CompleteAccountActivationDto
{
    public string Token { get; set; } = string.Empty;
    public string NewPassword { get; set; } = string.Empty;
}
