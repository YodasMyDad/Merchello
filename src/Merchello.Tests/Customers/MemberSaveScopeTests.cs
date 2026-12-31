using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using System.Data;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Persistence;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Infrastructure.Scoping;
using Xunit;
using IScope = Umbraco.Cms.Infrastructure.Scoping.IScope;

namespace Merchello.Tests.Customers;

public class MemberSaveScopeTests
{
    private readonly List<string> _steps = [];
    private readonly Mock<ICoreScopeProvider> _scopes = new();
    private readonly Mock<IScopeAccessor> _ambient = new();
    private readonly Mock<IEventAggregator> _events = new();
    private readonly List<IScopedNotificationPublisher?> _publishers = [];

    public MemberSaveScopeTests()
    {
        _scopes.Setup(x => x.CreateCoreScope(
                It.IsAny<IsolationLevel>(), It.IsAny<RepositoryCacheMode>(), It.IsAny<IEventDispatcher?>(),
                It.IsAny<IScopedNotificationPublisher?>(), It.IsAny<bool?>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns((IsolationLevel _, RepositoryCacheMode _, IEventDispatcher? _, IScopedNotificationPublisher? publisher, bool? _, bool _, bool _) =>
            {
                _publishers.Add(publisher);
                _steps.Add("open");
                var scope = new Mock<ICoreScope>();
                scope.Setup(x => x.EagerWriteLock(It.IsAny<TimeSpan>(), It.IsAny<int>())).Callback(() => _steps.Add("lock"));
                scope.Setup(x => x.Complete()).Callback(() => _steps.Add("complete")).Returns(true);
                scope.Setup(x => x.Dispose()).Callback(() => _steps.Add("close"));
                return scope.Object;
            });
        _events.Setup(x => x.Publish<INotification, INotificationHandler>(It.IsAny<IEnumerable<INotification>>()))
            .Callback(() => _steps.Add("publish"));
    }

    [Fact]
    public async Task Sqlite_TakesTheLockBeforeAnythingIsRead()
    {
        (await CreateScope("Microsoft.Data.Sqlite").RunAsync(SaveAsync)).ShouldBe(1);

        _steps.ShouldBe(["open", "lock", "save", "complete", "close"]);
    }

    [Fact]
    public async Task Sqlite_WhatListensToASavedMemberHasTheLockToo()
    {
        await CreateScope("Microsoft.Data.Sqlite").RunAsync(SaveAsync);
        var publisher = _publishers.ShouldHaveSingleItem().ShouldNotBeNull();
        _steps.Clear();

        publisher.Publish(Mock.Of<INotification>());
        publisher.ScopeExit(completed: true);

        _steps.ShouldBe(["open", "lock", "publish", "complete", "close"]);
    }

    [Fact]
    public async Task Sqlite_NothingToAnnounce_TakesNoLock()
    {
        await CreateScope("Microsoft.Data.Sqlite").RunAsync(SaveAsync);
        _steps.Clear();

        _publishers.Single()!.ScopeExit(completed: true);

        _steps.ShouldBeEmpty();
    }

    [Fact]
    public async Task Sqlite_SaveFails_IsNotCompleted()
    {
        await Should.ThrowAsync<InvalidOperationException>(() =>
            CreateScope("Microsoft.Data.Sqlite").RunAsync<int>(() => throw new InvalidOperationException()));

        _steps.ShouldBe(["open", "lock", "close"]);
    }

    [Fact]
    public async Task SqlServer_OnlySaves()
    {
        await CreateScope("Microsoft.Data.SqlClient").RunAsync(SaveAsync);

        _steps.ShouldBe(["save"]);
    }

    [Fact]
    public async Task InsideAnotherScope_OnlySaves()
    {
        _ambient.Setup(x => x.AmbientScope).Returns(Mock.Of<IScope>());

        await CreateScope("Microsoft.Data.Sqlite").RunAsync(SaveAsync);

        _steps.ShouldBe(["save"]);
    }

    private Task<int> SaveAsync()
    {
        _steps.Add("save");
        return Task.FromResult(1);
    }

    private MemberSaveScope CreateScope(string providerName)
    {
        var options = new Mock<IOptionsMonitor<ConnectionStrings>>();
        options.Setup(x => x.CurrentValue).Returns(new ConnectionStrings { ConnectionString = "x", ProviderName = providerName });
        return new MemberSaveScope(_scopes.Object, _ambient.Object, _events.Object, options.Object);
    }
}
