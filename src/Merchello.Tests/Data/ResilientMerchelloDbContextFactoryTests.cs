using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Extensions;
using Xunit;

namespace Merchello.Tests.Data;

public class ResilientMerchelloDbContextFactoryTests
{
    [Fact]
    public void CreateDbContext_AfterInstallModeFailureAndConnectionStringReload_ConfiguresProviderAndRecovers()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IOptionsChangeTokenSource<ConnectionStrings>>(
            new ConfigurationChangeTokenSource<ConnectionStrings>(config));
        services.AddOptions<ConnectionStrings>().Configure<IConfiguration>((o, c) =>
        {
            o.ConnectionString = c["ConnectionStrings:umbracoDbDSN"];
            o.ProviderName = c["ConnectionStrings:umbracoDbDSN_ProviderName"];
        });
        services.AddUmbracoDbContext<MerchelloDbContext>((sp, options, _, _) =>
        {
            options.UseUmbracoDatabaseProvider(sp);
        }, shareUmbracoConnection: true);

        var existing = services.Last(sd => sd.ServiceType == typeof(IDbContextFactory<MerchelloDbContext>));
        services.Remove(existing);
        services.AddSingleton<IDbContextFactory<MerchelloDbContext>>(sp =>
        {
            var inner = (IDbContextFactory<MerchelloDbContext>)(existing.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, existing.ImplementationType!));
            var initialOptions = sp.GetRequiredService<DbContextOptions<MerchelloDbContext>>();
            return new ResilientMerchelloDbContextFactory(inner, initialOptions, sp);
        });

        using var serviceProvider = services.BuildServiceProvider();
        var factory = serviceProvider.GetRequiredService<IDbContextFactory<MerchelloDbContext>>();

        // Simulate a request touching DbContext during RuntimeLevel.Install before a DB connection string exists.
        Should.Throw<InvalidOperationException>(() =>
        {
            using var installCtx = factory.CreateDbContext();
            _ = installCtx.Database.ProviderName;
        });

        // Simulate Umbraco interactive installer persisting ConnectionStrings to appsettings.json.
        config["ConnectionStrings:umbracoDbDSN"] = "Data Source=:memory:";
        config["ConnectionStrings:umbracoDbDSN_ProviderName"] = "Microsoft.Data.Sqlite";
        config.Reload();

        // Subsequent Run-mode DbContext creations must resolve the configured SQLite provider without restarting.
        for (var i = 0; i < 3; i++)
        {
            using var runCtx = factory.CreateDbContext();
            runCtx.Database.ProviderName.ShouldBe("Microsoft.EntityFrameworkCore.Sqlite");
            runCtx.Database.CanConnect().ShouldBeTrue();
        }
    }

    [Fact]
    public void CreateDbContext_WhenProviderConfiguredAtStartup_DelegatesToInnerFactory()
    {
        var initialOptions = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;

        var innerFactory = new Mock<IDbContextFactory<MerchelloDbContext>>();
        var expectedContext = new MerchelloDbContext(initialOptions);
        innerFactory.Setup(f => f.CreateDbContext()).Returns(expectedContext);

        using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var factory = new ResilientMerchelloDbContextFactory(innerFactory.Object, initialOptions, serviceProvider);

        using var actual = factory.CreateDbContext();

        actual.ShouldBeSameAs(expectedContext);
        innerFactory.Verify(f => f.CreateDbContext(), Times.Once);
    }

    [Fact]
    public async Task StoreContextMiddleware_DuringInstallRuntimeLevel_SkipsDatabaseResolution()
    {
        var nextCalled = false;
        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(r => r.Level).Returns(RuntimeLevel.Install);

        var middleware = new MerchelloStoreContextMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<MerchelloStoreContextMiddleware>.Instance,
            runtimeState.Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Path = "/";

        var storeContext = new Mock<IStoreContext>();
        var multiStoreService = new Mock<IMerchelloMultiStoreService>(MockBehavior.Strict);
        var permissionEvaluator = new Mock<IMerchelloPermissionEvaluator>(MockBehavior.Strict);

        await middleware.InvokeAsync(
            httpContext,
            storeContext.Object,
            multiStoreService.Object,
            permissionEvaluator.Object);

        nextCalled.ShouldBeTrue();
        multiStoreService.VerifyNoOtherCalls();
    }
}
