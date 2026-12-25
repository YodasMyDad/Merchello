using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Email;
using Merchello.Core.Email.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Email.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The order e-mails and the invoice documents list what was paid as the order page does, and ask only for what is still due.
/// </summary>
[Collection("Integration Tests")]
public class PaymentsOnEmailsAndInvoicesTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    /// <summary>The payments of an order of £100 (a refund is negative), and the rows that must follow the total.</summary>
    public static TheoryData<string, string> Orders() => new()
    {
        { "gift 40, card 60", "Store credit -£40.00, Card -£60.00" },
        { "gift 40, authorized 60", "Store credit -£40.00, Card -£60.00" },
        { "gift 40", "Store credit -£40.00, Remaining due £60.00" },
        { "gift 100", "Store credit -£100.00" },
        { "card 30", "Card -£30.00, Remaining due £70.00" },
        { "card 100", "" },
        { "", "" },
        { "gift 40, card 60, refund -15", "Store credit -£40.00, Card -£60.00, Refunded £15.00" },
        // Given back while nothing was due, and an item was added later
        { "gift 40, card 40, goodwill -15", "Store credit -£40.00, Card -£40.00, Remaining due £20.00" }
    };

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task RowsBelowTheTotal(string payments, string expected)
    {
        var invoice = await CreateInvoiceAsync(payments);

        ReadTable(Render(CreateMjmlHelper().OrderSummary(invoice))).ShouldBe(expected);

        var (pdfService, drawn) = RecordingPdfService.Create(fixture.GetService<IPdfService>());
        var renderer = ActivatorUtilities.CreateInstance<PdfOrderDocumentRenderer>(fixture.GetService<IServiceProvider>(), pdfService);
        (await renderer.RenderInvoicePdfAsync(invoice.Id)).ShouldNotBeNull();
        ReadDrawn(drawn).ShouldBe(expected);

        (await fixture.GetService<IDocumentTemplateService>().CreateAsync(new CreateDocumentTemplateParameters
        {
            Alias = "own-html",
            Name = "Own HTML",
            TemplateType = DocumentTemplateType.Print,
            EntityType = DocumentEntityType.Invoice,
            OutputFormat = DocumentOutputFormat.Html,
            TemplateContent = "{{block:totals}}"
        })).Success.ShouldBeTrue();
        var html = await fixture.GetService<IOrderDocumentRenderer>().RenderInvoicePdfAsync(invoice.Id, "own-html");
        ReadTable(Encoding.UTF8.GetString(html.ShouldNotBeNull().Content)).ShouldBe(expected);
    }

    private async Task<Invoice> CreateInvoiceAsync(string payments)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var builder = fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        var minute = 0;
        foreach (var part in payments.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split(' ')))
        {
            var isGiftCard = part[0] == "gift";
            var payment = builder.CreatePayment(invoice, decimal.Parse(part[1]), paymentMethod: isGiftCard ? "Store credit" : "Card");
            payment.PaymentProviderAlias = isGiftCard ? Constants.PaymentProviders.Aliases.GiftCard : "gateway";
            payment.PaymentSuccess = true;
            payment.PaymentType = part[0] is "refund" or "goodwill" ? PaymentType.PartialRefund : PaymentType.Payment;
            payment.CaptureStatus = part[0] == "authorized" ? PaymentCaptureStatus.Authorized : PaymentCaptureStatus.Captured;
            payment.AuthorizedAmount = part[0] == "authorized" ? payment.Amount : null;
            payment.RefundNotOwed = part[0] == "goodwill" ? Math.Abs(payment.Amount) : null;
            payment.DateCreated = DateTime.UtcNow.AddMinutes(minute++);
        }

        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        await using var db = fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(i => i.Payments).Include(i => i.Orders)!.ThenInclude(o => o.LineItems).SingleAsync(i => i.Id == invoice.Id);
    }

    /// <summary>The rows of a table below its total, as "name amount".</summary>
    private static string ReadTable(string html)
    {
        var rows = Regex.Matches(html, "<tr.*?</tr>", RegexOptions.Singleline)
            .Select(row => Regex.Matches(row.Value, "<td.*?</td>", RegexOptions.Singleline)
                .Select(cell => WebUtility.HtmlDecode(Regex.Replace(cell.Value, "<[^>]+>", string.Empty)).Trim())
                .ToArray())
            .ToList();
        var total = rows.FindIndex(row => row[0] == "Total");
        total.ShouldBeGreaterThanOrEqualTo(0);
        return string.Join(", ", rows.Skip(total + 1).Select(row => $"{row[0]} {row[1].Replace(" GBP", string.Empty)}"));
    }

    private static string ReadDrawn(List<string> drawn)
    {
        var total = drawn.IndexOf("Total:");
        total.ShouldBeGreaterThanOrEqualTo(0);
        return string.Join(", ", drawn.Skip(total + 2).Chunk(2)
            .TakeWhile(row => row.Length == 2 && row[0].EndsWith(':') && row[1].Contains('£'))
            .Select(row => $"{row[0].TrimEnd(':')} {row[1].Replace(" GBP", string.Empty)}"));
    }

    private MjmlHelper CreateMjmlHelper()
    {
        var services = new ServiceCollection()
            .AddSingleton(fixture.GetService<ICurrencyService>())
            .AddSingleton(fixture.GetService<IPaymentService>())
            .AddSingleton<IOptions<MerchelloSettings>>(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }))
            .AddSingleton<IOptions<EmailSettings>>(Options.Create(new EmailSettings()))
            .BuildServiceProvider();
        var html = new Mock<IHtmlHelper>();
        html.SetupGet(h => h.ViewContext).Returns(new ViewContext { HttpContext = new DefaultHttpContext { RequestServices = services } });
        return new MjmlHelper(html.Object);
    }

    private static string Render(Microsoft.AspNetCore.Html.IHtmlContent content)
    {
        using var writer = new StringWriter();
        content.WriteTo(writer, HtmlEncoder.Default);
        return writer.ToString();
    }
}
