using System.Collections.Concurrent;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Stripe;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Stripe gives every webhook endpoint its own signing secret: https://docs.stripe.com/webhooks (read 2026-12-24).
/// A shop with two endpoints for one account, or one that replaces its secret, enters them all.
/// </summary>
public class StripeWebhookSecretTests
{
    private const string First = "whsec_first_endpoint";
    private const string Second = "whsec_second_endpoint";
    private const string Payload = """{"id":"evt_1","object":"event","api_version":"2025-01-01","type":"customer.created","data":{"object":{"id":"cus_1","object":"customer"}}}""";

    [Theory]
    [InlineData(First, First)]
    [InlineData("  " + First + "  ", First)]
    [InlineData(First + "," + Second, First)]
    [InlineData(First + "," + Second, Second)]
    [InlineData(" , " + First + " ,, " + Second + " , ", Second)]
    public async Task EventSignedWithAnEnteredSecret_IsAccepted(string setting, string signedWith)
    {
        var provider = await CreateAsync(setting);
        var headers = Sign(signedWith);

        (await provider.ValidateWebhookAsync(Payload, headers)).ShouldBeTrue();
        (await provider.ProcessWebhookAsync(Payload, headers)).Success.ShouldBeTrue();
    }

    [Theory]
    [InlineData(First, Second)]
    [InlineData(First + "," + Second, "whsec_other")]
    [InlineData(First + "," + Second, First + "," + Second)]
    [InlineData(" , ,", "")]
    [InlineData(" , ,", ",")]
    [InlineData("", "")]
    public async Task EventSignedWithAnotherSecret_OrWithoutASecret_IsRefused(string setting, string signedWith)
    {
        var provider = await CreateAsync(setting);
        var headers = Sign(signedWith);

        (await provider.ValidateWebhookAsync(Payload, headers)).ShouldBeFalse();
        (await provider.ProcessWebhookAsync(Payload, headers)).Success.ShouldBeFalse();
    }

    [Fact]
    public async Task OldEvent_IsRefused_ForEverySecret()
    {
        var provider = await CreateAsync(First + "," + Second);
        var tenMinutesAgo = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();

        foreach (var secret in new[] { First, Second })
        {
            var headers = new Dictionary<string, string>
            {
                ["Stripe-Signature"] = EventUtility.GenerateSignatureHeader(Payload, secret, tenMinutesAgo)
            };
            (await provider.ValidateWebhookAsync(Payload, headers)).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task Log_NeverHasASecret()
    {
        var log = new ConcurrentQueue<string>();
        var logger = new RecordingWarningLogger<StripePaymentProvider>(log);
        var provider = await CreateAsync(First + "," + Second, logger);

        await provider.ValidateWebhookAsync(Payload, Sign("whsec_other"));
        await provider.ValidateWebhookAsync(Payload, Sign(Second));

        log.ShouldNotBeEmpty();
        // Stripe's own message has the prefix "whsec_"
        log.ShouldAllBe(e => !e.Contains(First, StringComparison.Ordinal) && !e.Contains(Second, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SeveralSecrets_AreMaskedAndKeptAsOneSecretSetting()
    {
        var provider = await CreateAsync(First);
        var field = (await provider.GetConfigurationFieldsAsync()).Single(f => f.Key == "webhookSecret");
        field.IsSensitive.ShouldBeTrue();
        field.Description!.ShouldContain("comma");

        var stored = new Dictionary<string, string> { ["webhookSecret"] = First + "," + Second };
        var sensitive = ProviderSettingsMaskingHelper.GetSensitiveKeys([field]);
        ProviderSettingsMaskingHelper.MaskSensitiveValues(stored, sensitive)["webhookSecret"]
            .ShouldBe(ProviderSettingsMaskingHelper.SensitiveMask);
        foreach (var submitted in new[] { "", ProviderSettingsMaskingHelper.SensitiveMask })
        {
            ProviderSettingsMaskingHelper.MergeWithExistingSecrets(
                    new Dictionary<string, string> { ["webhookSecret"] = submitted }, stored, sensitive)["webhookSecret"]
                .ShouldBe(First + "," + Second);
        }
    }

    private static async Task<StripePaymentProvider> CreateAsync(string webhookSecret, ILogger<StripePaymentProvider>? logger = null)
    {
        var provider = new StripePaymentProvider(
            new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" })),
            logger ?? NullLogger<StripePaymentProvider>.Instance);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "sk_test_1",
            ["publishableKey"] = "pk_test_1",
            ["webhookSecret"] = webhookSecret
        }));
        return provider;
    }

    private static Dictionary<string, string> Sign(string secret) =>
        new() { ["Stripe-Signature"] = EventUtility.GenerateSignatureHeader(Payload, secret) };
}
