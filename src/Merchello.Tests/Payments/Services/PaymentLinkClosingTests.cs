using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;
using static Merchello.Tests.Payments.Services.PaymentLinkTestDriver;

namespace Merchello.Tests.Payments.Services;

/// <summary>
/// Merchello forgets a payment link only when the gateway has closed it.
/// </summary>
[Collection("Integration Tests")]
public class PaymentLinkClosingTests : IClassFixture<ServiceTestFixture>
{
    private readonly PaymentLinkTestDriver _driver;

    public PaymentLinkClosingTests(ServiceTestFixture fixture)
    {
        fixture.ResetDatabase();
        _driver = new PaymentLinkTestDriver(fixture);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("exception")]
    [InlineData("providerGone")]
    public async Task ALinkThatCannotBeClosed_IsReportedAndKept(string problem)
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await _driver.CreateLinkAsync(invoice));
        _driver.ThrowsOnClose = problem == "exception";
        _driver.IsInstalled = problem != "providerGone";
        if (problem == "refused")
        {
            _driver.Unclosable.Add("link_1");
        }

        var result = await _driver.Links.DeactivatePaymentLinkAsync(invoice.Id);
        await _driver.Links.DeactivatePaymentLinkAsync(invoice.Id);

        result.Success.ShouldBeFalse();
        Text(result).ShouldContain("Link Gateway");
        var info = (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull();
        info.PaymentUrl.ShouldBe("https://pay.example/link_1");
        info.HasActiveLink.ShouldBeTrue();
        info.StillLiveLinks.ShouldHaveSingleItem().LinkId.ShouldBe("link_1");
        (await _driver.ReadAsync(invoice)).Notes.Count(n => n.Description!.Contains("could not be closed")).ShouldBe(1, "a second try adds no second note");
    }

    [Fact]
    public async Task ClosingAgainLater_ForgetsTheLink()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await _driver.CreateLinkAsync(invoice));
        _driver.ThrowsOnClose = true;
        await _driver.Links.DeactivatePaymentLinkAsync(invoice.Id);
        _driver.ThrowsOnClose = false;

        Ok(await _driver.Links.DeactivatePaymentLinkAsync(invoice.Id));

        _driver.Live.ShouldBeEmpty();
        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldBeNull();
        (await _driver.ReadAsync(invoice)).ExtendedData.Keys.ShouldNotContain(k => k.StartsWith("PaymentLink:"));
    }

    [Fact]
    public async Task ReplacingALink_ClosesTheOldOne()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await _driver.CreateLinkAsync(invoice));

        Ok(await _driver.CreateLinkAsync(invoice)).ProviderLinkId.ShouldBe("link_2");

        _driver.Live.ShouldBe(["link_2"]);
    }

    [Fact]
    public async Task ReplacingALinkThatCannotBeClosed_LeavesOneLinkToPayWith()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await _driver.CreateLinkAsync(invoice));
        _driver.Unclosable.Add("link_1");

        var result = await _driver.CreateLinkAsync(invoice);

        result.Success.ShouldBeFalse();
        _driver.Live.ShouldBe(["link_1"]);
        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().PaymentUrl.ShouldBe("https://pay.example/link_1");
    }

    [Fact]
    public async Task ANewLinkThatCannotBeUsedOrClosed_IsShownToStaff()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await _driver.CreateLinkAsync(invoice));
        _driver.Unclosable.UnionWith(["link_1", "link_2"]);

        (await _driver.CreateLinkAsync(invoice)).Success.ShouldBeFalse();

        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull()
            .StillLiveLinks.Select(l => l.LinkId).ShouldBe(["link_1", "link_2"], ignoreOrder: true);
    }

    [Fact]
    public async Task ConfirmingThatALinkIsClosed_NamesThePerson()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await _driver.CreateLinkAsync(invoice));
        _driver.IsInstalled = false;
        await _driver.Links.DeactivatePaymentLinkAsync(invoice.Id);
        var staffId = Guid.NewGuid();

        Ok(await _driver.Confirmations.ConfirmPaymentLinkClosedAsync(new ConfirmPaymentLinkClosedParameters
        {
            InvoiceId = invoice.Id, LinkId = "link_1", StaffId = staffId, StaffName = "Alex"
        }));

        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldBeNull();
        var note = (await _driver.ReadAsync(invoice)).Notes.Single(n => n.AuthorId == staffId);
        note.Description.ShouldNotBeNull().ShouldContain("Alex confirmed");
        note.VisibleToCustomer.ShouldBeFalse();
    }

    [Fact]
    public async Task ConfirmingALinkThatWasNotShown_ChangesNothing()
    {
        var invoice = await _driver.CreateInvoiceAsync();
        Ok(await _driver.CreateLinkAsync(invoice));

        var result = await _driver.Confirmations.ConfirmPaymentLinkClosedAsync(new ConfirmPaymentLinkClosedParameters
        {
            InvoiceId = invoice.Id, LinkId = "link_1", StaffName = "Alex"
        });

        result.Success.ShouldBeFalse("nobody has tried to close it yet");
        (await _driver.Links.GetPaymentLinkForInvoiceAsync(invoice.Id)).ShouldNotBeNull().HasActiveLink.ShouldBeTrue();
    }
}
