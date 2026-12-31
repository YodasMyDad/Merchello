using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;

namespace Merchello.Services;

/// <summary>
/// Turns what a gateway needs from the shopper, such as a 3D Secure challenge, into the answer checkout sends to the page.
/// </summary>
internal static class PaymentActionMapper
{
    internal static PaymentActionRequiredDto ToDto(PaymentActionRequired action)
    {
        var challengeData = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in action.ChallengeData ?? [])
        {
            challengeData.TryAdd(name, value); // Gateways may send names that differ only in case. The first one counts.
        }

        if (!string.IsNullOrWhiteSpace(action.ChallengeUrl))
        {
            challengeData.TryAdd("url", action.ChallengeUrl);
            challengeData.TryAdd("challengeUrl", action.ChallengeUrl);
        }

        return new PaymentActionRequiredDto
        {
            Type = action.Type,
            RedirectUrl = action.RedirectUrl,
            ChallengeUrl = action.ChallengeUrl,
            ChallengeData = challengeData,
            ClientSecret = action.ClientSecret
        };
    }
}
