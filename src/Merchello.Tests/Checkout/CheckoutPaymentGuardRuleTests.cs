using System.Security.Claims;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// What a shopper must do before paying, for every combination of settings. The rules themselves are shared with the
/// checkout of an agent.
/// </summary>
public class CheckoutPaymentGuardRuleTests
{
    private const string StepBack = " Please complete the checkout information step first.";

    [Fact]
    public async Task AccountTermsAndRecurringBilling()
    {
        var count = 0;
        List<string> wrong = [];
        foreach (var subscription in new[] { false, true })
        foreach (var signedIn in new[] { false, true })
        foreach (var requireConsent in new[] { false, true })
        foreach (var policy in Enum.GetValues<GuestCheckoutPolicy>())
        foreach (var terms in new OrderTermsSettings?[]
                 {
                     null, new() { ShowCheckbox = true, CheckboxRequired = true },
                     new() { ShowCheckbox = true, CheckboxRequired = false }, new() { ShowCheckbox = false, CheckboxRequired = true }
                 })
        foreach (var acceptedTerms in new bool?[] { null, false, true })
        foreach (var acceptedBilling in new bool?[] { null, false, true })
        foreach (var hasSettings in new[] { false, true })
        {
            var guard = CreateGuard(hasSettings ? new CheckoutSettings { GuestCheckoutPolicy = policy, OrderTerms = terms } : null, signedIn);
            var line = new LineItem { Id = Guid.NewGuid(), LineItemType = LineItemType.Product };
            if (subscription)
            {
                line.ExtendedData[Core.Constants.ExtendedDataKeys.IsSubscription] = true;
            }

            var basket = new Basket { Id = Guid.NewGuid(), LineItems = [line] };

            var actual = await guard.ValidateSubscriptionAndConsentRequirementsAsync(basket, null, acceptedTerms, acceptedBilling, requireConsent);

            var expected = ExpectedStep(subscription, signedIn, requireConsent, hasSettings ? policy : null, hasSettings ? terms : null, acceptedTerms, acceptedBilling);
            count++;
            if (actual != expected)
            {
                wrong.Add($"{subscription} {signedIn} {requireConsent} {policy} {acceptedTerms} {acceptedBilling}: {actual} <> {expected}");
            }
        }

        wrong.ShouldBeEmpty();
        count.ShouldBeGreaterThan(1_000);
    }

    [Fact]
    public void RequiredFields()
    {
        var count = 0;
        List<string> wrong = [];
        foreach (var companyMode in Enum.GetValues<CheckoutFieldRequirement>())
        foreach (var phoneRequired in new[] { false, true })
        foreach (var isPickup in new[] { false, true })
        foreach (var sameAsBilling in new[] { false, true })
        foreach (var country in new[] { "US", "IE", "HK", null })
        for (var filled = 0; filled < 64; filled++)
        {
            var address = new Address
            {
                Email = Fill(filled, 0), Name = Fill(filled, 1), Company = Fill(filled, 2), Phone = Fill(filled, 3),
                AddressOne = Fill(filled, 4), TownCity = Fill(filled, 5), CountryCode = country
            };
            foreach (var postalCode in new[] { null, "10001" })
            {
                address.PostalCode = postalCode;
                var complete = new Address
                {
                    Email = "x", Name = "x", Company = "x", Phone = "x", AddressOne = "x", TownCity = "x", CountryCode = "US", PostalCode = "x"
                };
                foreach (var isShippingChecked in new[] { false, true })
                {
                    var session = new CheckoutSession
                    {
                        BasketId = Guid.NewGuid(),
                        BillingAddress = isShippingChecked ? complete : address,
                        ShippingAddress = isShippingChecked ? address : complete,
                        ShippingSameAsBilling = sameAsBilling,
                        FulfillmentMode = isPickup ? "pickup" : "shipping"
                    };
                    var guard = CreateGuard(new CheckoutSettings { CompanyFieldMode = companyMode, BillingPhoneRequired = phoneRequired }, isSignedIn: false);

                    var (isValid, actual) = guard.ValidateCheckoutSession(session);

                    var expected = ExpectedField(session, phoneRequired, companyMode);
                    count++;
                    if (actual != expected || isValid != (expected == null))
                    {
                        wrong.Add($"{companyMode} {phoneRequired} {isPickup} {sameAsBilling} {country} {filled} {postalCode} {isShippingChecked}: {actual} <> {expected}");
                    }
                }
            }
        }

        wrong.Take(10).ShouldBeEmpty();
        count.ShouldBeGreaterThan(10_000);

        static string? Fill(int filled, int bit) => (filled & (1 << bit)) != 0 ? "x" : null;
    }

    private static CheckoutPaymentGuardService CreateGuard(CheckoutSettings? checkout, bool isSignedIn)
    {
        var settings = new Mock<IMerchelloStoreSettingsService>();
        var runtime = new MerchelloStoreRuntimeSettings { Checkout = checkout ?? new CheckoutSettings() };
        settings.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(runtime);
        settings.Setup(s => s.TryGetCachedRuntimeSettings()).Returns(runtime);
        var members = new Mock<IMemberManager>();
        members.Setup(m => m.IsLoggedIn()).Returns(isSignedIn);
        return new CheckoutPaymentGuardService(
            Mock.Of<IPaymentService>(), Mock.Of<ICheckoutService>(), Mock.Of<ICheckoutSessionService>(), Mock.Of<ICustomerService>(),
            Mock.Of<IPostPurchaseUpsellService>(), Mock.Of<IMediaService>(), new MediaUrlGeneratorCollection(() => []), members.Object,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal() } },
            NullLogger<CheckoutPaymentGuardService>.Instance, storeSettingsService: checkout != null ? settings.Object : null);
    }

    // The two rule lists below are the answers of version 2.14.2, before agents shared the rules.
    private static string? ExpectedStep(
        bool hasSubscriptions, bool isSignedIn, bool requireConsent, GuestCheckoutPolicy? policy, OrderTermsSettings? orderTerms,
        bool? acceptedTerms, bool? acceptedRecurringBilling)
    {
        if (hasSubscriptions)
        {
            if (!isSignedIn) return "An account is required to purchase subscription products. Please sign in or create an account.";
            if (requireConsent && acceptedRecurringBilling != true) return "You must authorize recurring subscription billing to place this order.";
        }

        if (policy == null) return null;
        if (policy == GuestCheckoutPolicy.RequireAccount && !isSignedIn) return "An account is required to place an order. Please sign in or create an account.";
        return requireConsent && orderTerms is { ShowCheckbox: true, CheckboxRequired: true } && acceptedTerms != true
            ? "You must agree to the terms and conditions to place your order."
            : null;
    }

    private static string? ExpectedField(CheckoutSession session, bool phoneRequired, CheckoutFieldRequirement companyMode)
    {
        var needsCompany = companyMode == CheckoutFieldRequirement.Required;
        var billing = session.BillingAddress;
        if (string.IsNullOrWhiteSpace(billing.Email)) return "Email is required." + StepBack;
        if (string.IsNullOrWhiteSpace(billing.Name)) return "Billing name is required." + StepBack;
        if (needsCompany && string.IsNullOrWhiteSpace(billing.Company)) return "Company name is required." + StepBack;
        if (phoneRequired && string.IsNullOrWhiteSpace(billing.Phone)) return "Phone number is required." + StepBack;
        if (string.IsNullOrWhiteSpace(billing.AddressOne)) return "Billing address is required." + StepBack;
        if (string.IsNullOrWhiteSpace(billing.TownCity)) return "Billing city is required." + StepBack;
        if (string.IsNullOrWhiteSpace(billing.CountryCode)) return "Billing country is required." + StepBack;
        if (NeedsPostalCode(billing)) return "Billing postal code is required." + StepBack;
        if (session.ShippingSameAsBilling || session.FulfillmentMode == "pickup") return null;

        var shipping = session.ShippingAddress;
        if (string.IsNullOrWhiteSpace(shipping.Name)) return "Shipping name is required." + StepBack;
        if (needsCompany && string.IsNullOrWhiteSpace(shipping.Company)) return "Shipping company name is required." + StepBack;
        if (string.IsNullOrWhiteSpace(shipping.AddressOne)) return "Shipping address is required." + StepBack;
        if (string.IsNullOrWhiteSpace(shipping.TownCity)) return "Shipping city is required." + StepBack;
        if (string.IsNullOrWhiteSpace(shipping.CountryCode)) return "Shipping country is required." + StepBack;
        return NeedsPostalCode(shipping) ? "Shipping postal code is required." + StepBack : null;
    }

    private static bool NeedsPostalCode(Address address) =>
        !Core.Checkout.Services.CheckoutValidator.PostalCodeOptionalCountries.Contains(address.CountryCode!) &&
        string.IsNullOrWhiteSpace(address.PostalCode);
}
