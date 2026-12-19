namespace Merchello.Core.Customers.Services.Parameters;

/// <summary>
/// Parameters for redeeming a signed single-use customer account activation token.
/// </summary>
public class CompleteAccountActivationParameters
{
    public string Token { get; set; } = string.Empty;
    public string NewPassword { get; set; } = string.Empty;
    public bool SignIn { get; set; } = true;
}
