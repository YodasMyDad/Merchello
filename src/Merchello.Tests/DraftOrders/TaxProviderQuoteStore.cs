using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.DraftOrders;

/// <summary>A <see cref="QuoteStore"/> whose tax is worked out by a <see cref="JurisdictionTaxProvider"/>.</summary>
internal sealed class TaxProviderQuoteStore : IDisposable
{
    private readonly ServiceTestFixture _fixture;

    public TaxProviderQuoteStore(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        Quotes = new QuoteStore(fixture);
        UseProvider(true);
    }

    public QuoteStore Quotes { get; }

    public JurisdictionTaxProvider Provider { get; } = new() { Rates = [8.25m] };

    public IDraftOrderService Drafts => _fixture.GetService<IDraftOrderService>();

    public void Dispose() => Quotes.Dispose();

    public void UseProvider(bool isUsed)
    {
        var registered = new RegisteredTaxProvider(
            Provider, new TaxProviderSetting { ProviderKey = Provider.Metadata.Alias, IsEnabled = true }, configuration: null);
        _fixture.TaxProviderManagerMock.Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(isUsed ? registered : null);
        _fixture.TaxProviderManagerMock.Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>())).ReturnsAsync(isUsed ? [registered] : []);
    }

    public async Task<DraftOrder> ReloadAsync(Guid id)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return (await Drafts.GetByIdAsync(id))!;
    }

    /// <summary>Saves the draft order as the page does: with the ids of its lines and without their tax rates.</summary>
    public async Task<(DraftOrder Draft, List<string> Warnings)> SaveAsync(DraftOrder draft, Action<CreateDraftOrderDto>? change = null)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        var saved = await Drafts.UpdateAsync(draft.Id, DraftOrderConversionTests.Edit(draft, dto =>
        {
            dto.LineItems.ForEach(x => x.TaxRate = null);
            change?.Invoke(dto);
        }));
        saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(x => x.Message)));
        return (await ReloadAsync(draft.Id), Texts(saved));
    }

    public Task<CrudResult<DraftPaymentLinkResultDto>> CreateLinkAsync(DraftOrder draft)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return Drafts.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters { DraftOrderId = draft.Id, BaseOriginUrl = "https://shop.test" });
    }

    public Task<CrudResult<Invoice>> ConvertAsync(DraftOrder draft, bool markAsPaid = false)
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return Drafts.ConvertToInvoiceAsync(new ConvertDraftOrderParameters { DraftOrderId = draft.Id, MarkAsPaid = markAsPaid });
    }

    public async Task<Invoice> LoadAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().Include(x => x.Payments).Include(x => x.Orders!).ThenInclude(x => x.LineItems).SingleAsync(x => x.Id == id);
    }

    public async Task<int> CountInvoicesAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.CountAsync();
    }

    /// <summary>Pays an order, and returns what its tax provider hears then.</summary>
    public async Task<TaxTransactionCommitRequest> PayAsync(Invoice invoice)
    {
        Provider.Commits.Clear();
        _fixture.DbContext.ChangeTracker.Clear();
        var paid = await _fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id, ProviderAlias = "stripe", TransactionId = $"pi_{invoice.Id:N}", Amount = invoice.Total, CurrencyCode = invoice.CurrencyCode
        });
        paid.Success.ShouldBeTrue(string.Join("; ", paid.Messages.Select(x => x.Message)));
        var handler = new TaxTransactionLifecycleHandler(
            _fixture.GetService<IInvoiceService>(), _fixture.GetService<IPaymentService>(), _fixture.TaxProviderManagerMock.Object,
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), _fixture.GetService<ICurrencyService>(),
            NullLogger<TaxTransactionLifecycleHandler>.Instance);
        await handler.HandleAsync(new PaymentCreatedNotification(paid.ResultObject!), CancellationToken.None);
        return Provider.Commits.ShouldHaveSingleItem();
    }

    public static List<string> Texts<T>(CrudResult<T> result) => result.Messages.Select(x => x.Message ?? string.Empty).ToList();
}
