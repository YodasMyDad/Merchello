using System.Security.Cryptography;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.BackInStock.Factories;

/// <summary>
/// Factory for creating <see cref="BackInStockSubscription"/> entities with cryptographic unsubscribe nonces.
/// </summary>
public class BackInStockSubscriptionFactory
{
    public BackInStockSubscription Create(
        Guid? storeId,
        Guid productRootId,
        Guid productId,
        string email,
        Guid? customerId = null,
        string? culture = null)
    {
        var trimmedEmail = email.Trim();
        return new BackInStockSubscription
        {
            Id = GuidExtensions.NewSequentialGuid,
            StoreId = storeId,
            ProductRootId = productRootId,
            ProductId = productId,
            CustomerId = customerId,
            Email = trimmedEmail,
            NormalizedEmail = trimmedEmail.ToLowerInvariant(),
            Culture = string.IsNullOrWhiteSpace(culture) ? null : culture.Trim(),
            Status = BackInStockSubscriptionStatus.Active,
            UnsubscribeNonce = GenerateNonce(),
            DateCreatedUtc = DateTime.UtcNow
        };
    }

    public static string GenerateNonce()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }
}
