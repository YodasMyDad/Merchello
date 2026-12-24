using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.GiftCards;

/// <summary>
/// SQL Server compares text by its collation, which sees some different addresses as the same.
/// </summary>
[Collection("Integration Tests")]
public class GiftCardRecipientAddressTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("info@strasse.example", "info@straße.example")]
    [InlineData("victim@example.com", "ｖictim@example.com")]
    [InlineData("victim@example.com", "vıctim@example.com")]
    [InlineData("jose@example.com", "josé@example.com")]
    public async Task LookAlikeAddress_DoesNotFindTheCard(string recipient, string attacker)
    {
        fixture.ResetDatabase();
        var service = fixture.GetService<IGiftCardService>();
        (await service.CreateGiftCardAsync(new CreateGiftCardParameters { InitialBalance = 5m, CurrencyCode = "GBP", RecipientEmail = recipient }))
            .Success.ShouldBeTrue();

        (await service.GetGiftCardsForCustomerAsync(Guid.NewGuid(), recipient.ToUpperInvariant())).Count.ShouldBe(1);
        (await service.GetGiftCardsForCustomerAsync(Guid.NewGuid(), attacker)).ShouldBeEmpty();
    }
}
