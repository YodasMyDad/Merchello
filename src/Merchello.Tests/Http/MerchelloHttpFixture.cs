using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Merchello.Tests.TestInfrastructure.Databases;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Shouldly;
using Umbraco.Cms.Api.Management.Controllers;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Umbraco.Cms.Web.Common.Controllers;
using Umbraco.Extensions;
using Xunit;
using File = System.IO.File;
using MerchelloConstants = Merchello.Core.Constants;
using UmbracoConstants = Umbraco.Cms.Core.Constants;

namespace Merchello.Tests.Http;

/// <summary>
/// A real Umbraco site with Merchello, running inside the test process: same start-up as <c>Merchello.Site</c>, a new
/// database, real migrations, routing, authentication, CSRF checks and JSON. Requests go through
/// <see cref="TestServer"/>, so no port is opened. Starting it takes a few seconds, once per test run.
/// <para>
/// The database is SQLite, or SQL Server when <see cref="ServiceTestFixture.DatabaseVariable"/> says so.
/// </para>
/// <para>
/// The background jobs of Umbraco and Merchello do not run here: they would write to the database at moments no test
/// can predict (see <see cref="OneAtATime"/>).
/// </para>
/// </summary>
public sealed class MerchelloHttpFixture : IAsyncLifetime
{
    private const string FolderPrefix = "merchello-http-";

    /// <summary>
    /// Only ends work that hangs. A busy computer can need minutes to start the site. It must stay below the 10 minutes
    /// after which CI stops a test that hangs.
    /// </summary>
    private static readonly TimeSpan TimeLimit = TimeSpan.FromMinutes(6);

    private readonly OneAtATime _oneAtATime = new(TimeLimit);
    private readonly string _contentRoot = Path.Combine(
        Path.GetTempPath(),
        FolderPrefix + TestDatabaseName.Create(Process.GetCurrentProcess())[TestDatabaseName.Prefix.Length..]);
    private WebApplication? _app;
    private string? _sqlServerConnectionString;
    private long _lastClientAddress = 10;

    public IServiceProvider Services => (_app ?? throw new InvalidOperationException("The site has not started.")).Services;

    public Task InitializeAsync() => _oneAtATime.RunAsync("Start the test site", StartAsync);

    private async Task StartAsync()
    {
        DeleteAbandonedFolders();
        var databasePath = Path.Combine(_contentRoot, "umbraco", "Data", "Umbraco.sqlite.db");
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        Directory.CreateDirectory(Path.Combine(_contentRoot, "wwwroot"));
        Directory.CreateDirectory(Path.Combine(_contentRoot, "Views"));
        if (ServiceTestFixture.UsesSqlServer)
        {
            _sqlServerConnectionString = SqlServerTestServer.CreateDatabase();
        }
        else
        {
            // Umbraco waits five seconds for a database file that does not exist yet. An empty file is a valid empty database.
            await File.WriteAllBytesAsync(databasePath, []);
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = _contentRoot,
            WebRootPath = Path.Combine(_contentRoot, "wwwroot"),
            ApplicationName = "Merchello",
            EnvironmentName = "Production"
        });
        // Only the settings below: nothing from the developer's environment variables or user secrets.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:umbracoDbDSN"] =
                _sqlServerConnectionString ?? $"Data Source={databasePath};Cache=Private;Foreign Keys=True;Pooling=True",
            ["ConnectionStrings:umbracoDbDSN_ProviderName"] = _sqlServerConnectionString != null ? "Microsoft.Data.SqlClient" : "Microsoft.Data.Sqlite",
            ["Umbraco:CMS:Global:Id"] = Guid.NewGuid().ToString(),
            ["Umbraco:CMS:Global:UseHttps"] = "true",
            ["Umbraco:CMS:ModelsBuilder:ModelsMode"] = "Nothing",
            ["Umbraco:CMS:Unattended:InstallUnattended"] = "true",
            ["Umbraco:CMS:Unattended:UnattendedUserName"] = "Test Admin",
            ["Umbraco:CMS:Unattended:UnattendedUserEmail"] = "admin@example.com",
            ["Umbraco:CMS:Unattended:UnattendedUserPassword"] = $"Aa1!{Guid.NewGuid():N}",
            // As in every Umbraco site's appsettings.json. At Debug level the session logs itself without end.
            ["Serilog:MinimumLevel:Default"] = "Warning",
            // Umbraco finds composers from the entry assembly, which is the test runner here.
            ["Umbraco:CMS:TypeFinder:AdditionalEntryAssemblies:0"] = "Merchello",
            ["Umbraco:CMS:TypeFinder:AdditionalEntryAssemblies:1"] = "Umbraco.Cms.Persistence.Sqlite",
            ["Umbraco:CMS:TypeFinder:AdditionalEntryAssemblies:2"] = "Umbraco.Cms.Persistence.EFCore.Sqlite",
            ["Umbraco:CMS:TypeFinder:AdditionalEntryAssemblies:3"] = "Umbraco.Cms.Persistence.SqlServer",
            ["Umbraco:CMS:TypeFinder:AdditionalEntryAssemblies:4"] = "Umbraco.Cms.Persistence.EFCore.SqlServer"
        });
        builder.WebHost.UseTestServer();
        builder.CreateUmbracoBuilder().AddBackOffice().AddWebsite().AddComposers().AddMerchello().Build();
        // A web project gets Umbraco's own controllers from its build; this host has to name them.
        builder.Services.AddControllers().AddApplicationPart(typeof(ManagementApiControllerBase).Assembly)
            .AddApplicationPart(typeof(RenderController).Assembly);

        RemoveBackgroundJobs(builder.Services);

        _app = builder.Build();
        await _app.BootUmbracoAsync();
        _app.UseUmbraco()
            .WithMiddleware(u =>
            {
                u.UseBackOffice();
                u.UseWebsite();
            })
            .WithEndpoints(u =>
            {
                u.UseBackOfficeEndpoints();
                u.UseWebsiteEndpoints();
            });
        await _app.StartAsync();
        await WaitUntilReadyAsync();
    }

    /// <summary>
    /// Creates a client that keeps cookies, like one browser. It is not signed in. It has an IP address of its own, so
    /// the rate limits do not count the requests of other tests.
    /// </summary>
    public HttpClient CreateClient()
    {
        var address = new IPAddress(Interlocked.Increment(ref _lastClientAddress));
        var handler = _app!.GetTestServer().CreateHandler(context => context.Connection.RemoteIpAddress = address);
        return new HttpClient(new CookieContainerHandler(handler)) { BaseAddress = new Uri("https://localhost") };
    }

    /// <summary>
    /// Sends a request whose server-side features a test sets itself, such as the limit of the request body.
    /// </summary>
    public Task<HttpContext> SendAsync(Action<HttpContext> configure) => _app!.GetTestServer().SendAsync(context =>
    {
        context.Connection.RemoteIpAddress = new IPAddress(Interlocked.Increment(ref _lastClientAddress));
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("localhost");
        configure(context);
    });

    /// <summary>
    /// Creates a client that behaves like the checkout script: it keeps cookies and sends the header that the CSRF
    /// check asks for.
    /// </summary>
    public HttpClient CreateStorefrontClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "fetch");
        return client;
    }

    /// <summary>
    /// Creates a Backoffice user in a new user group and returns a client signed in as that user, with a real token
    /// from Umbraco's token endpoint.
    /// </summary>
    /// <param name="hasMerchelloSection">Whether the group may open the Merchello section.</param>
    /// <param name="permissions">Merchello permissions of the group (see <c>MerchelloPermissions</c>).</param>
    public Task<HttpClient> CreateBackofficeClientAsync(bool hasMerchelloSection, params string[] permissions) =>
        CreateBackofficeClientAsync(async services =>
        {
            var alias = $"group{Guid.NewGuid():N}";
            var group = new UserGroup(services.GetRequiredService<IShortStringHelper>())
            {
                Name = alias,
                Alias = alias,
                Permissions = permissions.ToHashSet()
            };
            if (hasMerchelloSection)
            {
                group.AddAllowedSection(MerchelloConstants.Sections.Merchello);
            }

            var created = await services.GetRequiredService<IUserGroupService>().CreateAsync(group, UmbracoConstants.Security.SuperUserKey);
            return created.Success ? group.Key : throw new InvalidOperationException($"Could not create the user group: {created.Status}");
        });

    /// <summary>Creates an Umbraco administrator and returns a client signed in as that user.</summary>
    public Task<HttpClient> CreateAdministratorClientAsync() =>
        CreateBackofficeClientAsync(_ => Task.FromResult(UmbracoConstants.Security.AdminGroupKey));

    /// <summary>Adds rows to the site's database.</summary>
    public Task SeedAsync(Action<TestDataBuilder> seed) => _oneAtATime.RunAsync("Seed data", async () =>
    {
        await using var services = Services.CreateAsyncScope();
        using (var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope())
        {
            await scope.ExecuteWithContextAsync<Task>(async db =>
            {
                var data = new TestDataBuilder(db, services.ServiceProvider.GetRequiredService<ICurrencyService>());
                seed(data);
                await data.SaveChangesAsync();
            });
            scope.Complete();
        }

        // Rows that go straight into the database do not tell the site that there may be new delivery countries
        await services.ServiceProvider.GetRequiredService<ICacheService>().RemoveByTagAsync(MerchelloConstants.CacheTags.Locations);
    });

    /// <summary>Umbraco answers every page with "no published content" until the site has a page.</summary>
    public async Task PublishHomePageAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var contentService = scope.ServiceProvider.GetRequiredService<IContentService>();
        if (contentService.GetRootContent().Any(x => x.Published))
        {
            return;
        }

        var contentType = new ContentType(scope.ServiceProvider.GetRequiredService<IShortStringHelper>(), -1)
        {
            Alias = "testHomePage",
            Name = "Test home page",
            AllowedAsRoot = true
        };
        await scope.ServiceProvider.GetRequiredService<IContentTypeService>().CreateAsync(contentType, UmbracoConstants.Security.SuperUserKey);
        var home = contentService.Create("Home", -1, contentType.Alias);
        contentService.Save(home);
        contentService.Publish(home, ["*"]).Success.ShouldBeTrue();
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (_app != null)
            {
                await Task.Run(async () =>
                {
                    await _app.StopAsync();
                    await _app.DisposeAsync();
                }).WaitAsync(TimeLimit);
            }
        }
        finally
        {
            _oneAtATime.Dispose();

            // Umbraco leaves its log file and pooled database connections open.
            await Log.CloseAndFlushAsync();
            SqliteConnection.ClearAllPools();
            DeleteFolder(_contentRoot);
            if (_sqlServerConnectionString != null)
            {
                SqlServerTestServer.DropDatabase(_sqlServerConnectionString);
            }
        }
    }

    /// <summary>
    /// Work that hangs keeps the database file open until the process ends, and Windows does not delete an open file. So
    /// the next run removes the folder of a run that timed out or was killed.
    /// </summary>
    private static void DeleteAbandonedFolders()
    {
        foreach (var folder in Directory.EnumerateDirectories(Path.GetTempPath(), FolderPrefix + "*"))
        {
            var name = TestDatabaseName.Prefix + Path.GetFileName(folder)[FolderPrefix.Length..];
            if (TestDatabaseName.IsAbandoned(name, DateTime.UtcNow - Directory.GetCreationTimeUtc(folder)))
            {
                DeleteFolder(folder);
            }
        }
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file in it is still open. A later run tries again.
        }
    }

    private Task<HttpClient> CreateBackofficeClientAsync(Func<IServiceProvider, Task<Guid>> getUserGroupKey) => _oneAtATime.RunAsync("Create a Backoffice user", async () =>
    {
        await using var scope = Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var email = $"{Guid.NewGuid():N}@example.com";
        var created = await services.GetRequiredService<IUserService>().CreateAsync(
            UmbracoConstants.Security.SuperUserKey,
            new UserCreateModel
            {
                Email = email,
                UserName = email,
                Name = email,
                Kind = UserKind.Api,
                UserGroupKeys = new HashSet<Guid> { await getUserGroupKey(services) }
            },
            approveUser: true);
        if (!created.Success)
        {
            throw new InvalidOperationException($"Could not create the user: {created.Status}");
        }

        var clientId = $"umbraco-back-office-{Guid.NewGuid():N}";
        var clientSecret = Guid.NewGuid().ToString("N");
        var saved = await services.GetRequiredService<IBackOfficeUserClientCredentialsManager>()
            .SaveAsync(created.Result.CreatedUser!.Key, clientId, clientSecret);
        if (!saved.Success)
        {
            throw new InvalidOperationException($"Could not save the client credentials: {saved.Result}");
        }

        var client = CreateClient();
        using var response = await client.PostAsync(
            "/umbraco/management/api/v1/security/back-office/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret
            }));
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.GetProperty("access_token").GetString());
        return client;
    });

    /// <summary>Removes every hosted service of Umbraco and Merchello but the one that finishes Umbraco's own start-up.</summary>
    private static void RemoveBackgroundJobs(IServiceCollection services)
    {
        var jobs = services
            .Where(x => x.ServiceType == typeof(IHostedService))
            .Where(x => (x.ImplementationType ?? x.ImplementationFactory?.Method.DeclaringType)?.FullName is { } name &&
                        (name.StartsWith("Umbraco.", StringComparison.Ordinal) || name.StartsWith("Merchello.", StringComparison.Ordinal)) &&
                        !name.EndsWith(".UnattendedUpgradeBackgroundService", StringComparison.Ordinal))
            .ToList();
        foreach (var job in jobs)
        {
            services.Remove(job);
        }
    }

    /// <summary>
    /// Umbraco finishes its package migrations after the host has started, and Merchello creates its tables after
    /// that. Umbraco reports <see cref="RuntimeLevel.Run"/> before its start-up handlers are done, and answers 503
    /// until <see cref="IContentRoutingReadiness.IsReady"/>. Requests sent earlier would fail.
    /// </summary>
    private async Task WaitUntilReadyAsync()
    {
        var runtime = Services.GetRequiredService<IRuntimeState>();
        var umbraco = Services.GetRequiredService<IContentRoutingReadiness>();
        var merchello = Services.GetRequiredService<IMerchelloStartupState>();
        while (runtime.Level != RuntimeLevel.Run || !umbraco.IsReady || !merchello.MigrationCompleted)
        {
            if (runtime.Level == RuntimeLevel.BootFailed || merchello.MigrationFailed)
            {
                throw new InvalidOperationException("The test site did not start.", runtime.BootFailedException);
            }

            await Task.Delay(50);
        }
    }
}
