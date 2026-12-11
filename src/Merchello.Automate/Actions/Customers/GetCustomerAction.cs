using Merchello.Automate.Actions.Base;
using Merchello.Automate.Configuration;
using Merchello.Automate.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Automate.Core.Actions;
using Umbraco.Automate.Core.StepTypes;

namespace Merchello.Automate.Actions.Customers;

[Action(
    MerchelloAutomateConstants.ActionAliases.GetCustomer,
    "Get Customer",
    Description = "Looks up a Merchello customer by ID, email address, or Umbraco Member Key, returning profile, tags, order count, and total spend.",
    Group = MerchelloAutomateConstants.Group,
    Icon = "icon-user",
    RequiredSections = [Merchello.Core.Constants.Sections.Merchello])]
[MerchelloRequiredPermission(MerchelloPermissions.Customers.Read)]
public sealed class GetCustomerAction(
    ActionInfrastructure infrastructure,
    IServiceScopeFactory serviceScopeFactory)
    : MerchelloActionBase<GetCustomerActionSettings, GetCustomerActionOutput>(infrastructure, serviceScopeFactory)
{
    public override IReadOnlyList<StepOutcome> GetOutcomes() =>
    [
        new(MerchelloAutomateConstants.Outcomes.Found, "Found") { IsDefault = true },
        new(MerchelloAutomateConstants.Outcomes.NotFound, "Not Found")
    ];

    public override async Task<ActionResult> ExecuteAsync(
        ActionContext context,
        CancellationToken cancellationToken)
    {
        var settings = context.GetSettings<GetCustomerActionSettings>();
        using var scope = ServiceScopeFactory.CreateScope();
        return await RunInOptionalStoreScopeAsync(scope.ServiceProvider, settings.StoreId, async () =>
        {
            var customerService = scope.ServiceProvider.GetRequiredService<ICustomerService>();
            var segmentService = scope.ServiceProvider.GetService<ICustomerSegmentService>();
            var invoiceService = scope.ServiceProvider.GetService<IInvoiceService>();

            Customer? customer;
            if (string.Equals(settings.LookupBy, "Email", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(settings.Email))
                {
                    return FailValidation("Email is required when LookupBy is Email.");
                }

                customer = await customerService.GetByEmailAsync(settings.Email.Trim(), cancellationToken);
            }
            else if (string.Equals(settings.LookupBy, "MemberKey", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseRequiredGuid(settings.MemberKey, nameof(settings.MemberKey), out var memberKey, out var err))
                {
                    return err!;
                }

                customer = await customerService.GetByMemberKeyAsync(memberKey, cancellationToken);
            }
            else
            {
                if (!TryParseRequiredGuid(settings.CustomerId, nameof(settings.CustomerId), out var customerId, out var err))
                {
                    return err!;
                }

                customer = await customerService.GetByIdAsync(customerId, cancellationToken);
            }

            if (customer is null || customer.IsAnonymized)
            {
                context.LogInfo("Customer was not found (or has been GDPR anonymized).");
                return SuccessWithOutcome(
                    MerchelloAutomateConstants.Outcomes.NotFound,
                    new GetCustomerActionOutput { Found = false });
            }

            var tags = await customerService.GetCustomerTagsAsync(customer.Id, cancellationToken);
            var orderCount = invoiceService is not null && !string.IsNullOrWhiteSpace(customer.Email)
                ? await invoiceService.GetInvoiceCountByBillingEmailAsync(customer.Email, cancellationToken)
                : 0;

            var totalSpend = 0m;
            if (segmentService is not null)
            {
                var spends = await segmentService.GetCustomerSpendsAsync([customer.Id], cancellationToken);
                spends.TryGetValue(customer.Id, out totalSpend);
            }

            var output = new GetCustomerActionOutput
            {
                Found = true,
                CustomerId = customer.Id,
                Email = customer.Email,
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Phone = customer.Phone,
                MemberKey = customer.MemberKey,
                IsFlagged = customer.IsFlagged,
                AcceptsMarketing = customer.AcceptsMarketing,
                TaxExempt = customer.TaxExempt,
                HasAccountTerms = customer.HasAccountTerms,
                PaymentTermsDays = customer.PaymentTermsDays,
                CreditLimit = customer.CreditLimit,
                Tags = tags,
                TotalOrderCount = orderCount,
                TotalSpendInStoreCurrency = totalSpend,
                DateCreatedUtc = customer.DateCreated
            };

            context.LogInfo($"Loaded customer {customer.Id} (orders: {orderCount}, spend: {totalSpend}).");
            return SuccessWithOutcome(MerchelloAutomateConstants.Outcomes.Found, output);
        }, cancellationToken, context);
    }
}
