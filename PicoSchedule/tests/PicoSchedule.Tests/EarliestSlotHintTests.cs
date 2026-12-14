namespace PicoSchedule.Tests;

/// <summary>
/// Guards the wheel's <c>_earliestSlot</c> hint, which exists so an idle tick can answer without
/// enumerating the wheel (that enumeration allocated 56-200 B per tick depending on tree height).
/// </summary>
/// <remarks>
/// The hint is only ever a <b>lower bound</b>: null means "unknown, must scan", and a non-null value
/// may be earlier than the true minimum but never later. <c>AddToSlot</c> therefore establishes it
/// when the add is what made the wheel non-empty, and otherwise may only LOWER it.
/// <para>
/// Dropping the lowering branch is invisible to the rest of this suite: it was sabotaged during the
/// optimisation and all 79 tests stayed green. The bug it produces is a <b>silently skipped job</b> —
/// a nearer fire time registered after a farther one is never seen by any later tick — so it needs a
/// test that names the scenario. This is that test.
/// </para>
/// </remarks>
public sealed class EarliestSlotHintTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 10, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task NearerJobRegisteredAfterAFarOne_IsStillFired()
    {
        var clock = new FakeClock(Start);
        var sink = new CountingSink();
        var scheduler = new Scheduler(new SchedulerOptions { Clock = clock, BurstLimit = 100 });

        // Far job first, on an empty wheel: this is what ESTABLISHES the hint.
        // "0 0 1 1 *" is Jan 1 - months away, so the hint now points far into the future.
        scheduler.Register(Guid.CreateVersion7(), "0 0 1 1 *", sink);

        // Nearer job second: the wheel is no longer empty, so the hint can only be LOWERED.
        // Without that lowering the tick below believes nothing is due and the job never runs.
        scheduler.Register(Guid.CreateVersion7(), "* * * * *", sink);

        clock.Advance(TimeSpan.FromSeconds(90)); // 00:01:30 - the near job's first fire is due
        await scheduler.FlushCoreOnlyAsync(clock.UtcNow);
        await Task.Delay(200); // let the fired callback complete

        await Assert
            .That(sink.Fired)
            .IsEqualTo(1)
            .Because(
                "a job nearer than the established hint must not be skipped by every later tick"
            );
    }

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
}
