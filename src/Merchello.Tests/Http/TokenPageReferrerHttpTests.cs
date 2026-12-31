using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The next page can read the full address of a page in document.referrer, and its tracking script passes that on. So a page
/// whose address holds a token that still works sends no referrer.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class TokenPageReferrerHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    public Task InitializeAsync() => site.PublishHomePageAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("/checkout/return?payment_intent=pi_1&payment_intent_client_secret=pi_1_secret_2")]
    [InlineData("/checkout/recover/unknown")]
    [InlineData("/checkout/recovery/unsubscribe?token=abc")]
    [InlineData("/marketing/confirm?token=abc")]
    [InlineData("/ucp/checkout/unknown")]
    [InlineData("/checkout/order-status/unknown")]
    [InlineData("/checkout/reset-password?token=abc&email=guest@example.com")]
    [InlineData("/account/activate?token=abc&email=guest@example.com")]
    [InlineData("/reviews/submit/unknown")]
    [InlineData("/reviews/unsubscribe?token=abc")]
    [InlineData("/waitlist/unsubscribe?token=abc")]
    public async Task SendsNoReferrer(string address)
    {
        using var client = site.CreateClient();
        using var response = await client.GetAsync(address);
        var page = await response.Content.ReadAsStringAsync();
        page.ShouldContain("</html>");
        response.Headers.TryGetValues("Referrer-Policy", out var policy).ShouldBeTrue("the next page reads the full address");
        policy.ShouldBe(["no-referrer"]);
    }
}
