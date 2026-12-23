using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.GiftCards.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Data;

/// <summary>
/// Code with one branch for SQLite and one for SQL Server that no other test executes. CI runs this class on both
/// databases (<c>MERCHELLO_TEST_DATABASE</c>), so both branches are checked.
/// </summary>
[Collection("Integration Tests")]
public class ProviderSpecificQueryTests
{
    private readonly ServiceTestFixture _fixture;

    public ProviderSpecificQueryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Theory]
    [InlineData("asc")]
    [InlineData("desc")]
    public async Task Outstanding_invoices_are_sorted_by_their_total_in_store_currency(string direction)
    {
        var data = _fixture.CreateDataBuilder();
        AddInvoice("STORE-100", total: 100m);
        AddInvoice("STORE-9.5", total: 9.5m);
        AddInvoice("FOREIGN-60", total: 30m, rate: 2m);
        AddInvoice("REPORTED-1000", total: 5m, totalInStoreCurrency: 1000m);
        await data.SaveChangesAsync();

        var statements = new StatementService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            _fixture.GetService<ICurrencyService>(),
            Mock.Of<IPdfService>(),
            _fixture.GetService<IOptions<MerchelloSettings>>());
        var page = await statements.GetOutstandingInvoicesPagedAsync(new OutstandingInvoicesQueryParameters
        {
            AccountCustomersOnly = false,
            SortBy = "total",
            SortDirection = direction
        });

        string[] ascending = ["STORE-9.5", "FOREIGN-60", "STORE-100", "REPORTED-1000"];
        page.Items.Select(x => x.InvoiceNumber).ShouldBe(direction == "asc" ? ascending : ascending.Reverse());

        void AddInvoice(string number, decimal total, decimal? rate = null, decimal? totalInStoreCurrency = null)
        {
            var invoice = data.CreateInvoice(total: total);
            invoice.InvoiceNumber = number;
            invoice.PricingExchangeRate = rate;
            invoice.TotalInStoreCurrency = totalInStoreCurrency;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abandoned_checkouts_are_sorted_by_total(bool descending)
    {
        decimal[] totals = [100m, 9.5m, 20m];
        var data = _fixture.CreateDataBuilder();
        foreach (var total in totals)
        {
            var basket = data.CreateBasket();
            _fixture.DbContext.Baskets.Add(basket);
            _fixture.DbContext.AbandonedCheckouts.Add(new AbandonedCheckout
            {
                BasketId = basket.Id,
                Status = AbandonedCheckoutStatus.Abandoned,
                DateAbandoned = DateTime.UtcNow,
                BasketTotal = total
            });
        }

        await data.SaveChangesAsync();

        var page = await _fixture.GetService<IAbandonedCheckoutService>().GetPagedAsync(new AbandonedCheckoutQueryParameters
        {
            OrderBy = AbandonedCheckoutOrderBy.Total,
            Descending = descending
        });

        page.Items.Select(x => x.BasketTotal).ShouldBe(descending ? totals.OrderDescending() : totals.Order());
    }

    [Fact]
    public async Task Only_a_gift_card_with_money_left_gets_an_expiry_warning()
    {
        var giftCards = _fixture.GetService<IGiftCardService>();
        var withMoney = await CreateGiftCardAsync();
        var empty = await CreateGiftCardAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            await db.GiftCards.Where(x => x.Id == empty).ExecuteUpdateAsync(x => x.SetProperty(card => card.CurrentBalance, 0m));
        }

        await giftCards.ProcessExpirationsAsync(expiringWarningDays: 7);

        (await WasWarnedAsync(withMoney)).ShouldBeTrue();
        (await WasWarnedAsync(empty)).ShouldBeFalse();

        async Task<Guid> CreateGiftCardAsync() => (await giftCards.CreateGiftCardAsync(new CreateGiftCardParameters
        {
            InitialBalance = 25m,
            CurrencyCode = "USD",
            ActivateImmediately = true,
            ExpirationDate = DateTime.UtcNow.AddDays(3)
        })).ResultObject!.Id;

        async Task<bool> WasWarnedAsync(Guid id)
        {
            await using var db = _fixture.CreateDbContext();
            return (await db.GiftCards.AsNoTracking().SingleAsync(x => x.Id == id)).ExtendedData.ContainsKey("ExpiryWarningSentUtc");
        }
    }

    [Fact]
    public async Task Expired_idempotency_key_can_be_used_again()
    {
        var store = _fixture.GetService<IUcpIdempotencyStore>();
        (await AcquireAsync()).ShouldBe(IdempotencyAcquireOutcome.Acquired);
        (await AcquireAsync()).ShouldBe(IdempotencyAcquireOutcome.InProgress);
        await using (var db = _fixture.CreateDbContext())
        {
            var record = await db.ProtocolIdempotencyRecords.SingleAsync();
            record.ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        (await AcquireAsync()).ShouldBe(IdempotencyAcquireOutcome.Acquired);

        async Task<IdempotencyAcquireOutcome> AcquireAsync() =>
            (await store.AcquireAsync(ProtocolAliases.Ucp, "agent", "POST", "/checkout-sessions", "key", "hash")).Outcome;
    }

    [Fact]
    public async Task Erasing_a_customer_finds_an_address_with_brackets_which_are_a_wildcard_on_sql_server()
    {
        const string email = "sam[1]@example.com";
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer(email);
        var (own, other) = (AddAuditEntry(email), AddAuditEntry("sam1@example.com"));
        var (ownCopy, otherCopy) = (AddEmailWithCopyTo(email), AddEmailWithCopyTo("sam1@example.com"));
        var (ownBasket, otherBasket) = (AddGuestBasket(email), AddGuestBasket("sam1@example.com"));
        await data.SaveChangesAsync();

        var erased = await _fixture.GetService<ICustomerPrivacyService>().EraseCustomerAsync(new EraseCustomerParameters
        {
            CustomerId = customer.Id,
            ConfirmationEmail = email,
            Reason = "Request of the customer"
        });

        erased.Success.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        (await db.AuditTrailEntries.SingleAsync(x => x.Id == own)).IpAddress.ShouldBeNull();
        (await db.AuditTrailEntries.SingleAsync(x => x.Id == other)).IpAddress.ShouldBe("203.0.113.7");
        (await db.OutboundDeliveries.SingleAsync(x => x.Id == ownCopy)).EmailBody.ShouldBeNull();
        (await db.OutboundDeliveries.SingleAsync(x => x.Id == otherCopy)).EmailBody.ShouldBe("Hello");
        (await db.Baskets.AnyAsync(x => x.Id == ownBasket)).ShouldBeFalse();
        (await db.Baskets.AnyAsync(x => x.Id == otherBasket)).ShouldBeTrue();

        Guid AddEmailWithCopyTo(string address)
        {
            var delivery = new OutboundDelivery
            {
                Id = Guid.NewGuid(),
                DeliveryType = OutboundDeliveryType.Email,
                Topic = "custom.contact",
                EmailRecipients = "support@example.com",
                EmailBody = "Hello",
                ExtendedData = new Dictionary<string, object> { ["cc"] = address }
            };
            _fixture.DbContext.OutboundDeliveries.Add(delivery);
            return delivery.Id;
        }

        Guid AddGuestBasket(string address)
        {
            var basket = data.CreateBasket();
            basket.BillingAddress.Email = address;
            _fixture.DbContext.Baskets.Add(basket);
            return basket.Id;
        }
    }

    [Fact]
    public async Task Deleting_a_customer_finds_an_address_with_brackets_in_the_audit_trail()
    {
        const string email = "sam[1]@example.com";
        var data = _fixture.CreateDataBuilder();
        var customer = data.CreateCustomer(email);
        var (own, other) = (AddAuditEntry(email), AddAuditEntry("sam1@example.com"));
        await data.SaveChangesAsync();

        (await _fixture.GetService<ICustomerService>().DeleteAsync(customer.Id)).Success.ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        (await db.AuditTrailEntries.SingleAsync(x => x.Id == own)).ExtendedData["contact"].UnwrapJsonElement().ShouldNotBe(email);
        (await db.AuditTrailEntries.SingleAsync(x => x.Id == other)).ExtendedData["contact"].UnwrapJsonElement().ShouldBe("sam1@example.com");
    }

    private Guid AddAuditEntry(string contact)
    {
        var entry = new AuditTrailEntry
        {
            Id = Guid.NewGuid(),
            EntityType = "Order",
            EntityId = Guid.NewGuid(),
            Action = AuditAction.Updated,
            IpAddress = "203.0.113.7",
            ExtendedData = new Dictionary<string, object> { ["contact"] = contact }
        };
        _fixture.DbContext.AuditTrailEntries.Add(entry);
        return entry.Id;
    }
}
