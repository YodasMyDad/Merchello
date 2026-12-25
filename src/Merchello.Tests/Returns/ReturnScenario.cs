using Merchello.Core.Accounting.Models;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Returns.Dtos;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Returns.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;

namespace Merchello.Tests.Returns;

/// <summary>
/// A shipped and paid order whose goods came back: the starting point of the restock, refund and cancel tests.
/// </summary>
internal sealed class ReturnScenario(ServiceTestFixture fixture)
{
    public Warehouse Warehouse { get; private set; } = null!;

    public Invoice Invoice { get; private set; } = null!;

    public List<Product> Products { get; } = [];

    /// <summary>In the order they were given to <see cref="ReceiveAsync"/>.</summary>
    public List<Payment> Payments { get; } = [];

    public Guid ReturnId { get; private set; }

    /// <summary>Creates a received return with one line for each given quantity.</summary>
    public async Task<ReturnScenario> ReceiveAsync(
        decimal total,
        (string Alias, decimal Amount)[] payments,
        int[]? quantities = null,
        Action<Invoice>? invoice = null,
        Action<ProductWarehouse>? stock = null,
        bool autoRestock = false,
        Func<ReturnScenario, Task>? beforeReceiving = null)
    {
        quantities ??= [1];
        var data = fixture.CreateDataBuilder();
        Warehouse = data.CreateWarehouse();
        var shipping = data.CreateShippingOption(warehouse: Warehouse);
        var customer = data.CreateCustomer($"{Guid.NewGuid():N}@example.com");
        Invoice = data.CreateInvoice(customer.Email, total, customer);
        Invoice.SubTotal = total;
        Invoice.Tax = 0m;
        Invoice.StoreCurrencyCode = "GBP";
        invoice?.Invoke(Invoice);
        var order = data.CreateOrder(Invoice, Warehouse, shipping, OrderStatus.Completed);
        order.ShippedDate = DateTime.UtcNow.AddDays(-3);

        var lines = new List<(LineItem Line, int Quantity)>();
        foreach (var quantity in quantities)
        {
            var product = data.CreateProduct($"Product {Products.Count + 1}");
            var row = data.CreateProductWarehouse(product, Warehouse, stock: 10);
            stock?.Invoke(row);
            Products.Add(product);
            var line = data.CreateLineItem(order, product, product.Name!, quantity, total / quantities.Length / quantity, isTaxable: false, taxRate: 0m);
            lines.Add((line, quantity));
        }

        foreach (var (alias, amount) in payments)
        {
            var payment = data.CreatePayment(Invoice, amount, currencyCode: Invoice.CurrencyCode);
            payment.PaymentProviderAlias = alias;
            payment.PaymentMethod = alias;
            payment.TransactionId = $"{alias}_{Guid.NewGuid():N}";
            Payments.Add(payment);
        }

        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();

        var reason = (await Returns.CreateReturnReasonAsync(new CreateReturnReasonParameters { Name = "Changed my mind", IsActive = true })).ResultObject!;
        ReturnId = await CreateReceivedReturnAsync(lines, reason.Id, autoRestock, beforeReceiving);
        return this;
    }

    public IReturnService Returns => fixture.GetService<IReturnService>();

    /// <summary>Runs one call in its own request scope, as two staff members would.</summary>
    public async Task<T> InScopeAsync<T>(Func<IReturnService, Task<T>> call)
    {
        using var scope = fixture.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IReturnService>());
    }

    public Task<CrudResult<Return>> RefundAsync(decimal? amount = null) =>
        Returns.ProcessRefundAsync(new ProcessReturnRefundParameters { ReturnId = ReturnId, OverrideRefundAmount = amount });

    public async Task<ReturnDetailDto> LoadDetailAsync() =>
        await Returns.BuildReturnDetailDtoAsync((await Returns.GetReturnAsync(ReturnId))!);

    /// <summary>A second received return on the same invoice.</summary>
    public async Task<Guid> AddReturnAsync()
    {
        var source = await LoadAsync();
        var line = source.LineItems!.First();
        var second = new Return
        {
            InvoiceId = source.InvoiceId,
            OrderId = source.OrderId,
            CustomerId = source.CustomerId,
            StoreId = source.StoreId,
            RmaNumber = "RMA-SECOND",
            Status = ReturnStatus.Received,
            CurrencyCode = source.CurrencyCode,
            RefundAmount = line.RefundAmount
        };
        second.LineItems =
        [
            new ReturnLineItem
            {
                ReturnId = second.Id,
                OriginalLineItemId = line.OriginalLineItemId,
                ReturnReasonId = line.ReturnReasonId,
                Name = line.Name,
                QuantityRequested = 1,
                QuantityReceived = 1,
                RefundAmount = line.RefundAmount
            }
        ];
        fixture.DbContext.Returns.Add(second);
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return second.Id;
    }

    /// <summary>The gateway reports a refund that it made.</summary>
    public async Task ReceiveRefundWebhookAsync(string reference, Payment payment, decimal amount)
    {
        using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = payment.PaymentProviderAlias!,
            OriginalTransactionId = payment.TransactionId,
            RefundTransactionId = reference,
            Amount = amount,
            CurrencyCode = payment.CurrencyCode,
            WebhookEventId = $"evt_{reference}"
        });
    }

    /// <summary>Staff answer what happened to a refund that got no clear answer.</summary>
    public Task<CrudResult<Return>> DecideAsync(UnconfirmedRefundAction action, decimal? amount = null, Guid? paymentId = null, int number = 1) =>
        Returns.ProcessRefundAsync(new ProcessReturnRefundParameters
        {
            ReturnId = ReturnId,
            OverrideRefundAmount = amount,
            PaymentId = paymentId,
            UnconfirmedRefunds = [new UnconfirmedRefundDecision(number, action)]
        });

    /// <summary>All refunds were sent this much earlier.</summary>
    public async Task AgeRefundsAsync(TimeSpan age)
    {
        fixture.DbContext.ChangeTracker.Clear();
        var ret = await fixture.DbContext.Returns.SingleAsync(r => r.Id == ReturnId);
        var plan = ReturnRefundPlans.Load(ret, [], [])!;
        plan.Parts.ForEach(p => p.SentUtc -= age);
        ret.ExtendedData = ReturnRefundPlans.Write(ret, plan);
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>
    /// What version 2.14.2 left behind when it stopped during a refund: a return in Processing without a plan, and nothing
    /// on the invoice about the refund that was sent.
    /// </summary>
    public async Task LeaveBehindByOlderVersionAsync(TimeSpan age, Guid? returnId = null)
    {
        await fixture.DbContext.Returns.Where(r => r.Id == (returnId ?? ReturnId)).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, ReturnStatus.Processing)
            .SetProperty(r => r.ExtendedData, new Dictionary<string, object>())
            .SetProperty(r => r.DateUpdated, DateTime.UtcNow - age));
        fixture.DbContext.ChangeTracker.Clear();
        (await fixture.DbContext.Invoices.SingleAsync(i => i.Id == Invoice.Id)).ExtendedData.Remove(RefundAttempts.Key);
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>The settlement that claimed the return stopped long ago.</summary>
    public Task ExpireClaimAsync() =>
        fixture.DbContext.Returns.Where(r => r.Id == ReturnId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.DateUpdated, DateTime.UtcNow.AddMinutes(-10)));

    /// <summary>The service with some of its dependencies replaced.</summary>
    public IReturnService CreateService(params object[] replacements) =>
        ActivatorUtilities.CreateInstance<ReturnService>(fixture.GetService<IServiceProvider>(), replacements);

    /// <summary>The real refund limits, which the fixture leaves out.</summary>
    public IRefundAuthorizationService CreateRefundAuthorization()
    {
        var options = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new MerchelloAuthorizationOptions { EnforcementMode = MerchelloAuthorizationEnforcementMode.Enforce });
        return ActivatorUtilities.CreateInstance<RefundAuthorizationService>(
            fixture.GetService<IServiceProvider>(),
            options.Object,
            new MerchelloPermissionEvaluator(options.Object));
    }

    public async Task<Return> LoadAsync()
    {
        fixture.DbContext.ChangeTracker.Clear();
        return await fixture.DbContext.Returns.AsNoTracking().Include(r => r.LineItems).SingleAsync(r => r.Id == ReturnId);
    }

    public async Task<List<Payment>> LoadRefundsAsync()
    {
        fixture.DbContext.ChangeTracker.Clear();
        return await fixture.DbContext.Payments.AsNoTracking()
            .Where(p => p.InvoiceId == Invoice.Id && p.PaymentType != PaymentType.Payment)
            .ToListAsync();
    }

    public async Task<int> GetStockAsync(int product = 0)
    {
        var productId = Products[product].Id;
        fixture.DbContext.ChangeTracker.Clear();
        return await fixture.DbContext.ProductWarehouses.AsNoTracking()
            .Where(pw => pw.ProductId == productId && pw.WarehouseId == Warehouse.Id)
            .Select(pw => pw.Stock)
            .SingleAsync();
    }

    public async Task DeleteProductAsync(int product)
    {
        var productId = Products[product].Id;
        await fixture.DbContext.ProductWarehouses.Where(pw => pw.ProductId == productId).ExecuteDeleteAsync();
        await fixture.DbContext.Products.Where(p => p.Id == productId).ExecuteDeleteAsync();
    }

    /// <summary>The restocked quantity of the line of one product.</summary>
    public async Task<int> GetRestockedAsync(int product = 0) =>
        (await LoadAsync()).LineItems!.Single(li => li.Name == Products[product].Name).QuantityRestocked;

    private async Task<Guid> CreateReceivedReturnAsync(List<(LineItem Line, int Quantity)> lines, Guid reasonId, bool autoRestock, Func<ReturnScenario, Task>? beforeReceiving)
    {
        var created = await Returns.CreateReturnRequestAsync(new CreateReturnRequestParameters
        {
            InvoiceId = Invoice.Id,
            ReturnType = ReturnType.Refund,
            AutoApprove = true,
            LineItems = lines.Select(x => new CreateReturnLineItemParameters
            {
                OriginalLineItemId = x.Line.Id,
                QuantityRequested = x.Quantity,
                ReturnReasonId = reasonId
            }).ToList()
        });
        created.Success.ShouldBeTrue(created.Messages.FirstOrDefault()?.Message);

        if (beforeReceiving != null)
        {
            await beforeReceiving(this);
        }

        var received = await Returns.ReceiveReturnAsync(new ReceiveReturnParameters
        {
            ReturnId = created.ResultObject!.Id,
            AutoRestock = autoRestock,
            LineItems = created.ResultObject.LineItems!.Select(li => new ReceiveReturnLineItemParameters
            {
                ReturnLineItemId = li.Id,
                QuantityReceived = li.QuantityRequested,
                Condition = ReturnLineItemCondition.New,
                ShouldRestock = true
            }).ToList()
        });
        received.Success.ShouldBeTrue(received.Messages.FirstOrDefault()?.Message);
        return created.ResultObject.Id;
    }
}
