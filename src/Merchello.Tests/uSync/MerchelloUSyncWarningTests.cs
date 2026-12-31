using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.Shared.Services;
using Merchello.uSync.Handlers;
using Merchello.uSync.Models;
using Merchello.uSync.Services;
using Merchello.uSync.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using uSync.BackOffice;
using Xunit;

namespace Merchello.Tests.uSync;

public class MerchelloUSyncWarningTests
{
    [Fact]
    public async Task WarningOfAnImport_IsInTheResultListAndInTheLog()
    {
        const string warning = "Email 'Order': the template file 'OurOwn.cshtml' does not exist on this site.";
        var service = new Mock<IMerchelloUSyncService>();
        service.Setup(x => x.ImportFromFolderAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new MerchelloUSyncRunSummary
        {
            Files = [new MerchelloUSyncFileResult { FileName = "de.json", Diff = new ConfigSyncDiffResultDto { UpdateCount = 1, Warnings = [warning] } }]
        });
        var log = new List<string>();
        var logger = new Mock<ILogger<MerchelloUSyncLifecycleHandler>>();
        logger.Setup(x => x.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        logger.Setup(x => x.Log(It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(new InvocationAction(i => log.Add($"{i.Arguments[2]}")));
        var startup = new MerchelloStartupState();
        startup.MarkMigrationSucceeded();
        var status = new MerchelloUSyncImportStatus();
        status.MarkStarted();
        var services = new ServiceCollection();
        services.AddScoped(_ => service.Object);
        var provider = services.BuildServiceProvider();
        var handler = ActivatorUtilities.CreateInstance<MerchelloUSyncLifecycleHandler>(
            provider, provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new MerchelloUSyncOptions()), logger.Object, startup, status);
        var actions = new List<uSyncAction>();

        await handler.HandleAsync(new uSyncImportCompletedNotification(actions, "All"), CancellationToken.None);

        actions.ShouldHaveSingleItem().Message!.ShouldContain(warning);
        log.ShouldContain(x => x.Contains("de.json") && x.Contains(warning));
    }
}
