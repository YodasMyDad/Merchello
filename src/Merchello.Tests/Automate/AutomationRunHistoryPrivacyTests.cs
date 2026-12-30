using Merchello.Automate.DependencyInjection;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;
using Xunit;

namespace Merchello.Tests.Automate;

/// <summary>
/// Automate keeps copies of orders and customers with each run. Staff who answer a privacy request have to hear about it.
/// </summary>
[Collection("Integration Tests")]
public class AutomationRunHistoryPrivacyTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string RunHistory = "Automation run history";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ErasureAndExport_NameTheRunHistory_OnlyWhenAutomateIsInstalled(bool isInstalled)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var customer = fixture.CreateDataBuilder().CreateCustomer("jo@example.com", "Jo", "Bloggs");
        await fixture.DbContext.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        using var scope = fixture.CreateScope();
        IEnumerable<IExternalCustomerDataStore> stores = isInstalled ? GetRegisteredStores() : [];
        var service = ActivatorUtilities.CreateInstance<CustomerPrivacyService>(scope.ServiceProvider, stores);

        var export = await service.ExportCustomerDataAsync(new ExportCustomerDataParameters { CustomerId = customer.Id });
        var erasure = await service.EraseCustomerAsync(new EraseCustomerParameters { CustomerId = customer.Id, Reason = "Asked for" });

        export.ResultObject.ShouldNotBeNull().OmittedData.Count(o => o.RecordType == RunHistory).ShouldBe(isInstalled ? 1 : 0);
        var checklist = erasure.ResultObject.ShouldNotBeNull().ExternalProcessorChecklist;
        checklist.Count(i => i.Category == RunHistory && i.Provider == "Umbraco Automate").ShouldBe(isInstalled ? 1 : 0);
    }

    private static List<IExternalCustomerDataStore> GetRegisteredStores()
    {
        var builder = new StubBuilder();
        builder.AddMerchelloAutomate();
        var registrations = builder.Services.Where(s => s.ServiceType == typeof(IExternalCustomerDataStore)).ToList();
        IServiceCollection services = new ServiceCollection();
        registrations.ForEach(services.Add);
        return services.BuildServiceProvider().GetServices<IExternalCustomerDataStore>().ToList();
    }

    private sealed class StubBuilder : IUmbracoBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
        public IConfiguration Config { get; } = new ConfigurationBuilder().Build();
        public TypeLoader TypeLoader => null!;
        public Microsoft.Extensions.Logging.ILoggerFactory BuilderLoggerFactory => Mock.Of<Microsoft.Extensions.Logging.ILoggerFactory>();
        public Umbraco.Cms.Core.Hosting.IHostingEnvironment? BuilderHostingEnvironment => null;
        public Umbraco.Cms.Core.Logging.IProfiler Profiler => Mock.Of<Umbraco.Cms.Core.Logging.IProfiler>();
        public Umbraco.Cms.Core.Cache.AppCaches AppCaches => Umbraco.Cms.Core.Cache.AppCaches.Disabled;
        public TBuilder WithCollectionBuilder<TBuilder>() where TBuilder : ICollectionBuilder => Activator.CreateInstance<TBuilder>();
        public void Build() { }
    }
}
