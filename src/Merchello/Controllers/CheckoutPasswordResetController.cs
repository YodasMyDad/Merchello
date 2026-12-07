using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Merchello.Controllers;

/// <summary>
/// MVC controller for the password reset page.
/// Renders the reset password form within the checkout experience.
/// Disabled automatically when <see cref="MerchelloSettings.EnableCheckout"/> is false.
/// </summary>
[Route("checkout/reset-password")]
public class CheckoutPasswordResetController(
    ICheckoutMemberService checkoutMemberService,
    IOptions<MerchelloSettings>? merchelloSettings = null) : Controller
{
    /// <summary>
    /// Renders the password reset form.
    /// Validates the token on page load and displays appropriate UI.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Index(
        [FromQuery] string? email,
        [FromQuery] string? token,
        CancellationToken ct)
    {
        if (merchelloSettings?.Value.EnableCheckout == false)
        {
            return NotFound();
        }

        var viewModel = new PasswordResetViewModel
        {
            Email = email ?? "",
            Token = token ?? ""
        };

        // Validate token on page load
        if (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(token))
        {
            var validation = await checkoutMemberService.ValidateResetTokenAsync(email, token, ct);
            viewModel.TokenValid = validation.IsValid;
            viewModel.ErrorMessage = validation.ErrorMessage;
        }
        else
        {
            viewModel.TokenValid = false;
            viewModel.ErrorMessage = "Invalid reset link. Please request a new password reset.";
        }

        return View("Checkout/ResetPassword", viewModel);
    }
}
