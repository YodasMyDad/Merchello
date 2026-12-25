using System.Threading.Channels;
using Merchello.Core.Caching.Models;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Caching.Services;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Serialization;
using Umbraco.Cms.Core.Sync;
using Xunit;

namespace Merchello.Tests.Caching.Services;

/// <summary>
/// Data that was read before an invalidation must not be stored after it. Each test changes and invalidates while the
/// first caller is still loading.
/// </summary>
public class CacheServiceInvalidationDuringLoadTests
{
    private const string Key = "merchello:AvailableCountries:uk";
    private const string Tag = "locations";

    private readonly AppCaches _appCaches = new(
        new ObjectCacheAppCache(),
        NoAppCache.Instance,
        new IsolatedCaches(_ => new ObjectCacheAppCache()));

    private readonly CacheService _cache;
    private string _database = "old";

    public CacheServiceInvalidationDuringLoadTests() =>
        _cache = new CacheService(_appCaches, Options.Create(new CacheOptions { DefaultTtlSeconds = 300 }));

    public static TheoryData<string> Invalidations => ["tag", "tag in capitals", "key", "start of key", "tag from another server", "key from another server", "clear all"];

    [Theory]
    [MemberData(nameof(Invalidations))]
    public async Task InvalidatedDuringLoad_TheNextCallerGetsTheNewData(string invalidation)
    {
        var first = await _cache.GetOrCreateAsync(Key, LoadWhileDataChangesAsync, tags: [Tag]);
        var second = await _cache.GetOrCreateAsync(Key, ReadAsync, tags: [Tag]);

        first.ShouldBe("old");
        second.ShouldBe("new");

        async Task<string> LoadWhileDataChangesAsync(CancellationToken ct)
        {
            var read = await ReadAsync(ct);
            _database = "new";
            await InvalidateAsync(invalidation);
            return read;
        }
    }

    [Fact]
    public async Task InvalidatedDuringLoad_ACallerThatWaitedForTheLoadGetsTheNewData()
    {
        var hasRead = new TaskCompletionSource();
        var mayReturn = new TaskCompletionSource();
        var first = _cache.GetOrCreateAsync(Key, async ct =>
        {
            var read = await ReadAsync(ct);
            hasRead.SetResult();
            await mayReturn.Task;
            return read;
        }, tags: [Tag]);
        await hasRead.Task;

        _database = "new";
        await _cache.RemoveByTagAsync(Tag);
        var second = _cache.GetOrCreateAsync(Key, ReadAsync, tags: [Tag]);
        mayReturn.SetResult();

        (await first).ShouldBe("old");
        (await second).ShouldBe("new");
    }

    [Theory]
    [InlineData("another tag")]
    [InlineData("another key")]
    public async Task UnrelatedInvalidationDuringLoad_TheResultIsKept(string invalidation)
    {
        var loads = 0;

        for (var i = 0; i < 2; i++)
        {
            await _cache.GetOrCreateAsync(Key, async _ =>
            {
                loads++;
                await (invalidation == "another tag" ? _cache.RemoveByTagAsync("upsells") : _cache.RemoveAsync("merchello:AvailableCountries:us"));
                return "value";
            }, tags: [Tag]);
        }

        loads.ShouldBe(1);
    }

    [Fact]
    public async Task AfterALoad_AlsoAFailedOne_NothingElseStaysInTheCache()
    {
        await Should.ThrowAsync<InvalidOperationException>(() => _cache.GetOrCreateAsync<string>(
            Key,
            _ => throw new InvalidOperationException("database"),
            tags: [Tag]));
        _appCaches.RuntimeCache.SearchByKey(string.Empty).ShouldBeEmpty();

        await _cache.GetOrCreateAsync(Key, ReadAsync, tags: [Tag]);
        _appCaches.RuntimeCache.SearchByKey(string.Empty).ShouldHaveSingleItem().ShouldBe("old");

        await _cache.RemoveByTagAsync(Tag);
        _appCaches.RuntimeCache.SearchByKey(string.Empty).ShouldBeEmpty();
    }

    [Fact]
    public async Task ReadersAndAChangeAtOnce_OldDataNeverStays()
    {
        for (var round = 1; round <= 500; round++)
        {
            // Without this the readers find the value of the round before and nobody loads.
            await _cache.RemoveAsync(Key);
            var hasRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => _cache.GetOrCreateAsync(Key, async ct =>
            {
                var read = await ReadAsync(ct);
                hasRead.TrySetResult();
                await Task.Yield();
                return read;
            }, tags: [Tag]))).ToList();

            // The change runs next to the rest of the load, so the clear lands before, during or after the insert.
            await hasRead.Task;
            Volatile.Write(ref _database, $"round {round}");
            await _cache.RemoveByTagAsync(Tag);
            await Task.WhenAll(readers);

            (await _cache.GetOrCreateAsync(Key, ReadAsync, tags: [Tag])).ShouldBe($"round {round}");
        }
    }

    /// <summary>
    /// A catalogue import clears the tag faster than one load takes, so no load is ever stored. This counts loads and not
    /// time: every caller gets the result of the running load or of the next one, however many callers wait.
    /// </summary>
    [Fact]
    public async Task InvalidatedDuringEveryLoad_CallersShareTheNextLoadInsteadOfLoadingOneAfterAnother()
    {
        const int rounds = 20;
        const int callersPerRound = 10;
        var loads = Channel.CreateUnbounded<TaskCompletionSource<int>>();
        var loadCount = 0;
        var afterTheClear = new List<Task<int>> { GetAsync() };
        var running = await NextLoadAsync();

        for (var round = 1; round <= rounds; round++)
        {
            // These came before the clear, so the running load is new enough for them.
            var beforeTheClear = Enumerable.Range(0, callersPerRound).Select(_ => GetAsync()).ToList();
            await _cache.RemoveByTagAsync(Tag);
            var waitForThisLoad = afterTheClear.Concat(beforeTheClear).ToList();
            afterTheClear = Enumerable.Range(0, callersPerRound).Select(_ => GetAsync()).ToList();

            running.SetResult(round);

            (await Task.WhenAll(waitForThisLoad).WaitAsync(TimeSpan.FromSeconds(30))).ShouldAllBe(x => x == round);
            running = await NextLoadAsync();
            afterTheClear.ShouldAllBe(x => !x.IsCompleted);
            loadCount.ShouldBe(round + 1);
        }

        running.SetResult(rounds + 1);
        (await Task.WhenAll(afterTheClear).WaitAsync(TimeSpan.FromSeconds(30))).ShouldAllBe(x => x == rounds + 1);
        loadCount.ShouldBe(rounds + 1);

        // Nothing was cleared during the last load, so that one is stored.
        (await GetAsync()).ShouldBe(rounds + 1);

        Task<int> GetAsync() => _cache.GetOrCreateAsync(Key, _ =>
        {
            Interlocked.Increment(ref loadCount);
            var load = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            loads.Writer.TryWrite(load);
            return load.Task;
        }, tags: [Tag]);

        async Task<TaskCompletionSource<int>> NextLoadAsync() =>
            await loads.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenTheLoadingCallerIsCancelledOrFails_TheOthersShareOneNewLoad(bool isCancelled)
    {
        using var cancellation = new CancellationTokenSource();
        var hasStarted = new TaskCompletionSource();
        var mayFail = new TaskCompletionSource();
        var loads = 0;
        var first = _cache.GetOrCreateAsync(Key, async ct =>
        {
            hasStarted.SetResult();
            await mayFail.Task.WaitAsync(ct);
            return await Task.FromException<string>(new InvalidOperationException("database"));
        }, tags: [Tag], cancellationToken: cancellation.Token);
        await hasStarted.Task;
        await _cache.RemoveByTagAsync(Tag);
        var others = Enumerable.Range(0, 5).Select(_ => _cache.GetOrCreateAsync(Key, async ct =>
        {
            Interlocked.Increment(ref loads);
            await _cache.RemoveByTagAsync(Tag, ct);
            return "value";
        }, tags: [Tag])).ToList();

        if (isCancelled)
        {
            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => first);
        }
        else
        {
            mayFail.SetResult();
            await Should.ThrowAsync<InvalidOperationException>(() => first);
        }

        (await Task.WhenAll(others).WaitAsync(TimeSpan.FromSeconds(30))).ShouldAllBe(x => x == "value");
        loads.ShouldBe(1);
    }

    [Fact]
    public async Task WhenAWaitingCallerIsCancelled_TheLoadAndTheOtherCallersGoOn()
    {
        using var cancellation = new CancellationTokenSource();
        var load = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _cache.GetOrCreateAsync(Key, _ => load.Task, tags: [Tag]);
        var cancelled = _cache.GetOrCreateAsync(Key, _ => load.Task, tags: [Tag], cancellationToken: cancellation.Token);
        var third = _cache.GetOrCreateAsync(Key, _ => load.Task, tags: [Tag]);

        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled);
        load.SetResult("value");

        (await first).ShouldBe("value");
        (await third).ShouldBe("value");
    }

    private Task<string> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Volatile.Read(ref _database));

    private Task InvalidateAsync(string invalidation)
    {
        switch (invalidation)
        {
            case "tag":
                return _cache.RemoveByTagAsync(Tag);
            case "tag in capitals":
                return _cache.RemoveByTagAsync(" LOCATIONS ");
            case "key":
                return _cache.RemoveAsync(Key);
            case "start of key":
                return _cache.RemoveAsync("merchello:AvailableCountries");
            case "tag from another server":
                ReceiveFromAnotherServer(new MerchelloCachePayload { Tag = Tag });
                return Task.CompletedTask;
            case "key from another server":
                ReceiveFromAnotherServer(new MerchelloCachePayload { Keys = [Key] });
                return Task.CompletedTask;
            default:
                ReceiveFromAnotherServer(new MerchelloCachePayload { ClearAll = true });
                return Task.CompletedTask;
        }
    }

    private void ReceiveFromAnotherServer(MerchelloCachePayload payload)
    {
        var notificationFactory = new Mock<ICacheRefresherNotificationFactory>();
        notificationFactory
            .Setup(x => x.Create<MerchelloCacheRefresherNotification>(It.IsAny<object>(), It.IsAny<MessageType>()))
            .Returns((object message, MessageType type) => new MerchelloCacheRefresherNotification(message, type));

        new MerchelloCacheRefresher(
            _appCaches,
            Mock.Of<IJsonSerializer>(),
            Mock.Of<IEventAggregator>(),
            notificationFactory.Object).Refresh([payload]);
    }
}
