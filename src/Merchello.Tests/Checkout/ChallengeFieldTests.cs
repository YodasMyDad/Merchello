using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A gateway may send challenge fields whose names differ only in case. The shopper must still get the challenge.
/// </summary>
[Collection("Integration Tests")]
public class ChallengeFieldTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private static readonly PaymentResult Challenge = new()
    {
        Success = false,
        Status = PaymentResultStatus.RequiresAction,
        ActionRequired = new PaymentActionRequired
        {
            Type = "3ds_challenge",
            ChallengeUrl = "https://bank.test/challenge",
            ChallengeData = new Dictionary<string, string?> { ["creq"] = "first", ["cReq"] = "second" }
        }
    };

    private readonly CheckoutPaymentTestDriver _shopper = new(fixture);

    [Fact]
    public async Task NewCard_FieldsThatDifferOnlyInCase_StillShowTheChallenge()
    {
        await _shopper.StartCheckoutAsync();
        var invoice = await _shopper.OpenPaymentFormForInvoiceAsync();
        _shopper.GatewayAnswers(Challenge);

        ShouldShowTheChallenge(await _shopper.SubmitConfirmedPaymentAsync(invoice.Id, "token"));
    }

    [Fact]
    public async Task SavedCard_FieldsThatDifferOnlyInCase_StillShowTheChallenge()
    {
        _shopper.Gateway.SetupGet(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = SavedCardTestDriver.ProviderAlias,
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        _shopper.Gateway
            .Setup(p => p.ChargeVaultedMethodAsync(It.IsAny<ChargeVaultedMethodRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Challenge);
        var savedCards = new SavedCardTestDriver(fixture, _shopper, _shopper.Gateway.Object);
        var card = await savedCards.StartAsync();

        ShouldShowTheChallenge(await savedCards.PayAsync(card, $"pay_{Guid.NewGuid():N}"));
    }

    private static void ShouldShowTheChallenge(ProcessPaymentResultDto result)
    {
        result.Status.ShouldBe("requiresAction", result.ErrorMessage);
        var fields = result.ActionRequired.ShouldNotBeNull().ChallengeData.ShouldNotBeNull();
        fields["creq"].ShouldBe("first");
        fields["url"].ShouldBe("https://bank.test/challenge");
    }
}
