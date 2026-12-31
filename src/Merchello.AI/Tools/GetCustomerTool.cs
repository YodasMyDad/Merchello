using Merchello.AI.Constants;
using Merchello.AI.Security;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
    IServiceScopeFactory serviceScopeFactory) : AIToolBase<GetCustomerArgs>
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
        using var scope = serviceScopeFactory.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IMerchelloAIToolAuthorizer>();
        if (!authorizer.HasPermission(MerchelloPermissions.Customers.Read))
        {
            return MerchelloAIToolResults.Unauthorized(MerchelloPermissions.Customers.Read);
        }

        var resolvedStore = await MerchelloAIStoreScopeHelper.ResolveStoreScopeAsync(
            scope.ServiceProvider,
            authorizer,
            args.StoreKey,
            cancellationToken);
        if (resolvedStore.ErrorResult is not null)
        {
            return resolvedStore.ErrorResult;
        }

        using var storeScope = MerchelloAIStoreScopeHelper.BeginResolvedStoreScope(
            scope.ServiceProvider,
            resolvedStore);

        var customerService = scope.ServiceProvider.GetRequiredService<ICustomerService>();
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

        if (customer is null || customer.IsAnonymized)
        {
            return MerchelloAIToolResults.NotFound("Customer was not found.");
        }

        var canReadOrders = authorizer.HasPermission(MerchelloPermissions.Orders.Read);
        var storeSettingsService = scope.ServiceProvider.GetService<IMerchelloStoreSettingsService>();
        var merchelloSettings = scope.ServiceProvider.GetService<IOptions<MerchelloSettings>>();

        var limit = Math.Clamp(args.RecentOrdersLimit, 0, 20);
        Core.Shared.Models.PaginatedList<Core.Accounting.Models.Invoice>? invoices = null;
        IPaymentService? paymentService = null;
        if (canReadOrders)
        {
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
            paymentService = scope.ServiceProvider.GetRequiredService<IPaymentService>();
            invoices = await invoiceService.QueryInvoices(
                new InvoiceQueryParameters
                {
                    CustomerId = customer.Id,
                    CurrentPage = 1,
                    AmountPerPage = Math.Max(1, limit)
                },
                cancellationToken);
        }

        var storeCurrencyCode = storeSettingsService != null
            ? (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
            : merchelloSettings?.Value.StoreCurrencyCode;

        return new
        {
            customerId = customer.Id,
            email = MerchelloAIOutputSanitizer.RedactText(customer.Email),
            firstName = MerchelloAIOutputSanitizer.WrapText(customer.FirstName),
            lastName = MerchelloAIOutputSanitizer.WrapText(customer.LastName),
            memberKey = customer.MemberKey,
            tags = MerchelloAIOutputSanitizer.WrapList(customer.Tags),
            isFlagged = customer.IsFlagged,
            acceptsMarketing = customer.AcceptsMarketing,
            hasAccountTerms = customer.HasAccountTerms,
            paymentTermsDays = customer.PaymentTermsDays,
            creditLimit = customer.CreditLimit,
            creditLimitCurrencyCode = storeCurrencyCode,
            storeCurrencyCode,
            dateCreatedUtc = customer.DateCreated,
            withheld = MerchelloAIToolResults.GetWithheldNote("Orders are", canReadOrders, MerchelloPermissions.Orders.Read),
            totalOrders = invoices?.TotalItems,
            recentOrders = paymentService != null
                ? invoices?.Items.Take(limit).Select(inv =>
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
                        storeCurrencyCode = inv.StoreCurrencyCode,
                        total = inv.Total,
                        totalInStoreCurrency = inv.TotalInStoreCurrency,
                        paymentStatus = payment.StatusDisplay,
                        isCancelled = inv.IsCancelled
                    };
                }).ToList() ?? []
                : []
        };
    }
}
