using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.GiftCards.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Customers;

/// <summary>
/// The customer page only shows gift cards that were sent to exactly the address of the customer. SQL Server finds "ß" when
/// it is asked for "ss".
/// </summary>
[Collection("Integration Tests")]
public class CustomerProfileGiftCardTests
{
    private readonly ServiceTestFixture _fixture;

    public CustomerProfileGiftCardTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task CardForAnAddressThatOnlyLooksTheSame_IsNotShown()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("strasse@example.com");
        AddCard("Strasse@Example.com", 10m);
        AddCard("straße@example.com", 500m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var detail = await _fixture.GetService<ICustomerProfileService>().GetCustomerDetailAsync(customer.Id);

        detail.ShouldNotBeNull().GiftCards.Count.ShouldBe(1);
        detail.TotalGiftCardBalance.ShouldBe(10m);
    }

    private void AddCard(string recipient, decimal balance) =>
        _fixture.DbContext.GiftCards.Add(new GiftCard
        {
            Id = Guid.NewGuid(),
            Code = $"GC-{Guid.NewGuid():N}"[..16],
            InitialBalance = balance,
            CurrentBalance = balance,
            CurrencyCode = "GBP",
            Status = GiftCardStatus.Active,
            RecipientEmail = recipient
        });
}
