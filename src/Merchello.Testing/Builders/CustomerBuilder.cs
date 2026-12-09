using Merchello.Core.Customers.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Testing.Builders;

/// <summary>
/// Fluent builder for creating <see cref="Customer"/> instances in tests.
/// </summary>
public class CustomerBuilder
{
    private readonly Customer _customer;

    public CustomerBuilder()
    {
        _customer = TestEntityFactory.CreateCustomer();
        _customer.Id = GuidExtensions.NewSequentialGuid;
        _customer.Email = $"customer-{Guid.NewGuid():N}@example.test";
        _customer.FirstName = "Alex";
        _customer.LastName = "Mercer";
        _customer.DateCreated = DateTime.UtcNow;
        _customer.DateUpdated = DateTime.UtcNow;
    }

    public CustomerBuilder WithId(Guid id)
    {
        _customer.Id = id;
        return this;
    }

    public CustomerBuilder WithEmail(string email)
    {
        _customer.Email = email;
        return this;
    }

    public CustomerBuilder WithName(string firstName, string lastName)
    {
        _customer.FirstName = firstName;
        _customer.LastName = lastName;
        return this;
    }

    public CustomerBuilder WithPhone(string? phone)
    {
        _customer.Phone = phone;
        return this;
    }

    public CustomerBuilder WithMemberKey(Guid memberKey)
    {
        _customer.MemberKey = memberKey;
        return this;
    }

    public CustomerBuilder WithTaxExempt(bool taxExempt = true, string? exemptionNumber = null)
    {
        _customer.TaxExempt = taxExempt;
        _customer.TaxExemptionNumber = exemptionNumber;
        return this;
    }

    public CustomerBuilder WithAccountTerms(int paymentTermsDays, decimal? creditLimit = null)
    {
        _customer.HasAccountTerms = true;
        _customer.PaymentTermsDays = paymentTermsDays;
        _customer.CreditLimit = creditLimit;
        return this;
    }

    public CustomerBuilder WithPreferredCulture(string culture)
    {
        _customer.PreferredCulture = culture;
        return this;
    }

    public CustomerBuilder WithExtendedData(string key, object value)
    {
        _customer.ExtendedData[key] = value;
        return this;
    }

    public Customer Build() => _customer;
}
