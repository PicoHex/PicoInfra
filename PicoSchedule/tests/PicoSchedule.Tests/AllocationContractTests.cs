namespace PicoSchedule.Tests;

/// <summary>
/// Allocation contracts — the deterministic half of performance. A byte count on
/// the current thread is a fact (unlike a wall-clock budget, which a cross-process
/// parallel run on a loaded machine cannot measure), so these are asserted exactly:
///  - an idle tick allocates NOTHING, whatever the wheel holds;
///  - computing a next-fire time allocates NOTHING, including the interval estimate
///    that resolves two of them.
/// <see cref="NotInParallelAttribute"/> keeps another test's allocation off this
/// thread in the measured window; the measured region itself never awaits.
/// </summary>
[NotInParallel]
public sealed class AllocationContractTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly ScheduleJobOptions Utc = new() { TimeZoneId = "UTC" };

    private sealed class CountingSink : ITriggerSink
    {
        public int Fired;

        public ValueTask FireAsync(
            Guid jobId,
            DateTimeOffset dueUtc,
            IReadOnlyDictionary<string, string?> payload,
            CancellationToken ct
        )
        {
            Interlocked.Increment(ref Fired);
            return default;
        }
    }

    /// <summary>Bytes allocated on THIS thread by one run of <paramref name="action"/>,
    /// after two untimed runs so JIT, tiering and any lazy cache have already happened.</summary>
    private static long BytesPerRun(Action action)
    {
        action();
        action();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Test]
    public async Task IdleFlush_EmptyScheduler_AllocatesNothing()
    {
        var clock = new FakeClock(Start);
        var s = new Scheduler(new SchedulerOptions { Clock = clock, BurstLimit = 1000 });

        var bytes = BytesPerRun(() => s.FlushCoreOnlyAsync(clock.UtcNow).GetAwaiter().GetResult());

        await Assert.That(bytes).IsEqualTo(0);
    }

    [Test]
    public async Task IdleFlush_TenThousandFutureJobs_AllocatesNothing()
    {
        // the production steady state: a tick with 10k jobs, none of them due
        var clock = new FakeClock(Start);
        var sink = new CountingSink();
        var s = new Scheduler(new SchedulerOptions { Clock = clock, BurstLimit = 1000 });
        for (var i = 0; i < 10_000; i++)
            s.Register(Guid.CreateVersion7(), "0 9 * * *", sink, null, Utc); // next fire 09:00, ahead

        var bytes = BytesPerRun(() => s.FlushCoreOnlyAsync(clock.UtcNow).GetAwaiter().GetResult());

        await Assert.That(sink.Fired).IsEqualTo(0);
        await Assert.That(bytes).IsEqualTo(0);
    }

    [Test]
    public async Task NextFire_AllocatesNothing()
    {
        var daily = CronPattern.Parse("0 9 * * *");
        // 09:00:03 — the expensive case: the search walks to tomorrow's 09:00
        var justAfter = new DateTimeOffset(2026, 9, 10, 9, 0, 3, TimeSpan.Zero);

        var bytes = BytesPerRun(() => _ = daily.NextFire(justAfter, TimeZoneInfo.Utc));

        await Assert.That(bytes).IsEqualTo(0);
    }

    [Test]
    public async Task EstimateInterval_AllocatesNothing()
    {
        var daily = CronPattern.Parse("0 9 * * *");
        var justAfter = new DateTimeOffset(2026, 9, 10, 9, 0, 3, TimeSpan.Zero);

        var bytes = BytesPerRun(() => _ = daily.EstimateInterval(justAfter, TimeZoneInfo.Utc));

        await Assert.That(bytes).IsEqualTo(0);
    }
}
