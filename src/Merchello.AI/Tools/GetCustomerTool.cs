using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Umbraco.AI.Core.Tools;

namespace Merchello.AI.Tools;

/// <summary>
/// Retrieves a Merchello customer profile along with a summary of recent orders.
/// </summary>
[AITool(
    MerchelloAIConstants.Tools.GetCustomer,
    "Get Merchello Customer Details",
    ScopeId = MerchelloAIConstants.ToolScopes.CustomersRead,
    Tags = ["merchello", "customers", "orders"])]
public sealed class GetCustomerTool(
    IMerchelloAIToolAuthorizer authorizer,
    ICustomerService customerService,
    IInvoiceService invoiceService,
    IPaymentService paymentService) : AIToolBase<GetCustomerArgs>
{
    public override string Description =>
        "Gets a Merchello customer profile by CustomerId or Email, including tags, B2B payment terms, and recent invoice history.";

    protected override string? DescribeInvocation(GetCustomerArgs args)
        => args.CustomerId.HasValue
            ? $"Loading Merchello customer {args.CustomerId.Value}"
            : $"Loading Merchello customer '{args.Email}'";

    protected override async Task<object> ExecuteAsync(
        GetCustomerArgs args,
        CancellationToken cancellationToken = default)
    {
        if (!authorizer.CanAccessMerchello())
        {
            return MerchelloAIToolResults.Unauthorized();
        }

        Customer? customer;
        if (args.CustomerId.HasValue && args.CustomerId.Value != Guid.Empty)
        {
            customer = await customerService.GetByIdAsync(args.CustomerId.Value, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(args.Email))
        {
            customer = await customerService.GetByEmailAsync(args.Email.Trim(), cancellationToken);
        }
        else
        {
            return MerchelloAIToolResults.InvalidArgument("Provide either customerId or email.");
        }

        if (customer is null)
        {
            return MerchelloAIToolResults.NotFound("Customer was not found.");
        }

        var limit = Math.Clamp(args.RecentOrdersLimit, 0, 20);
        var invoices = limit > 0
            ? await invoiceService.QueryInvoices(
                new InvoiceQueryParameters
                {
                    CustomerId = customer.Id,
                    CurrentPage = 1,
                    AmountPerPage = limit
                },
                cancellationToken)
            : null;

        return new
        {
            customerId = customer.Id,
            email = customer.Email,
            firstName = customer.FirstName,
            lastName = customer.LastName,
            memberKey = customer.MemberKey,
            tags = customer.Tags,
            isFlagged = customer.IsFlagged,
            acceptsMarketing = customer.AcceptsMarketing,
            hasAccountTerms = customer.HasAccountTerms,
            paymentTermsDays = customer.PaymentTermsDays,
            creditLimit = customer.CreditLimit,
            dateCreatedUtc = customer.DateCreated,
            totalOrders = invoices?.TotalItems ?? 0,
            recentOrders = invoices?.Items.Select(inv =>
            {
                var payment = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = inv.Payments ?? [],
                    InvoiceTotal = inv.Total,
                    CurrencyCode = inv.CurrencyCode,
                    InvoiceTotalInStoreCurrency = inv.TotalInStoreCurrency,
                    StoreCurrencyCode = inv.StoreCurrencyCode
                });

                return new
                {
                    invoiceId = inv.Id,
                    invoiceNumber = inv.InvoiceNumber,
                    dateCreatedUtc = inv.DateCreated,
                    currencyCode = inv.CurrencyCode,
                    total = inv.Total,
                    paymentStatus = payment.StatusDisplay,
                    isCancelled = inv.IsCancelled
                };
            }).ToList() ?? []
        };
    }
}
