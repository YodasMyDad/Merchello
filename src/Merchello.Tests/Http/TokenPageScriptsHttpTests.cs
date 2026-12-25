using System.Net;
using Merchello.Core;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Tracking tools send the full page address to their reports. A page whose address holds a token that still works may not
/// run the shop's tracking script, or everybody who reads those reports can open the link.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class TokenPageScriptsHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string OwnScript = "/js/own-tracking.js";
    private const string AnalyticsScript = "analytics.js";
    private readonly string _token = $"recovery-{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        site.Services.GetRequiredService<IRateLimiter>().Reset("cart-recovery:unknown"); // All tests come from the same address
        await site.PublishHomePageAsync();
        await SetScriptAsync(OwnScript);
    }

    public Task DisposeAsync() => SetScriptAsync(null);

    [Fact]
    public async Task UnusedReminderLink_RunsNoTracking()
    {
        Basket basket = null!;
        await site.SeedAsync(data =>
        {
            basket = data.CreateBasket();
            basket.LineItems.Add(data.CreateBasketLineItem(data.CreateProduct($"Product {Guid.NewGuid():N}", price: 10m)));
        });
        await SaveAsync(db =>
        {
            db.Baskets.Add(basket);
            db.AbandonedCheckouts.Add(new AbandonedCheckout
            {
                Id = Guid.NewGuid(),
                BasketId = basket.Id,
                Email = "guest@example.com",
                Status = AbandonedCheckoutStatus.Abandoned,
                RecoveryToken = _token,
                RecoveryTokenExpiresUtc = DateTime.UtcNow.AddDays(7)
            });
            return Task.CompletedTask;
        });

        var page = await GetPageAsync($"/checkout/recover/{_token}");

        page.ShouldContain("__RequestVerificationToken", Case.Sensitive, "this is the page with the button");
        ShouldRunNoTracking(page);
    }

    [Theory]
    [InlineData("/checkout/recover/unknown")]
    [InlineData("/checkout/recovery/unsubscribe?token=abc")]
    [InlineData("/marketing/confirm?token=abc")]
    [InlineData("/checkout/return?payment_intent=pi_1&payment_intent_client_secret=pi_1_secret_2")]
    [InlineData("/checkout/order-status/unknown")]
    [InlineData("/checkout/reset-password?token=abc&email=guest@example.com")]
    [InlineData("/account/activate?token=abc&email=guest@example.com")]
    [InlineData("/reviews/submit/unknown")]
    [InlineData("/reviews/unsubscribe?token=abc")]
    [InlineData("/waitlist/unsubscribe?token=abc")]
    [InlineData("/ucp/checkout/unknown")]
    public async Task OtherPageWithAToken_RunsNoTracking(string address) => ShouldRunNoTracking(await GetPageAsync(address));

    [Fact]
    public async Task ConfirmationPage_StillRunsTracking()
    {
        var page = await GetPageAsync($"/checkout/confirmation/{Guid.NewGuid()}");

        page.ShouldContain(OwnScript);
        page.ShouldContain(AnalyticsScript);
    }

    private static void ShouldRunNoTracking(string page)
    {
        page.ShouldContain("</html>");
        page.ShouldNotContain(OwnScript);
        page.ShouldNotContain(AnalyticsScript);
    }

    private async Task<string> GetPageAsync(string address)
    {
        using var client = site.CreateClient();
        using var response = await client.GetAsync(address);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task SetScriptAsync(string? url)
    {
        await SaveAsync(async db =>
        {
            var store = await db.MerchelloStores.FirstOrDefaultAsync(s => s.IsDefault);
            if (store == null)
            {
                db.Add(store = new MerchelloStoreFactory().CreateStore("default", "Shop", "GBP", "GB", isDefault: true));
            }
            else
            {
                db.Entry(store).Property(x => x.Checkout).IsModified = true;
            }

            store.Checkout.CustomScriptUrl = url;
        });
        await using var scope = site.Services.CreateAsyncScope();
        var cache = scope.ServiceProvider.GetRequiredService<ICacheService>();
        await cache.RemoveByTagAsync(Constants.CacheTags.StoreSettings);
        await cache.RemoveByTagAsync(Constants.CacheTags.StoreDirectory);
    }

    private async Task SaveAsync(Func<MerchelloDbContext, Task> change)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        await scope.ExecuteWithContextAsync(async db =>
        {
            await change(db);
            return await db.SaveChangesAsync();
        });
        scope.Complete();
    }
}
