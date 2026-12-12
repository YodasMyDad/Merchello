using Merchello.Core.Accounting.Factories;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Services;
using Merchello.Core.Tax.Services.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Testing.Host;

/// <summary>
/// Lightweight, isolated SQLite test host for testing custom Merchello checkout rules,
/// discount providers, tax calculators, price adjusters, and Config Sync workflows without booting Umbraco CMS.
/// </summary>
public sealed class InMemoryMerchelloTestHost : IDisposable
{
    private readonly string _databaseFilePath;
    private readonly string _connectionString;
    private readonly SqliteConnection _keepAliveConnection;
    private readonly string[] _tableNames;
    private readonly MaxLengthEnforcingSaveChangesInterceptor? _maxLengthInterceptor;
    private bool _disposed;

    public InMemoryMerchelloTestHost(string storeCurrencyCode = "USD", string defaultShippingCountry = "US")
        : this(storeCurrencyCode, defaultShippingCountry, enforceMaxLengths: true)
    {
    }

    /// <summary>
    /// Creates a host and chooses whether <c>HasMaxLength</c> metadata is enforced on save.
    /// </summary>
    /// <param name="storeCurrencyCode">Store currency code, for example <c>USD</c>.</param>
    /// <param name="defaultShippingCountry">Default shipping country code, for example <c>US</c>.</param>
    /// <param name="enforceMaxLengths">
    /// <c>true</c> (the default of the other constructor) attaches <see cref="MaxLengthEnforcingSaveChangesInterceptor"/>
    /// so over-length values fail as they would on SQL Server. Pass <c>false</c> only to keep an existing seed
    /// with over-length values working on SQLite, which does not enforce column lengths.
    /// </param>
    public InMemoryMerchelloTestHost(string storeCurrencyCode, string defaultShippingCountry, bool enforceMaxLengths)
    {
        _maxLengthInterceptor = enforceMaxLengths ? new MaxLengthEnforcingSaveChangesInterceptor() : null;
        _databaseFilePath = Path.Combine(Path.GetTempPath(), $"merchello-testing-{Guid.NewGuid():N}.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databaseFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString();

        _keepAliveConnection = new SqliteConnection(_connectionString);
        _keepAliveConnection.Open();

        using (var setupContext = CreateDbContext())
        {
            setupContext.Database.EnsureCreated();
            _tableNames = setupContext.Model.GetEntityTypes()
                .Select(t => t.GetTableName())
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct()
                .Select(n => n!)
                .ToArray();
        }

        Settings = new MerchelloSettings
        {
            StoreCurrencyCode = storeCurrencyCode.Trim().ToUpperInvariant(),
            DefaultShippingCountry = defaultShippingCountry.Trim().ToUpperInvariant(),
            DefaultRounding = MidpointRounding.AwayFromZero
        };

        ScopeProvider = TestEfCoreScopeProviderProxy.Create(CreateDbContext);
        StoreContext = new StoreContext();
        CurrencyService = new CurrencyService(Options.Create(Settings));
        TaxCalculationService = new TaxCalculationService(CurrencyService);
        LineItemFactory = new LineItemFactory(CurrencyService);
        StoreConfigSyncService = new StoreConfigSyncService(ScopeProvider, StoreContext);

        ExchangeRateCacheMock = new Mock<IExchangeRateCache>();
        SetExchangeRate("USD", "USD", 1m);
        ExchangeRateCacheMock
            .Setup(x => x.GetRateQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateQuote(1m, DateTime.UtcNow, "test-host"));
        ExchangeRateCacheMock
            .Setup(x => x.GetRateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1m);
    }

    public MerchelloSettings Settings { get; }

    public IEFCoreScopeProvider<MerchelloDbContext> ScopeProvider { get; }

    public IStoreContext StoreContext { get; }

    public ICurrencyService CurrencyService { get; }

    public ITaxCalculationService TaxCalculationService { get; }

    public LineItemFactory LineItemFactory { get; }

    public IStoreConfigSyncService StoreConfigSyncService { get; }

    public Mock<IExchangeRateCache> ExchangeRateCacheMock { get; }

    /// <summary>
    /// Creates a fresh <see cref="MerchelloDbContext"/> pointing at this host's isolated SQLite database.
    /// </summary>
    public MerchelloDbContext CreateDbContext()
    {
        var optionsBuilder = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(_connectionString);
        if (_maxLengthInterceptor is not null)
        {
            optionsBuilder.AddInterceptors(_maxLengthInterceptor);
        }

        return new MerchelloDbContext(optionsBuilder.Options);
    }

    /// <summary>
    /// Configures a deterministic presentment-to-store exchange rate on <see cref="ExchangeRateCacheMock"/>.
    /// </summary>
    public void SetExchangeRate(string fromCurrency, string toCurrency, decimal rate)
    {
        ExchangeRateCacheMock
            .Setup(x => x.GetRateQuoteAsync(fromCurrency, toCurrency, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateQuote(rate, DateTime.UtcNow, "test-host"));
        ExchangeRateCacheMock
            .Setup(x => x.GetRateAsync(fromCurrency, toCurrency, It.IsAny<CancellationToken>()))
            .ReturnsAsync(rate);
    }

    /// <summary>
    /// Seeds entities directly into the isolated SQLite database and saves changes.
    /// </summary>
    public async Task SeedAsync(Func<MerchelloDbContext, Task> seedAction, CancellationToken ct = default)
    {
        await using var db = CreateDbContext();
        await seedAction(db);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Clears all tables in the isolated SQLite database for fast test isolation between cases.
    /// </summary>
    public void Reset()
    {
        using var resetContext = CreateDbContext();
        resetContext.Database.OpenConnection();
        try
        {
            resetContext.Database.ExecuteSqlRaw("PRAGMA foreign_keys = OFF;");
            try
            {
                foreach (var table in _tableNames)
                {
#pragma warning disable EF1002 // Table names come from EF metadata, not user input
                    resetContext.Database.ExecuteSqlRaw($"""DELETE FROM "{table}";""");
#pragma warning restore EF1002
                }
            }
            finally
            {
                resetContext.Database.ExecuteSqlRaw("PRAGMA foreign_keys = ON;");
            }
        }
        finally
        {
            resetContext.Database.CloseConnection();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _keepAliveConnection.Dispose();
        SqliteConnection.ClearAllPools();

        try
        {
            if (File.Exists(_databaseFilePath))
            {
                File.Delete(_databaseFilePath);
            }
        }
        catch
        {
            // Ignore temp cleanup race on Windows
        }
    }
}
