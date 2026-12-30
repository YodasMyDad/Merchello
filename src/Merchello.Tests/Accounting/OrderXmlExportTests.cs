using System.Text;
using System.Xml.Linq;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// XML has no way to write most control characters, for example the line break that Excel puts in a cell. A customer or an
/// import can have put one into an order.
/// </summary>
public class OrderXmlExportTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public OrderXmlExportTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ControlCharactersInOneOrder_AreLeftOutAndAllOrdersAreExported()
    {
        var data = _fixture.CreateDataBuilder();
        var broken = data.CreateInvoice(customerEmail: "ann\u0001@example.com");
        broken.BillingAddress.Name = "Ann\u000B Smith \uD83D\uDE00 & Sons";
        var line = data.CreateLineItem(data.CreateOrder(broken), name: "Red\u0000 scarf", quantity: 1, amount: 50m);
        line.Sku = "RED\u001F-1";
        var other = data.CreateInvoice(customerEmail: "bob@example.com");
        data.CreateOrder(other);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var document = await _fixture.GetService<IOrderExportRenderer>().RenderExportAsync(
            new RenderOrderExportParameters { InvoiceIds = [broken.Id, other.Id], FormatOverride = DocumentOutputFormat.Xml });

        var orders = XDocument.Parse(Encoding.UTF8.GetString(document.ShouldNotBeNull().Content)).Descendants("Order").ToList();
        orders.Select(o => o.Element("Id")!.Value).ShouldBe([broken.Id.ToString(), other.Id.ToString()], ignoreOrder: true);
        var exported = orders.Single(o => o.Element("Id")!.Value == broken.Id.ToString());
        exported.Element("CustomerName")!.Value.ShouldBe("Ann Smith \uD83D\uDE00 & Sons");
        exported.Element("CustomerEmail")!.Value.ShouldBe("ann@example.com");
        exported.Descendants("Name").Single().Value.ShouldBe("Red scarf");
        exported.Descendants("Sku").Single().Value.ShouldBe("RED-1");
    }
}
