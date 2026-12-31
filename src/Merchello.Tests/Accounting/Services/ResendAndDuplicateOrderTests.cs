using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

[Collection("Integration Tests")]
public class ResendAndDuplicateOrderTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ResendAndDuplicateOrderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task ClosingThePageAfterTheFirstEmail_StillQueuesTheOthersAndTheNote()
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        builder.CreateLineItem(builder.CreateOrder(invoice), name: "Coat", quantity: 1, amount: 100m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        using var request = new CancellationTokenSource();
        List<string> queued = [];
        var emails = new Mock<IEmailService>();
        emails.Setup(e => e.QueueDeliveryAsync(It.IsAny<EmailConfiguration>(), It.IsAny<InvoiceSavedNotification>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EmailConfiguration email, InvoiceSavedNotification _, Guid? _, string? _, string? _, bool _, CancellationToken ct) =>
            {
                ct.ThrowIfCancellationRequested();
                queued.Add(email.Name);
                request.Cancel();
                return new OutboundDelivery { Id = Guid.NewGuid(), Status = OutboundDeliveryStatus.Succeeded };
            });
        var configurations = new Mock<IEmailConfigurationService>();
        configurations.Setup(c => c.GetEnabledByTopicAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([CreateEmail("Confirmation"), CreateEmail("Terms"), CreateEmail("Care guide")]);
        var service = ActivatorUtilities.CreateInstance<OrderOpsService>(_fixture.GetService<IServiceProvider>(), emails.Object, configurations.Object);

        var result = await service.ResendOrderEmailAsync(new ResendOrderEmailParameters { InvoiceId = invoice.Id, AuthorName = "Staff" }, request.Token);

        result.Success.ShouldBeTrue();
        queued.ShouldBe(["Confirmation", "Terms", "Care guide"]);
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).Notes!.ShouldContain(n => n.Author == "Staff");

        static EmailConfiguration CreateEmail(string name) => new() { Name = name, ToExpression = "{{invoice.billingAddress.email}}" };
    }

    [Fact]
    public async Task DuplicatingAPersonalisedOrder_WarnsThatTheDetailsWereNotCopied()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        var shipping = builder.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var personalised = builder.CreateInvoice(total: 100m);
        var order = builder.CreateOrder(personalised, warehouse, shipping, OrderStatus.Completed);
        builder.CreateLineItem(order, name: "Engraved ring", quantity: 1, amount: 80m)
            .SetCustomProperties(new Dictionary<string, string> { ["Engraving"] = "Forever" });
        builder.CreateLineItem(order, name: "Plain box", quantity: 1, amount: 20m);
        var plain = builder.CreateInvoice(total: 20m);
        builder.CreateLineItem(builder.CreateOrder(plain, warehouse, shipping, OrderStatus.Completed), name: "Plain box", quantity: 1, amount: 20m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var warning = (await DuplicateAsync(personalised)).ShouldHaveSingleItem();
        warning.ShouldContain("Engraved ring");
        warning.ShouldNotContain("Plain box");
        warning.ShouldContain(personalised.InvoiceNumber);
        (await DuplicateAsync(plain)).ShouldBeEmpty();

        async Task<List<string>> DuplicateAsync(Invoice invoice)
        {
            var result = await _fixture.GetService<IOrderOpsService>().DuplicateOrderToDraftAsync(
                new DuplicateOrderToDraftParameters { InvoiceId = invoice.Id, AuthorName = "Staff" });
            result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
            return result.Messages.Select(m => m.Message ?? "").Where(m => m.Contains("not copied")).ToList();
        }
    }
}
