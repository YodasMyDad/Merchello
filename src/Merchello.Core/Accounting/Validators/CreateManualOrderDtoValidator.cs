using FluentValidation;
using Merchello.Core.Accounting.Dtos;

namespace Merchello.Core.Accounting.Validators;

/// <summary>
/// Validates required fields for creating a manual order.
/// </summary>
public class CreateManualOrderDtoValidator : AbstractValidator<CreateManualOrderDto>
{
    public CreateManualOrderDtoValidator()
    {
        RuleFor(x => x.BillingAddress)
            .NotNull().WithMessage("Billing address is required");

        When(x => x.BillingAddress != null, () =>
        {
            RuleFor(x => x.BillingAddress.Name)
                .NotEmpty().WithMessage("Billing address name is required");

            RuleFor(x => x.BillingAddress.Email)
                .NotEmpty().WithMessage("Billing address email is required")
                .EmailAddress().WithMessage("Billing address email must be a valid email address");

            RuleFor(x => x.BillingAddress.AddressOne)
                .NotEmpty().WithMessage("Billing address line 1 is required");

            RuleFor(x => x.BillingAddress.TownCity)
                .NotEmpty().WithMessage("Billing address town/city is required");

            RuleFor(x => x.BillingAddress.PostalCode)
                .NotEmpty().WithMessage("Billing address postal code is required");

            RuleFor(x => x.BillingAddress.CountryCode)
                .NotEmpty().WithMessage("Billing address country is required");
        });

        When(x => x.ShippingAddress != null, () =>
        {
            RuleFor(x => x.ShippingAddress!.Name)
                .NotEmpty().WithMessage("Shipping address name is required");

            RuleFor(x => x.ShippingAddress!.AddressOne)
                .NotEmpty().WithMessage("Shipping address line 1 is required");

            RuleFor(x => x.ShippingAddress!.TownCity)
                .NotEmpty().WithMessage("Shipping address town/city is required");

            RuleFor(x => x.ShippingAddress!.PostalCode)
                .NotEmpty().WithMessage("Shipping address postal code is required");

            RuleFor(x => x.ShippingAddress!.CountryCode)
                .NotEmpty().WithMessage("Shipping address country is required");
        });

        RuleForEach(x => x.CustomItems).ChildRules(item =>
        {
            item.RuleFor(i => i.Name).NotEmpty().WithMessage("Custom item name is required");
            item.RuleFor(i => i.Price).GreaterThanOrEqualTo(0).WithMessage("Custom item price cannot be negative");
            item.RuleFor(i => i.Cost).GreaterThanOrEqualTo(0).WithMessage("Custom item cost cannot be negative");
            item.RuleFor(i => i.Quantity).GreaterThan(0).WithMessage("Custom item quantity must be at least 1");
        });
    }
}
