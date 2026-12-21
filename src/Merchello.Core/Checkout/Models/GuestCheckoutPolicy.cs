namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Controls whether shoppers can check out as guests or must use a member account.
/// </summary>
public enum GuestCheckoutPolicy
{
    /// <summary>
    /// Shoppers may check out as guests or optionally sign in / create an account (default).
    /// Digital and subscription orders still require an authenticated account.
    /// </summary>
    AllowGuest = 0,

    /// <summary>
    /// All shoppers must sign in or create an account before placing an order.
    /// </summary>
    RequireAccount = 1,

    /// <summary>
    /// Hides optional sign-in and account-creation prompts for standard orders.
    /// Digital and subscription orders still require an authenticated account.
    /// </summary>
    GuestOnly = 2
}
