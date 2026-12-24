using System.Security.Cryptography;
using System.Text;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.GiftCards.Factories;

/// <summary>
/// Owns all GiftCard and GiftCardTransaction instantiation, CSPRNG code/PIN generation, and constant-time PIN verification.
/// </summary>
public class GiftCardFactory
{
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public string GenerateCode(string prefix = "GC-", int randomLength = 12)
    {
        var normalizedPrefix = string.IsNullOrWhiteSpace(prefix) ? "GC-" : prefix.Trim().ToUpperInvariant();
        var len = Math.Clamp(randomLength, 8, 24);
        Span<char> chars = stackalloc char[len];
        for (var i = 0; i < len; i++)
        {
            chars[i] = CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)];
        }

        return $"{normalizedPrefix}{new string(chars)}";
    }

    public string GeneratePin() =>
        RandomNumberGenerator.GetInt32(1000, 10000).ToString();

    public string NormalizeCode(string code) =>
        string.IsNullOrWhiteSpace(code) ? string.Empty : code.Trim().ToUpperInvariant();

    public string HashPin(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(pin.Trim()),
            salt,
            iterations: 100_000,
            HashAlgorithmName.SHA256,
            outputLength: 32);
        return $"v1:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    public bool VerifyPin(string? providedPin, string? storedPinHash, string? legacyPlainPin)
    {
        var hasStoredPin = !string.IsNullOrWhiteSpace(storedPinHash) || !string.IsNullOrWhiteSpace(legacyPlainPin);
        if (!hasStoredPin)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(providedPin))
        {
            return false;
        }

        var trimmed = providedPin.Trim();
        if (!string.IsNullOrWhiteSpace(storedPinHash))
        {
            var parts = storedPinHash.Split(':');
            if (parts.Length == 3 && parts[0] == "v1")
            {
                try
                {
                    var salt = Convert.FromBase64String(parts[1]);
                    var expectedHash = Convert.FromBase64String(parts[2]);
                    var actualHash = Rfc2898DeriveBytes.Pbkdf2(
                        Encoding.UTF8.GetBytes(trimmed),
                        salt,
                        iterations: 100_000,
                        HashAlgorithmName.SHA256,
                        outputLength: expectedHash.Length);
                    return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
                }
                catch (FormatException)
                {
                    return false;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(legacyPlainPin))
        {
            var a = Encoding.UTF8.GetBytes(trimmed);
            var b = Encoding.UTF8.GetBytes(legacyPlainPin.Trim());
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }

        return false;
    }

    public GiftCard Create(CreateGiftCardParameters parameters, string? code = null, string? pin = null)
    {
        var now = DateTime.UtcNow;
        var resolvedCode = NormalizeCode(string.IsNullOrWhiteSpace(code) ? GenerateCode(parameters.CodePrefix ?? "GC-") : code);
        var rawPin = string.IsNullOrWhiteSpace(pin) ? null : pin.Trim();

        return new GiftCard
        {
            Id = parameters.RequestedId ?? GuidExtensions.NewSequentialGuid,
            Code = resolvedCode,
            Pin = null, // Never store plaintext PIN when PinHash is used
            PinHash = rawPin != null ? HashPin(rawPin) : null,
            ConcurrencyStamp = Guid.NewGuid().ToString("N"),
            CardType = parameters.CardType,
            InitialBalance = parameters.InitialBalance,
            CurrentBalance = parameters.InitialBalance,
            CurrencyCode = string.IsNullOrWhiteSpace(parameters.CurrencyCode)
                ? "USD"
                : parameters.CurrencyCode.Trim().ToUpperInvariant(),
            Status = parameters.ActivateImmediately ? GiftCardStatus.Active : GiftCardStatus.Inactive,
            IsReloadable = parameters.IsReloadable,
            PurchasedByCustomerId = parameters.PurchasedByCustomerId,
            IssuedToCustomerId = parameters.IssuedToCustomerId,
            RecipientEmail = string.IsNullOrWhiteSpace(parameters.RecipientEmail) ? null : parameters.RecipientEmail.Trim(),
            RecipientName = string.IsNullOrWhiteSpace(parameters.RecipientName) ? null : parameters.RecipientName.Trim(),
            PersonalMessage = string.IsNullOrWhiteSpace(parameters.PersonalMessage) ? null : parameters.PersonalMessage.Trim(),
            SourceInvoiceId = parameters.SourceInvoiceId,
            SourceLineItemId = parameters.SourceLineItemId,
            IssuanceIndex = parameters.IssuanceIndex,
            ActivationDate = parameters.ActivateImmediately ? now : parameters.ActivationDate,
            ExpirationDate = parameters.ExpirationDate,
            PhysicalCardNumber = string.IsNullOrWhiteSpace(parameters.PhysicalCardNumber) ? null : parameters.PhysicalCardNumber.Trim(),
            BatchNumber = string.IsNullOrWhiteSpace(parameters.BatchNumber) ? null : parameters.BatchNumber.Trim(),
            DateCreated = now,
            DateUpdated = now,
            ExtendedData = parameters.ExtendedData != null ? new Dictionary<string, object>(parameters.ExtendedData) : []
        };
    }

    public GiftCardTransaction CreateTransaction(
        Guid giftCardId,
        GiftCardTransactionType transactionType,
        decimal amount,
        decimal balanceAfter,
        Guid? invoiceId = null,
        Guid? paymentId = null,
        Guid? returnId = null,
        string? description = null,
        string? transactionReference = null,
        string? performedBy = null)
    {
        return new GiftCardTransaction
        {
            Id = GuidExtensions.NewSequentialGuid,
            GiftCardId = giftCardId,
            TransactionType = transactionType,
            Amount = amount,
            BalanceAfter = balanceAfter,
            InvoiceId = invoiceId,
            PaymentId = paymentId,
            ReturnId = returnId,
            Description = description,
            TransactionReference = transactionReference,
            PerformedBy = performedBy,
            DateCreated = DateTime.UtcNow
        };
    }
}
