using Merchello.Controllers;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Controllers;

/// <summary>
/// Who may restore a basket with the obsolete <c>GET</c>: the shop's own script or server, nobody who opens or previews
/// the address, and no script of another site.
/// </summary>
public class RecoveryLinkGetRequestTests
{
    [Theory]
    // Servers and older browsers
    [InlineData("", true)]
    [InlineData("Accept: application/json", true)]
    [InlineData("Accept: */*", true)]
    [InlineData("Accept: text/html,application/xhtml+xml,*/*;q=0.8", false)]
    // fetch() and XMLHttpRequest
    [InlineData("Sec-Fetch-Dest: empty|Accept: */*", true)]
    [InlineData("Sec-Fetch-Dest: empty|Accept: text/html", true)]
    // What a browser opens by itself
    [InlineData("Sec-Fetch-Dest: document|Accept: */*", false)]
    [InlineData("Sec-Fetch-Dest: iframe", false)]
    [InlineData("Sec-Fetch-Dest: image", false)]
    [InlineData("Sec-Fetch-Dest: script", false)]
    [InlineData("Sec-Fetch-Dest: empty|Sec-Purpose: prefetch", false)]
    [InlineData("Sec-Fetch-Dest: empty|Sec-Purpose: prefetch;prerender", false)]
    [InlineData("Purpose: prefetch", false)]
    [InlineData("X-Purpose: preview", false)]
    [InlineData("X-Moz: prefetch", false)]
    public void OnlyAScriptOrAServer_Restores(string headers, bool expected) =>
        RecoveryLinkGetRequest.IsFromScriptOrServer(CreateContext(headers).Request).ShouldBe(expected);

    [Theory]
    [InlineData("", true)]
    [InlineData("Sec-Fetch-Site: same-origin", true)]
    // The shop's own proxy passes the address of the page on, which is not the address of this host
    [InlineData("Sec-Fetch-Site: same-origin|Referer: https://preview.example.net/recover-cart/x", true)]
    // A separate address: the store's Website URL, or allowed by the CORS policy with credentials
    [InlineData("Sec-Fetch-Site: same-site|Origin: https://shop.example.com", true)]
    [InlineData("Sec-Fetch-Site: cross-site|Origin: https://spa.example.org", true)]
    [InlineData("Origin: https://spa.example.org", true)]
    [InlineData("Sec-Fetch-Site: cross-site|Origin: https://evil.example", false)]
    [InlineData("Origin: https://evil.example", false)]
    [InlineData("Sec-Fetch-Site: cross-site|Origin: null", false)]
    [InlineData("Sec-Fetch-Site: cross-site", false)]
    [InlineData("Referer: https://evil.example/page", false)]
    public async Task AScriptOfAnotherSite_IsRefused(string headers, bool isAllowed)
    {
        var settings = new Mock<IMerchelloStoreSettingsService>();
        settings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloStoreRuntimeSettings
        {
            Merchello = new MerchelloSettings { Store = new StoreSettings { WebsiteUrl = "https://shop.example.com" } }
        });
        var policies = new Mock<ICorsPolicyProvider>();
        policies.Setup(p => p.GetPolicyAsync(It.IsAny<HttpContext>(), null))
            .ReturnsAsync(new CorsPolicyBuilder("https://spa.example.org").AllowCredentials().Build());

        var refusal = await RecoveryLinkGetRequest.ValidateOriginAsync(
            CreateContext(headers), settings.Object, policies.Object, CancellationToken.None);

        if (isAllowed)
        {
            refusal.ShouldBeNull();
        }
        else
        {
            refusal.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        }
    }

    private static HttpContext CreateContext(string headers)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("api.example.com");
        foreach (var header in headers.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = header.Split(": ", 2);
            context.Request.Headers[parts[0]] = parts[1];
        }

        return context;
    }
}
