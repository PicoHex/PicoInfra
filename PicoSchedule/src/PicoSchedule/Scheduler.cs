namespace PicoSchedule;

/// <summary>
/// Embedded in-memory scheduler — the timing-wheel core (framework spec §5).
/// THE WHEEL IS THE FACT STORE: slot-entries hold the full registration
/// (job/sink/payload/pattern); a reverse index keeps O(1) management ops.
/// Persistence, audit and recovery belong to the host; the scheduler only
/// accepts registrations. Lifecycle is ONE-SHOT: Start once, Stop once;
/// a host restart creates a new instance.
/// </summary>
public sealed class Scheduler
{
    private readonly SchedulerOptions _options;
    private readonly ITimeProvider _clock;
    private readonly Action<ScheduleLogEntry>? _log;

    // Timing wheel: UTC minute slot → entries that fire in that minute.
    // Absolute keys are unbounded — weekly/monthly patterns are plain keys
    // (no ring overflow, no hierarchy needed).
    private readonly SortedDictionary<long, List<JobEntry>> _wheel = new();

    /// <summary>Smallest slot key on the wheel, or null when that is UNKNOWN —
    /// either the wheel is empty or the slot this named has just been emptied.
    /// A hint, never an authority: null means "must scan", and every write to the
    /// wheel keeps a non-null value true (<see cref="AddToSlot"/> lowers it,
    /// <see cref="RemoveFromSlot"/> forgets it when it names the cleared slot).
    /// It exists so a tick that cannot have anything due — the steady state, every
    /// job sitting in a future slot — answers without enumerating the wheel, and
    /// enumerating a <see cref="SortedDictionary{TKey,TValue}"/> allocates an
    /// iterator stack sized by the tree's height (measured: 56 B empty, 72 B for
    /// one slot, 200 B for a thousand) on every single tick.</summary>
    private long? _earliestSlot;

    // Reverse index: jobId → (slot key (null = parked stub), entry object).
    private readonly Dictionary<Guid, (long? Slot, JobEntry Entry)> _byJobId = new();
    private readonly Dictionary<Guid, string> _expressionText = new();
    private readonly Dictionary<Guid, GraceMode> _graceModes = new();
    private readonly Dictionary<Guid, TimeSpan> _fixedGraces = new();

    /// <summary>
    /// Budget of each of the two bounded waits in <see cref="StopAsync"/> — the tick-loop join and
    /// then the in-flight sink drain. Unchanged from the <c>WaitAsync(TimeSpan.FromSeconds(5))</c>
    /// it replaced: each wait gets its own five seconds, the second one starting after the first.
    /// </summary>
    /// <remarks>
    /// An instance member, not a constant, so a test can shrink the window without affecting a test
    /// that runs in parallel — the same reason <c>SvcContainer.HostedSvcStopTimeout</c> is one.
    /// </remarks>
    internal TimeSpan StopJoinBudget { get; set; } = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private IReadOnlyList<JobSnapshot> _snapshot = Array.Empty<JobSnapshot>();
    private DateTimeOffset _lastFlushedUtc = DateTimeOffset.MinValue;
    private volatile bool _running;
    private bool _stopped;
    private CancellationTokenSource? _loopCts;

    public Scheduler(SchedulerOptions options)
    {
        _options = options;
        _clock = options.Clock ?? new SystemClock();
        _log = options.Log;
    }

    /// <summary>CQS read snapshot — never blocks long, never throws. Built
    /// lazily: management ops mark the cache dirty instead of rebuilding O(N)
    /// on every mutation (10k-batch registration stays O(N²)-free).</summary>
    public IReadOnlyList<JobSnapshot> Snapshot
    {
        get
        {
            lock (_gate)
            {
                if (_snapshotCache is null || _dirty)
                {
                    SnapshotRebuilds++;
                    _snapshotCache = BuildSnapshot();
                    _dirty = false;
                }
                return _snapshotCache;
            }
        }
    }

    private IReadOnlyList<JobSnapshot>? _snapshotCache;
    private bool _dirty;

    private IReadOnlyList<JobSnapshot> BuildSnapshot()
    {
        var snap = new JobSnapshot[_byJobId.Count];
        var i = 0;
        foreach (var (id, pair) in _byJobId)
            snap[i++] = pair.Entry.ToSnapshot(_expressionText[id]);
        return snap;
    }

    /// <summary>True while the background tick loop is alive. A loop that ended
    /// (stopped, or faulted) reads false, so a host can notice a scheduler that
    /// would otherwise go silent forever (review finding 1).</summary>
    public bool IsRunning => _running && _loopTask is { IsCompleted: false };

    /// <summary>Starts the background tick loop. One-shot lifecycle: only
    /// valid before the first Stop — a stopped scheduler cannot be restarted
    /// (a host restart creates a new instance).</summary>
    public void Start()
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_stopped)
                throw new InvalidOperationException(
                    "scheduler was stopped — lifecycle is one-shot; create a new instance"
                );
            if (_running)
                throw new InvalidOperationException("scheduler already started");
            _running = true;
            cts = _loopCts = new CancellationTokenSource();
        }
        // Capture the source locally: StopAsync nulls _loopCts, and a
        // start-then-immediate-stop race must not NRE inside the loop lambda.
        var loop = Task.Run(() => RunLoopAsync(cts.Token));
        _loopTask = loop;
        // OBSERVE the loop task: the host never awaits it, so a fault used to
        // vanish and the scheduler simply stopped firing (review finding 1). The
        // loop contains per-tick failures itself; this surfaces anything that
        // still escaped, at the same moment IsRunning turns false.
        _ = loop.ContinueWith(
            static (completed, state) =>
            {
                var scheduler = (Scheduler)state!;
                if (completed.IsFaulted)
                    scheduler.TryLog(
                        Guid.Empty,
                        "Critical",
                        $"tick loop faulted: {completed.Exception?.GetBaseException().Message}"
                    );
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    /// <summary>Stops the loop and waits for in-flight sink calls to finish
    /// (bounded wait, then abandons and logs).</summary>
    public async ValueTask StopAsync()
    {
        CancellationTokenSource? cts;
        Task? loop;
        lock (_gate)
        {
            _stopped = true;
            cts = _loopCts;
            loop = _loopTask;
            _running = false;
            _loopCts = null;
        }
        cts?.Cancel();
        if (loop is not null)
        {
            // Bounded by a ShutdownDeadline, not by WaitAsync(TimeSpan): a timer is ThreadPool work,
            // so under a starved pool the join did not end at its 5 s (docs/release-notes/
            // v2026.11.0.md, "Deadlines a starved ThreadPool does not honour"). The cancel comes
            // from a dedicated watchdog thread and this continuation is inlined onto it, so the
            // caller's StopAsync still does not block and the loop is still abandoned at the budget.
            using var budget = ShutdownDeadline.CancelAt(StopJoinBudget);
            try
            {
                await loop.WaitAsync(budget.Token);
            }
            catch (OperationCanceledException) when (budget.IsExpired)
            {
                TryLog(Guid.Empty, "Warn", "stop wait timed out");
            }
        }
        cts?.Dispose(); // cancel → join → dispose: token source never outlives the loop wait
        // Wait for in-flight sinks (bounded) — UNCONDITIONAL: sinks started
        // via test/manual flush paths are drained even when the loop never ran.
        List<Task> inFlight;
        lock (_gate)
        {
            inFlight = _inFlightTasks.Values.ToList();
        }
        if (inFlight.Count > 0)
        {
            // Its own budget, started after the join above — same 5 s per wait as the
            // WaitAsync(TimeSpan) spells it replaces. See the join above for why it is not a timer.
            using var inFlightBudget = ShutdownDeadline.CancelAt(StopJoinBudget);
            try
            {
                await Task.WhenAll(inFlight).WaitAsync(inFlightBudget.Token);
            }
            catch (OperationCanceledException) when (inFlightBudget.IsExpired)
            {
                TryLog(Guid.Empty, "Warn", "in-flight sink wait timed out");
            }
            catch
            {
                // sink failures are already recorded per job; ignore here
            }
        }
    }

    /// <summary>Registers (or overwrites) a job. A repeated jobId REPLACES the
    /// entry — new lifecycle: nextFire recomputed, failure counters cleared,
    /// in-flight callbacks from the old entry are not recalled (host-side
    /// idempotency via dueUtc). The jobId is host-provided (power idempotent
    /// re-registration after a host restart).</summary>
    public Guid Register(
        Guid jobId,
        string cronExpression,
        ITriggerSink sink,
        IReadOnlyDictionary<string, string?>? payload = null,
        ScheduleJobOptions? options = null
    )
    {
        var opts = options ?? new ScheduleJobOptions();
        var cron = CronPattern.Parse(cronExpression); // throws ArgumentException
        var tz = opts.ResolvedTz;
        // Next-fire is computed BEFORE the wheel is touched, and outside _gate
        // (the search is the expensive part). The overwrite path used to remove
        // the old entry first: when this computation threw, _byJobId still
        // pointed at an entry that was no longer in the wheel, so Snapshot
        // reported the job enabled with a next-fire that could never happen
        // (review finding 3).
        ThrowIfNextFireBombed(jobId);
        var next = NextFireTracked(cron, _clock.UtcNow, tz);
        var entry = new JobEntry
        {
            JobId = jobId,
            Sink = sink,
            Payload = payload ?? new Dictionary<string, string?>(),
            Cron = cron,
            Tz = tz,
            Enabled = opts.Enabled,
            NextFireUtc = next,
        };

        lock (_gate)
        {
            if (_byJobId.TryGetValue(jobId, out var existing))
            {
                // Overwrite: the replacement's next-fire is already known, so
                // the old entry is swapped out with no window in which the job
                // is unscheduled (empty-slot pruning happens inside the helper).
                RemoveFromSlot(existing.Slot, existing.Entry);
            }
            var slot = SlotOf(next);
            AddToSlot(slot, entry);
            _byJobId[jobId] = (slot, entry);
            _expressionText[jobId] = cronExpression;
            _graceModes[jobId] = opts.Grace;
            if (opts.FixedGrace is { } fg)
                _fixedGraces[jobId] = fg;
            else
                _fixedGraces.Remove(jobId);
            MarkDirty();
        }
        return jobId;
    }

    /// <summary>Pause: the entry leaves the wheel; the reverse index keeps a
    /// stub (Enabled=false, failure counters preserved — paused time does not
    /// count failures). In-flight callbacks from the old entry keep running
    /// (already-published fires are not recalled).</summary>
    public void Pause(Guid jobId)
    {
        lock (_gate)
        {
            if (!_byJobId.TryGetValue(jobId, out var existing))
                return; // silent
            RemoveFromSlot(existing.Slot, existing.Entry);
            existing.Entry.Enabled = false;
            _byJobId[jobId] = (null, existing.Entry);
            MarkDirty();
        }
    }

    /// <summary>Resume: recomputes nextFire from NOW (the paused window is
    /// skipped — no backlog) and re-enters the wheel. Unknown jobId: silent.</summary>
    public void Resume(Guid jobId)
    {
        lock (_gate)
        {
            if (!_byJobId.TryGetValue(jobId, out var existing))
                return; // silent
            // Compute before flipping Enabled: a throw must leave the stub PAUSED,
            // not "enabled with a next-fire that is not on the wheel" — the same
            // invariant as Register (review finding 3).
            ThrowIfNextFireBombed(jobId);
            var next = NextFireTracked(existing.Entry.Cron, _clock.UtcNow, existing.Entry.Tz);
            existing.Entry.Enabled = true;
            existing.Entry.NextFireUtc = next;
            existing.Entry.IntervalEstimate = null; // new fire cycle — recompute lazily
            var slot = SlotOf(next);
            AddToSlot(slot, existing.Entry);
            _byJobId[jobId] = (slot, existing.Entry);
            MarkDirty();
        }
    }

    /// <summary>Reschedule: recompiles the pattern, recomputes nextFire and
    /// moves the entry to the new slot. Invalid pattern throws and leaves the
    /// entry untouched.</summary>
    public void Reschedule(Guid jobId, string newCronExpression)
    {
        var cron = CronPattern.Parse(newCronExpression); // throws first
        lock (_gate)
        {
            if (!_byJobId.TryGetValue(jobId, out var existing))
                return; // silent
            // Compute before the wheel is touched — "invalid pattern throws and
            // leaves the entry untouched" must hold for a NextFire throw too
            // (review finding 3, same invariant).
            ThrowIfNextFireBombed(jobId);
            var next = NextFireTracked(cron, _clock.UtcNow, existing.Entry.Tz);
            RemoveFromSlot(existing.Slot, existing.Entry);
            existing.Entry.Cron = cron;
            existing.Entry.NextFireUtc = next;
            existing.Entry.IntervalEstimate = null; // cron changed — stale estimate
            var slot = SlotOf(next);
            AddToSlot(slot, existing.Entry);
            _byJobId[jobId] = (slot, existing.Entry);
            _expressionText[jobId] = newCronExpression;
            MarkDirty();
        }
    }

    /// <summary>Removes the job entirely (wheel slot and reverse index).</summary>
    public void Unregister(Guid jobId)
    {
        lock (_gate)
        {
            if (!_byJobId.TryGetValue(jobId, out var existing))
                return; // unknown jobId: silent (contract)
            RemoveFromSlot(existing.Slot, existing.Entry);
            _byJobId.Remove(jobId);
            _expressionText.Remove(jobId);
            _graceModes.Remove(jobId);
            _fixedGraces.Remove(jobId);
            MarkDirty();
        }
    }

    /// <summary>Internal: run one flush WITHOUT waiting for sinks (used by
    /// tests that hold sinks in-flight; production loops use this too).</summary>
    internal Task FlushCoreOnlyAsync(DateTimeOffset nowUtc, CancellationToken ct = default) =>
        FlushCoreAsync(nowUtc, ct);

    /// <summary>Internal test hook — runs one full flush AND waits for the
    /// sinks it started (deterministic assertions). The production tick loop
    /// calls <see cref="FlushCoreAsync"/> without waiting (fire-and-forget
    /// sink execution, spec §8).</summary>
    internal async Task FlushNowAsync(DateTimeOffset? nowUtc = null, CancellationToken ct = default)
    {
        await FlushCoreAsync(nowUtc ?? _clock.UtcNow, ct);
        Task[] started;
        lock (_gate)
        {
            started = _inFlightTasks.Values.ToArray();
        }
        if (started.Length > 0)
        {
            try
            {
                await Task.WhenAll(started);
            }
            catch
            {
                // sink failures are recorded per job inside the fire task
            }
        }
    }

    private async Task FlushCoreAsync(DateTimeOffset now, CancellationToken ct)
    {
        // Every buffer below is null-until-needed rather than allocated up front.
        // The steady-state tick — 10k registered jobs, every one of them in a
        // future slot — now leaves this method having created no object at all.
        // The three `new List<…>()` this replaces (plus a per-slot ToList and two
        // LINQ copies) were garbage on EVERY tick, including the ones that found
        // nothing to do — which is almost all of them.
        List<JobEntry>? scheduled = null;
        List<(JobEntry Entry, DateTimeOffset DueUtc)>? due = null;
        List<(JobEntry Entry, DateTimeOffset DueUtc)>? toFire = null;
        lock (_gate)
        {
            if (now < _lastFlushedUtc)
                return; // monotonic guard — stale clock input ignored
            _lastFlushedUtc = now;

            // 1) candidates: entries in slots ≤ now. Keys are ordered — walk the
            // keys and STOP at the first future slot (a full-key LINQ scan would
            // examine every future slot on every tick). The slot lists are copied
            // into ONE buffer instead of one per slot: FastForward/Advance below
            // relocate entries, so the scan must not still be iterating a slot
            // list it borrowed.
            var nowSlot = SlotOf(now);
            if (_wheel.Count == 0)
                return; // nothing registered — the tick is free
            if (_earliestSlot is { } earliest && earliest > nowSlot)
                return; // every slot is in the future — no scan, no allocation
            foreach (var slot in _wheel.Keys)
            {
                WheelSlotsExamined++;
                // The first key visited is the smallest one on the wheel, so a
                // scan is also what re-establishes a forgotten hint.
                _earliestSlot ??= slot;
                if (slot > nowSlot)
                    break;
                if (!_wheel.TryGetValue(slot, out var list))
                    continue;
                (scheduled ??= new List<JobEntry>()).AddRange(list);
            }
            if (scheduled is null)
                return; // no slot is due — this tick costs no allocation

            foreach (var entry in scheduled)
            {
                if (!entry.Enabled || entry.NextFireUtc > now)
                    continue;
                // 2) grace judgment (per-entry policy) — the [60s, 2h] clamp
                // bounds short-circuit the O(minutes) interval estimate when
                // it cannot change the outcome (see BeyondGrace).
                if (BeyondGrace(entry, now))
                {
                    try
                    {
                        FastForward(entry, now); // 3) beyond grace / disabled
                    }
                    catch (Exception ex)
                    {
                        // Per-entry containment: one failing entry must never
                        // abort the flush for every other due job.
                        RecordFailure(entry, ex);
                    }
                }
                else
                {
                    // The due timestamp is captured HERE, before any advance: it is
                    // the slot the sink must receive (Advance relocates NextFireUtc
                    // into the future) and nothing before step 5 moves it.
                    (due ??= new List<(JobEntry, DateTimeOffset)>()).Add(
                        (entry, entry.NextFireUtc)
                    );
                }
            }
            if (due is null)
                return; // every candidate went down the fast-forward path

            // 4) burst limit: earliest-due first
            due.Sort(static (a, b) => a.Entry.NextFireUtc.CompareTo(b.Entry.NextFireUtc));
            var admitted = Math.Min(_options.BurstLimit, due.Count);

            // 5) advance ONLY the admitted batch (now-based, never chase the
            //    period); the burst-excess entries STAY overdue and keep
            //    competing in the next tick's ordering (spec §6). Advancing
            //    every due entry would silently skip the capped remainder.
            //    An advance failure is contained per entry: a bad entry stays
            //    out of this pulse and the failure governance (RecordFailure)
            //    auto-pauses it after MaxConsecutiveFailures — the flush must
            //    never abort for the other due jobs.
            for (var i = 0; i < admitted; i++)
            {
                var (entry, dueUtc) = due[i];
                try
                {
                    Advance(entry, now);
                    (toFire ??= new List<(JobEntry, DateTimeOffset)>()).Add((entry, dueUtc));
                }
                catch (Exception ex)
                {
                    RecordFailure(entry, ex);
                }
            }
        }

        if (toFire is null)
            return; // nothing admitted — no due entry, or BurstLimit == 0

        DispatchFires(toFire, ct);
    }

    /// <summary>Hands the admitted pulses to the thread pool (spec §8 — the flush
    /// never runs a sink itself), with skip-if-busy and an untrack continuation per
    /// job. A method of its own so that <see cref="FlushCoreAsync"/> owns no lambda:
    /// a lambda capturing an async method's locals forces the compiler to hoist
    /// those locals into a display class allocated at method ENTRY, which made every
    /// tick — including the ones with nothing to fire — pay for a closure it never
    /// used (measured: 32 B/op, the whole remaining allocation of an idle tick).</summary>
    private void DispatchFires(
        List<(JobEntry Entry, DateTimeOffset DueUtc)> toFire,
        CancellationToken ct
    )
    {
        foreach (var (entry, dueUtc) in toFire)
        {
            Task? running;
            lock (_gate)
            {
                _inFlightTasks.TryGetValue(entry.JobId, out running);
                if (running is not null && !running.IsCompleted)
                    continue; // skip-if-busy: this pulse is skipped, next is fresh
            }

            var task = Task.Run(async () =>
            {
                try
                {
                    await entry
                        .Sink.FireAsync(entry.JobId, dueUtc, entry.Payload, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Loop/shutdown cancellation, not a job failure — recording it
                    // would count a clean shutdown against the failure budget.
                }
                catch (Exception ex)
                {
                    RecordFailure(entry, ex);
                }
            });
            lock (_gate)
            {
                _inFlightTasks[entry.JobId] = task;
            }
            // AFTER the task completes, never from a finally inside the fire body:
            // untracking before completion makes FlushNowAsync's drain miss a fire
            // that is still running and lets the next pulse's skip-if-busy look at
            // an empty slot — a behavioural change the differential trace catches.
            // The continuation costs a second Task per fire (~217 B measured), and
            // that is the price of the in-flight guarantee, not an oversight.
            _ = task.ContinueWith(
                static (completed, state) =>
                {
                    var (scheduler, jobId) = ((Scheduler, Guid))state!;
                    scheduler.UntrackInFlight(completed, jobId);
                },
                (this, entry.JobId),
                TaskScheduler.Default
            );
        }
    }

    /// <summary>Removes a completed fire task from the in-flight map — but only
    /// when it is still the task registered for the job. A late continuation
    /// from an earlier pulse must never untrack a NEWER running pulse (that
    /// would defeat skip-if-busy and let the same job run concurrently).</summary>
    private void UntrackInFlight(Task completed, Guid jobId)
    {
        lock (_gate)
        {
            if (
                _inFlightTasks.TryGetValue(jobId, out var current)
                && ReferenceEquals(current, completed)
            )
            {
                _inFlightTasks.Remove(jobId);
            }
        }
    }

    /// <summary>True when the slot is overdue beyond the entry's grace window.
    /// <c>HalfPeriodClamped</c> grace is clamped to [60s, 2h]: an overdue at or
    /// below the floor is always inside, above the ceiling always beyond — the
    /// exact estimate (O(minutes-to-next-fire) per call) is only needed for the
    /// (60s, 2h] band, where the cached per-cycle value is reused across ticks.</summary>
    private bool BeyondGrace(JobEntry entry, DateTimeOffset now)
    {
        var overdue = now - entry.NextFireUtc;
        var mode = _graceModes.TryGetValue(entry.JobId, out var m)
            ? m
            : GraceMode.HalfPeriodClamped;
        switch (mode)
        {
            case GraceMode.Disabled:
                return overdue > TimeSpan.Zero;
            case GraceMode.Fixed:
                return overdue
                    > (_fixedGraces.TryGetValue(entry.JobId, out var f) ? f : TimeSpan.Zero);
            default:
                if (overdue <= TimeSpan.FromSeconds(60))
                    return false; // inside the clamp floor — always due, no estimate
                if (overdue > TimeSpan.FromHours(2))
                    return true; // beyond the clamp ceiling — always fast-forward
                return overdue > HalfPeriodClamped(entry, now);
        }
    }

    private TimeSpan HalfPeriodClamped(JobEntry entry, DateTimeOffset now)
    {
        // Interval estimation probes minute-by-minute (O(minutes-to-next-fire) per
        // call, e.g. ~33ms for a yearly pattern). Cache it per entry per fire cycle
        // so a tick pays it once instead of once per due entry per tick.
        var interval = entry.IntervalEstimate ??= ComputeInterval(entry, now);
        var half = interval / 2;
        if (half < TimeSpan.FromSeconds(60))
            return TimeSpan.FromSeconds(60);
        if (half > TimeSpan.FromHours(2))
            return TimeSpan.FromHours(2);
        return half;
    }

    private TimeSpan ComputeInterval(JobEntry entry, DateTimeOffset now)
    {
        GraceIntervalComputations++;
        return entry.Cron.EstimateInterval(now, entry.Tz);
    }

    private void FastForward(JobEntry entry, DateTimeOffset now)
    {
        ThrowIfAdvanceBombed(entry);
        // recompute to a future slot without firing
        var next = NextFireTracked(entry.Cron, now, entry.Tz);
        if (_byJobId.TryGetValue(entry.JobId, out var idx))
        {
            RemoveFromSlot(idx.Slot, entry);
            entry.NextFireUtc = next;
            entry.IntervalEstimate = null; // new fire cycle — recompute lazily
            var slot = SlotOf(next);
            AddToSlot(slot, entry);
            _byJobId[entry.JobId] = (slot, entry);
            MarkDirty();
        }
    }

    private void Advance(JobEntry entry, DateTimeOffset now)
    {
        ThrowIfAdvanceBombed(entry);
        var next = NextFireTracked(entry.Cron, now, entry.Tz);
        if (_byJobId.TryGetValue(entry.JobId, out var idx))
        {
            RemoveFromSlot(idx.Slot, entry);
            entry.NextFireUtc = next;
            entry.LastTriggeredUtc = now;
            entry.IntervalEstimate = null; // new fire cycle — recompute lazily
            var slot = SlotOf(next);
            AddToSlot(slot, entry);
            _byJobId[entry.JobId] = (slot, entry);
            MarkDirty();
        }
    }

    private void RecordFailure(JobEntry entry, Exception ex)
    {
        lock (_gate)
        {
            entry.ConsecutiveFailures++;
            entry.LastError = ex.Message;
            TryLog(entry.JobId, "Error", ex.Message);
            MarkDirty();

            if (entry.Enabled && entry.ConsecutiveFailures >= _options.MaxConsecutiveFailures)
            {
                // Auto-pause: the entry leaves the wheel, the stub keeps the failure
                // counters (health governance — a sick job must not occupy slots;
                // the host may Resume to reset and retry).
                if (_byJobId.TryGetValue(entry.JobId, out var idx))
                {
                    RemoveFromSlot(idx.Slot, entry);
                    entry.Enabled = false;
                    _byJobId[entry.JobId] = (null, entry);
                    MarkDirty();
                }
                TryLog(
                    entry.JobId,
                    "Warn",
                    $"auto-paused after {entry.ConsecutiveFailures} consecutive failures"
                );
            }
        }
    }

    private volatile Task? _loopTask;

    /// <summary>TEST-ONLY bomb arm: the next FlushCore throws before doing any
    /// work. Verifies the loop's catch-all (review R4-1) — a transient flush
    /// failure must never kill the scheduler thread.</summary>
    internal volatile bool BombFlushNextTick;

    /// <summary>TEST ARM: the next Advance/FastForward of the given job throws
    /// before doing any work. Verifies per-entry containment — one failing entry
    /// must not abort the flush for every other due job.</summary>
    internal Guid? BombAdvanceForJobId;

    /// <summary>TEST ARM: the next next-fire computation for the given job throws
    /// — exactly what a pattern that parses but never matches does. Used by
    /// Register/Reschedule/Resume to verify that a failed computation leaves the
    /// already-scheduled entry untouched (review finding 3).</summary>
    internal Guid? BombNextFireForJobId;

    private void ThrowIfNextFireBombed(Guid jobId)
    {
        if (BombNextFireForJobId == jobId)
        {
            BombNextFireForJobId = null;
            throw new InvalidOperationException("test bomb inside next-fire computation");
        }
    }

    private void ThrowIfAdvanceBombed(JobEntry entry)
    {
        if (BombAdvanceForJobId == entry.JobId)
        {
            BombAdvanceForJobId = null;
            throw new InvalidOperationException("test bomb inside advance");
        }
    }

    /// <summary>TEST HOOK — cumulative cron search steps spent on next-fire
    /// computations. Contract: field-scaled, never a per-minute probe.</summary>
    internal long CronSearchSteps;

    /// <summary>TEST HOOK — number of times the lazily built snapshot cache was
    /// rebuilt. Contract: management mutations only mark it dirty; a 10k
    /// registration burst rebuilds zero times until the snapshot is read.</summary>
    internal long SnapshotRebuilds;

    private DateTimeOffset NextFireTracked(CronPattern cron, DateTimeOffset after, TimeZoneInfo tz)
    {
        var next = cron.NextFireCore(after, tz, out var steps);
        // Register computes next-fire outside the gate (the search is the
        // expensive part), so this counter is shared with the loop thread.
        Interlocked.Add(ref CronSearchSteps, steps);
        return next;
    }

    /// <summary>TEST HOOK — cumulative count of grace interval estimates that were
    /// actually computed. Contract: one estimate per job entry per fire cycle,
    /// never one per tick (the 10k scale-test budget depends on it).</summary>
    internal long GraceIntervalComputations;

    /// <summary>TEST HOOK — cumulative count of wheel keys visited by due-slot
    /// scans. Contract: due slots plus the first future slot that stops the scan
    /// (README: "flush touches only due slots"). A tick that the earliest-slot hint
    /// answers with "everything is still ahead" visits NO key, so it adds nothing
    /// here — the count is slots a scan actually looked at, which is what makes it
    /// a usable bound.</summary>
    internal long WheelSlotsExamined;

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_options.NormalizedTick, ct);
                try
                {
                    if (BombFlushNextTick)
                    {
                        BombFlushNextTick = false;
                        throw new InvalidOperationException("test bomb inside flush");
                    }
                    await FlushCoreAsync(_clock.UtcNow, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Resilience contract: a transient flush failure is logged
                    // as Critical and the loop LIVES — the next tick retries.
                    // A dead tick loop is the worst failure mode of a scheduler
                    // (silent stoppage); never let an inner exception kill it.
                    // Reporting is BEST-EFFORT (TryLog): this handler used to be
                    // the one place where a throwing host log callback (or a
                    // failing clock read) escaped and killed the loop for good
                    // (review finding 1).
                    TryLog(Guid.Empty, "Critical", $"flush failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal stop
        }
        catch (Exception ex)
        {
            // Last resort: anything outside the per-tick containment (e.g. an
            // invalid tick interval) ends the loop — report it rather than let
            // the task fault unobserved.
            TryLog(Guid.Empty, "Critical", $"tick loop stopped: {ex.Message}");
        }
    }

    /// <summary>Best-effort log delivery. The host callback (and the clock read
    /// that stamps the entry) may throw; that must never escape into the code
    /// path that is trying to REPORT a failure, or a contained error turns into
    /// a dead tick loop (review finding 1). Nothing is left to report a
    /// log-delivery failure to, so it is swallowed.</summary>
    private void TryLog(Guid jobId, string level, string message)
    {
        try
        {
            var log = _log;
            if (log is null)
                return;
            log(new ScheduleLogEntry(_clock.UtcNow, jobId, level, message));
        }
        catch
        {
            // best-effort: log delivery must never break scheduler control flow
        }
    }

    private readonly Dictionary<Guid, Task> _inFlightTasks = new();

    private static long SlotOf(DateTimeOffset utc) => utc.ToUnixTimeSeconds() / 60;

    private void AddToSlot(long slot, JobEntry entry)
    {
        var wasEmpty = _wheel.Count == 0;
        if (!_wheel.TryGetValue(slot, out var list))
        {
            list = new List<JobEntry>();
            _wheel[slot] = list;
        }
        list.Add(entry);
        // The hint may be ESTABLISHED only when this add is what made the wheel
        // non-empty; an add into a non-empty wheel may only LOWER a hint that is
        // already known. Claiming to be the smallest key otherwise is wrong: during
        // a flush the wheel still holds slots below the one being written, and the
        // hint may have just been forgotten by emptying the previous minimum. That
        // bug let a due slot below the hint be skipped by every later tick — caught
        // by the differential trace against 1c0a05b, not by the unit tests.
        if (wasEmpty)
            _earliestSlot = slot;
        else if (_earliestSlot is { } earliest && slot < earliest)
            _earliestSlot = slot;
    }

    private void RemoveFromSlot(long? slot, JobEntry entry)
    {
        if (slot is not { } s)
            return;
        if (_wheel.TryGetValue(s, out var list))
        {
            list.Remove(entry);
            if (list.Count == 0)
            {
                _wheel.Remove(s); // empty-slot pruning
                if (_earliestSlot == s)
                    _earliestSlot = null; // the slot it named is gone — unknown again
            }
        }
    }

    private void MarkDirty() => _dirty = true;
}
