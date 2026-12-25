using System.Text;
using Merchello.Core.Data;
using Merchello.Core.DataSync;
using Merchello.Core.DataSync.Adapters.Interfaces;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.DataSync;

internal static class DataSyncTestServices
{
    /// <summary>
    /// The real service with a fake processor and a short heartbeat. Create one per "server".
    /// </summary>
    public static DataSyncService CreateServer(
        ServiceTestFixture fixture,
        IDataSyncEntityProcessor processor,
        IDataSyncQueueSignal? queueSignal = null,
        TimeSpan? heartbeatInterval = null,
        IEFCoreScopeProvider<MerchelloDbContext>? scopeProvider = null,
        IProductService? productService = null) => new(
        scopeProvider ?? fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        fixture.GetService<IDataSyncArtifactService>(),
        fixture.GetService<IDataSyncCsvEngine>(),
        fixture.GetService<IDataSyncValidator>(),
        fixture.GetService<IEnumerable<IImportSourceAdapter>>(),
        [processor],
        new DataSyncSessionFactory(),
        new DataSyncRunFactory(),
        new DataSyncMappingPresetFactory(),
        queueSignal ?? new DataSyncQueueSignal(),
        fixture.GetService<IDataSyncProgressNotifier>(),
        productService ?? fixture.GetService<IProductService>(),
        fixture.GetService<IMerchelloStoreSettingsService>(),
        Options.Create(new DataSyncSettings()),
        NullLogger<DataSyncService>.Instance,
        dataProtectionProvider: fixture.GetService<IDataProtectionProvider>())
    {
        HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromMilliseconds(100),
        RevertClaimInterval = TimeSpan.Zero
    };

    public static async Task<DataSyncSessionDto> UploadCustomersAsync(IDataSyncService sync, string csv)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        var session = await sync.CreateSessionFromUploadAsync(new CreateDataSyncUploadSessionParameters
        {
            Content = stream,
            FileName = "customers.csv",
            EntityType = DataSyncEntityType.Customers
        });
        session.Success.ShouldBeTrue(string.Join("; ", session.Messages.Select(m => m.Message)));
        return session.ResultObject!;
    }

    public static async Task<Guid> QueueImportAsync(IDataSyncService sync, string csv)
    {
        var session = await UploadCustomersAsync(sync, csv);
        var run = await sync.CommitSessionAsync(session.Id, "user", "User");
        run.Success.ShouldBeTrue(string.Join("; ", run.Messages.Select(m => m.Message)));
        return run.ResultObject!.Id;
    }
}
