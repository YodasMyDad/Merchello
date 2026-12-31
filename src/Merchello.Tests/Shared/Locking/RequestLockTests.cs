using Merchello.Core.Shared.Locking;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shared.Locking;

public class RequestLockTests
{
    private static readonly Guid Key = Guid.NewGuid();
    private static readonly TimeSpan NestedLimit = TimeSpan.FromSeconds(1);

    private readonly RequestLock _first = new(4, holdsBackNotifications: false, NestedLimit);
    private readonly RequestLock _second = new(4, holdsBackNotifications: true, NestedLimit);
    private readonly RequestLock _third = new(4, holdsBackNotifications: true, NestedLimit);
    private readonly List<string> _log = [];

    [Fact]
    public async Task WhatIsHeldBack_RunsAfterTheOutermostLock_InOrder()
    {
        await _first.ExecuteAsync(Key, async () =>
        {
            HoldBack("before").ShouldBeFalse("the first lock does not hold back");
            await _second.ExecuteAsync(Key, async () =>
            {
                HoldBack("1").ShouldBeTrue();
                await _third.ExecuteAsync(Key, async () =>
                {
                    await Task.Yield();
                    HoldBack("2").ShouldBeTrue();
                }, default);
                HoldBack("3").ShouldBeTrue();
                _log.Add("work done");
            }, default);
            _log.Add("after");
        }, default);

        _log.ShouldBe(["work done", "1", "2", "3", "after"]);
        HeldLock.IsAnyHeld.ShouldBeFalse();
    }

    [Fact]
    public async Task WhatIsHeldBack_RunsWithoutTheLock()
    {
        await _second.ExecuteAsync(Key, () =>
        {
            HeldLock.TryHoldBack(async () =>
            {
                HeldLock.IsAnyHeld.ShouldBeFalse();
                (await Together.StartRequest(() => _second.GetStripe(Key).WaitAsync(TimeSpan.FromSeconds(5)))).ShouldBeTrue();
                _second.GetStripe(Key).Release();
                _log.Add("free");
            });
            return Task.CompletedTask;
        }, default);

        _log.ShouldBe(["free"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheWorkFailsOrIsCancelled_WhatIsHeldBackStillRuns_AndTheErrorIsKept(bool isCancelled)
    {
        Exception error = isCancelled ? new OperationCanceledException("outer") : new InvalidOperationException("outer");

        var thrown = await Should.ThrowAsync<Exception>(() => _second.ExecuteAsync(Key, async () =>
        {
            HoldBack("1");
            HeldLock.TryHoldBack(() => throw new InvalidOperationException("at once"));
            HeldLock.TryHoldBack(async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("later");
            });
            HoldBack("2");
            await Task.Yield();
            throw error;
        }, default));

        // A cancelled task can give a new exception of the same kind
        (thrown == error || isCancelled && thrown is OperationCanceledException).ShouldBeTrue(thrown.ToString());
        _log.ShouldBe(["1", "2"]);
        _second.GetStripe(Key).CurrentCount.ShouldBe(1);
    }

    [Fact]
    public async Task WorkThatHeldBackWorkStarts_CanLockAgain_AndHoldBackAgain()
    {
        await _second.ExecuteAsync(Key, () =>
        {
            HeldLock.TryHoldBack(async () =>
            {
                _log.Add("1");
                HoldBack("not held back").ShouldBeFalse();
                await _second.ExecuteAsync(Key, () =>
                {
                    HoldBack("1b").ShouldBeTrue();
                    _log.Add("1a");
                    return Task.CompletedTask;
                }, default);
            });
            HoldBack("2");
            return Task.CompletedTask;
        }, default);

        _log.ShouldBe(["1", "1a", "1b", "2"]);
    }

    [Fact]
    public async Task ALockTheRequestHas_CanBeTakenAgain()
    {
        var work = _second.ExecuteAsync(Key, () => _third.ExecuteAsync(Key, () => _second.ExecuteAsync(Key, () => Task.FromResult(7), default), default), default);

        (await work.WaitAsync(TimeSpan.FromSeconds(5))).ShouldBe(7);
        _second.GetStripe(Key).CurrentCount.ShouldBe(1);
        _third.GetStripe(Key).CurrentCount.ShouldBe(1);
    }

    [Fact]
    public async Task TwoRequests_DoNotShareALock()
    {
        var isInside = 0;
        var most = 0;
        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Together.StartRequest(() => _second.ExecuteAsync(Key, async () =>
        {
            most = Math.Max(most, Interlocked.Increment(ref isInside));
            await Task.Delay(1);
            Interlocked.Decrement(ref isInside);
            return true;
        }, default))));

        most.ShouldBe(1);
    }

    /// <summary>Work nobody waits for keeps the async flow in which it started, also after the lock is released.</summary>
    [Fact]
    public async Task WorkThatGoesOnAfterTheRelease_DoesNotSeeTheLock()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var onTimer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(bool IsHeld, bool IsHeldBack)>? background = null;
        Timer? timer = null;

        await _second.ExecuteAsync(Key, async () =>
        {
            background = Task.Run(async () =>
            {
                await release.Task;
                return (HeldLock.IsAnyHeld, HoldBack("too late"));
            });
            timer = new Timer(async _ =>
            {
                await release.Task;
                onTimer.TrySetResult(HeldLock.IsAnyHeld);
            }, null, 0, Timeout.Infinite);
            await Task.Yield();
        }, default);
        HeldLock.IsAnyHeld.ShouldBeFalse();
        release.SetResult();

        (await background!).ShouldBe((false, false));
        (await onTimer.Task).ShouldBeFalse();
        await timer!.DisposeAsync();
        _log.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACancelledWait_LeavesNothingBehind()
    {
        await _second.GetStripe(Key).WaitAsync();
        using var cancel = new CancellationTokenSource(50);

        await Should.ThrowAsync<OperationCanceledException>(() => _second.ExecuteAsync(Key, () => Task.CompletedTask, cancel.Token));

        HeldLock.IsAnyHeld.ShouldBeFalse();
        _second.GetStripe(Key).CurrentCount.ShouldBe(0);
    }

    [Fact]
    public async Task AWaitForASecondLock_Ends_AndGoesOnOnlyWhereTheDatabaseProtectsTheSameData()
    {
        await _third.GetStripe(Key).WaitAsync();
        var hasRun = false;

        var fails = Together.StartRequest(() => _second.ExecuteAsync(Key, () => _third.ExecuteAsync(Key, () =>
        {
            hasRun = true;
            return Task.FromResult(true);
        }, default), default));
        var goesOn = Together.StartRequest(() => _first.ExecuteAsync(Key, () => _third.ExecuteAsync(Key, () => Task.FromResult(true), default, NullLogger.Instance), default));

        await Should.ThrowAsync<LockBusyException>(() => fails.WaitAsync(TimeSpan.FromSeconds(20)));
        hasRun.ShouldBeFalse();
        (await goesOn.WaitAsync(TimeSpan.FromSeconds(20))).ShouldBeTrue();
        _third.GetStripe(Key).CurrentCount.ShouldBe(0, "the lock of the other request must stay taken");
        _second.GetStripe(Key).CurrentCount.ShouldBe(1);
    }

    [Fact]
    public async Task WorkThatFollowsOnAPayment_WaitsLonger_AndOnlyThatWork()
    {
        var busy = new RequestLock(4, holdsBackNotifications: true, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(20));
        await busy.GetStripe(Key).WaitAsync();

        await _first.ExecuteAsync(Key, async () =>
        {
            var followUp = FollowUpAsync();
            await Should.ThrowAsync<LockBusyException>(() => busy.ExecuteAsync(Key, () => Task.FromResult(true), default));
            followUp.IsCompleted.ShouldBeFalse();

            busy.GetStripe(Key).Release();
            (await followUp.WaitAsync(TimeSpan.FromSeconds(20))).ShouldBeTrue();
        }, default);

        async Task<bool> FollowUpAsync()
        {
            RequestLock.StartFollowUp();
            return await busy.ExecuteAsync(Key, () => Task.FromResult(true), default);
        }
    }

    [Fact]
    public async Task TwoRequestsThatWaitForEachOther_BothEnd()
    {
        using var both = new CountdownEvent(2);

        var outcomes = await Task.WhenAll(CrossAsync(_second, _third), CrossAsync(_third, _second)).WaitAsync(TimeSpan.FromSeconds(20));

        outcomes.ShouldContain(true);
        _second.GetStripe(Key).CurrentCount.ShouldBe(1);
        _third.GetStripe(Key).CurrentCount.ShouldBe(1);

        Task<bool> CrossAsync(RequestLock outer, RequestLock inner) => Together.StartRequest(async () =>
        {
            try
            {
                return await outer.ExecuteAsync(Key, async () =>
                {
                    both.Signal();
                    await Task.Run(both.Wait);
                    return await inner.ExecuteAsync(Key, () => Task.FromResult(true), default, NullLogger.Instance);
                }, default);
            }
            catch (LockBusyException)
            {
                return false;
            }
        });
    }

    [Fact]
    public async Task SeveralKeys_AreAlwaysLockedInTheSameOrder()
    {
        var keys = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToList();
        var locks = new RequestLock(4, holdsBackNotifications: true);

        var all = Task.WhenAll(Enumerable.Range(0, 40).Select(i => Together.StartRequest(async () =>
        {
            await locks.ExecuteAllAsync(i % 2 == 0 ? keys : keys.AsEnumerable().Reverse(), () => Task.Delay(1), default);
            return true;
        })));

        (await all.WaitAsync(TimeSpan.FromSeconds(20))).ShouldAllBe(done => done);
    }

    private bool HoldBack(string text) => HeldLock.TryHoldBack(() =>
    {
        _log.Add(text);
        return Task.CompletedTask;
    });
}
