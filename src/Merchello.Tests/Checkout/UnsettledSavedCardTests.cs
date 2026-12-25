using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.Payments.Providers;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The answer to a saved card payment is lost, and the shopper retries after changing the postcode. Checkout has made a
/// new invoice by then, so Stripe refuses the key. The first payment may have been charged, so it must be found or
/// settled by staff before anything else is charged.
/// </summary>
[Collection("Integration Tests")]
public class UnsettledSavedCardTests : IClassFixture<ServiceTestFixture>
{
    private const string NewPostcode = "SW1A 2AA";

    private readonly CheckoutPaymentTestDriver _shopper;
    private readonly SavedCardTestDriver _savedCards;
    private readonly FakeStripeApi _stripe = new();
    private readonly ICheckoutInvoiceService _holds;
    private readonly string _key = NewKey();

    public UnsettledSavedCardTests(ServiceTestFixture fixture)
    {
        _shopper = new CheckoutPaymentTestDriver(fixture);
        _savedCards = new SavedCardTestDriver(fixture, _shopper, _stripe.CreateProviderAsync().GetAwaiter().GetResult());
        _holds = (ICheckoutInvoiceService)_shopper.Invoices;
    }

    [Fact]
    public async Task Retry_FirstPaymentWentThrough_IsRecordedOnTheNewInvoiceAndNotChargedAgain()
    {
        var card = await _savedCards.StartAsync();
        var firstInvoiceId = await LoseTheAnswerAndChangeThePostcodeAsync(card);

        var retry = await _savedCards.PayAsync(card, _key);

        retry.Success.ShouldBeTrue(retry.ErrorMessage);
        retry.InvoiceId.ShouldNotBe(firstInvoiceId);
        _stripe.PaymentIntents.Count.ShouldBe(1);
        (await _shopper.LoadAsync(retry.InvoiceId)).Payments!.ShouldHaveSingleItem()
            .TransactionId.ShouldBe(_stripe.PaymentIntents[0]["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Retry_FirstPaymentCannotBeFound_NothingCanBeChargedForThisOrder()
    {
        var card = await _savedCards.StartAsync();
        var invoiceId = await EndUnsettledAsync(card);

        await ShouldRefuseEverythingAsync(card);
        await _savedCards.LetTimePassAsync(invoiceId, TimeSpan.FromDays(2));
        await ShouldRefuseEverythingAsync(card);

        _stripe.PaymentIntents.Count.ShouldBe(1);
        (await _shopper.LoadAsync(invoiceId)).Notes
            .ShouldContain(n => !n.VisibleToCustomer && n.Description!.Contains("cancel this invoice", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StaffCancelTheInvoiceAfterChecking_TheOldKeyIsDeclinedAndTheNextPaymentIsCharged()
    {
        var card = await _savedCards.StartAsync();
        var invoiceId = await EndUnsettledAsync(card);
        _stripe.PaymentIntents.Clear();
        await CancelAsync(invoiceId);

        var oldKey = await _savedCards.PayAsync(card, _key);

        // A decline is what makes the page use a new key
        oldKey.Success.ShouldBeFalse();
        oldKey.Status.ShouldBeNull(oldKey.ErrorMessage);
        _stripe.PaymentIntents.ShouldBeEmpty();
        var newKey = await _savedCards.PayAsync(card, NewKey());
        newKey.Success.ShouldBeTrue(newKey.ErrorMessage);
        _stripe.PaymentIntents.Count.ShouldBe(1);
    }

    [Fact]
    public async Task StaffCancelTheInvoiceForAnotherReason_TheKeyIsStillUnsettled()
    {
        var card = await _savedCards.StartAsync();
        _stripe.LosesAnswers = true;
        var first = await _savedCards.PayAsync(card, _key);
        _stripe.LosesAnswers = false;
        _stripe.HidesObjects = true;
        await CancelAsync(first.InvoiceId);
        // The shopper may have been charged, so a cancelled invoice makes them wait like an open one
        (await _holds.GetPaymentHoldAsync(_shopper.BasketId)).ShouldNotBeNull();
        (await _savedCards.PayAsync(card, NewKey())).Success.ShouldBeFalse();
        _stripe.PaymentIntents.Count.ShouldBe(1);
        await _savedCards.LetTimePassAsync(first.InvoiceId, TimeSpan.FromMinutes(20));
        (await _holds.ReleasePaymentHoldAsync(_shopper.BasketId)).ShouldBeNull();

        (await _savedCards.PayAsync(card, _key)).Status.ShouldBe("unconfirmed");
        await ShouldRefuseEverythingAsync(card);
    }

    [Fact]
    public async Task Retry_FirstPaymentFailed_IsADeclineAndTheNextPaymentIsCharged()
    {
        var card = await _savedCards.StartAsync();
        await LoseTheAnswerAndChangeThePostcodeAsync(card);
        _stripe.PaymentIntents[0]["status"] = "requires_payment_method";

        (await _savedCards.PayAsync(card, _key)).Status.ShouldBeNull();
        (await _savedCards.PayAsync(card, NewKey())).Success.ShouldBeTrue();

        _stripe.Charges.Count().ShouldBe(1);
    }

    [Fact]
    public async Task AnotherPaymentOfTheInvoiceFails_TheFirstOneIsStillUnsettled()
    {
        var card = await _savedCards.StartAsync();
        var invoiceId = await EndUnsettledAsync(card);

        await _shopper.Payments.RecordPaymentFailureAsync(new RecordPaymentFailureParameters
        {
            InvoiceId = invoiceId,
            ProviderAlias = SavedCardTestDriver.ProviderAlias,
            TransactionId = "pi_of_an_open_card_form"
        });

        await ShouldRefuseEverythingAsync(card);
    }

    [Fact]
    public async Task Retry_TheWebhookRecordsTheFirstPaymentAtTheSameMoment_IsNoDecline()
    {
        var card = await _savedCards.StartAsync();
        var firstInvoiceId = await LoseTheAnswerAndChangeThePostcodeAsync(card);
        _stripe.OnLookup = async () =>
        {
            _stripe.OnLookup = null;
            var recorded = await _shopper.Payments.RecordPaymentAsync(new RecordPaymentParameters
            {
                InvoiceId = firstInvoiceId,
                ProviderAlias = SavedCardTestDriver.ProviderAlias,
                TransactionId = _stripe.PaymentIntents[0]["id"]!.GetValue<string>(),
                Amount = 100m
            });
            recorded.Success.ShouldBeTrue();
        };

        var retry = await _savedCards.PayAsync(card, _key);

        retry.Success.ShouldBeFalse();
        retry.Status.ShouldBe("unconfirmed", retry.ErrorMessage);
        // The next try finds the order paid
        var next = await _savedCards.PayAsync(card, _key);
        next.Success.ShouldBeTrue(next.ErrorMessage);
        next.InvoiceId.ShouldBe(firstInvoiceId);
        _stripe.PaymentIntents.Count.ShouldBe(1);
    }

    private static string NewKey() => $"pay_{Guid.NewGuid():N}";

    /// <summary>
    /// A new key, another saved card, another card form and another change of the postcode.
    /// </summary>
    private async Task ShouldRefuseEverythingAsync(SavedPaymentMethod card)
    {
        var intents = _stripe.PaymentIntents.Count;
        var hold = (await _holds.ReleasePaymentHoldAsync(_shopper.BasketId)).ShouldNotBeNull();
        hold.CanPayAnotherWay.ShouldBeFalse();
        hold.MessageKey.ShouldBe("checkout.paymentNeedsCheck");
        CheckoutPaymentTestDriver.ShouldBeTranslatable(hold.Message, hold.MessageKey);

        ShouldBeRefused(await _savedCards.PayAsync(card, _key));
        ShouldBeRefused(await _savedCards.PayAsync(card, NewKey()));
        ShouldBeRefused(await _savedCards.PayAsync(await _savedCards.AddCardAsync(), NewKey()));
        var form = await _shopper.OpenPaymentFormAsync();
        form.Success.ShouldBeFalse();
        form.ErrorMessage.ShouldBe(hold.Message);
        await _shopper.SaveAddressAsync($"SW1A {Random.Shared.Next(3, 9)}AA");
        ShouldBeRefused(await _savedCards.PayAsync(card, NewKey()));
        _stripe.PaymentIntents.Count.ShouldBe(intents);

        void ShouldBeRefused(ProcessPaymentResultDto result)
        {
            result.Success.ShouldBeFalse();
            result.ErrorMessage.ShouldBe(hold.Message);
        }
    }

    /// <returns>The invoice Stripe knows the payment by.</returns>
    private async Task<Guid> LoseTheAnswerAndChangeThePostcodeAsync(SavedPaymentMethod card)
    {
        _stripe.LosesAnswers = true;
        var first = await _savedCards.PayAsync(card, _key);
        first.Status.ShouldBe("unconfirmed", first.ErrorMessage);
        _stripe.LosesAnswers = false;
        await _shopper.SaveAddressAsync(NewPostcode);
        await _savedCards.EndTheWaitAsync(first.InvoiceId);
        return first.InvoiceId;
    }

    /// <returns>The invoice of the retry.</returns>
    private async Task<Guid> EndUnsettledAsync(SavedPaymentMethod card)
    {
        await LoseTheAnswerAndChangeThePostcodeAsync(card);
        _stripe.HidesObjects = true;
        var retry = await _savedCards.PayAsync(card, _key);
        retry.Status.ShouldBe("unconfirmed", retry.ErrorMessage);
        return retry.InvoiceId;
    }

    private async Task CancelAsync(Guid invoiceId) =>
        (await _shopper.Invoices.CancelInvoiceAsync(new CancelInvoiceParameters
        {
            InvoiceId = invoiceId,
            Reason = "Not in Stripe",
            AuthorName = "Staff"
        })).Success.ShouldBeTrue();
}
