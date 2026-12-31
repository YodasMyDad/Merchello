using System.Diagnostics;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

public sealed class OneAtATimeTests
{
    [Fact]
    public async Task Work_that_hangs_fails_with_its_name_and_later_work_fails_at_once()
    {
        using var never = new ManualResetEventSlim();
        using var site = new OneAtATime(TimeSpan.FromMilliseconds(200));

        // Blocks its thread, as Umbraco does while it waits for the database.
        var hanging = await Should.ThrowAsync<TimeoutException>(() => site.RunAsync("Create a user", () =>
        {
            never.Wait();
            return Task.CompletedTask;
        }));
        var clock = Stopwatch.StartNew();
        var later = await Should.ThrowAsync<TimeoutException>(() => site.RunAsync("Seed data", () => Task.CompletedTask));
        never.Set();

        hanging.Message.ShouldContain("'Create a user' did not finish");
        later.Message.ShouldContain("'Create a user' never finished");
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Work_runs_one_piece_at_a_time_and_a_failure_does_not_block_the_next_piece()
    {
        using var site = new OneAtATime(TimeSpan.FromMinutes(1));
        await Should.ThrowAsync<InvalidOperationException>(() => site.RunAsync("Fail", () => throw new InvalidOperationException()));

        var running = 0;
        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => site.RunAsync("Count", async () =>
        {
            var now = Interlocked.Increment(ref running);
            await Task.Delay(1);
            Interlocked.Decrement(ref running);
            return now;
        })));

        answers.ShouldAllBe(x => x == 1);
    }
}
