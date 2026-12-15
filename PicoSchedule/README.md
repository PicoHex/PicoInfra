# PicoSchedule

**Embedded · AOT-first · Scheduling framework** — a zero-dependency in-memory
scheduler built around a timing wheel with a complete cron dialect.

## Positioning

- **Embedded** — `new Scheduler(...)` is a plain object: no DI, no hosting,
  no configuration system, no persistence. The host owns lifecycle, persistence
  and job-definition state; the scheduler only accepts registrations.
- **AOT** — `<IsAotCompatible>true</IsAotCompatible>` +
  `<IsTrimmable>true</IsTrimmable>`; **zero reflection, zero expression trees,
  zero runtime code generation** — no IL2xxx exception list (unlike Quartz,
  which keeps a Job-by-string reflection surface). The host's own sink /
  persistence code carries its own AOT responsibility.
- **Timing wheel** — absolute UTC-minute slots (`SortedDictionary`), no ring
  overflow, no hierarchy: weekly/monthly/yearly patterns are plain keys.
  Slot moves are O(log N); the flush scan stops at the first future slot, and
  the grace interval is estimated once per entry per fire cycle (cached).

## Quick Start

```csharp
using PicoSchedule;

var scheduler = new Scheduler(new SchedulerOptions { TickInterval = TimeSpan.FromSeconds(10) });
scheduler.Start();

var jobId = Guid.CreateVersion7();
scheduler.Register(
    jobId,
    "0 9 * * MON",                    // 09:00 every Monday (full cron dialect)
    new MyTriggerSink(),               // your ITriggerSink implementation
    new Dictionary<string, string?> { ["prompt"] = "morning report" }
);

// ... at shutdown:
await scheduler.StopAsync();
```

## API Surface

| Member | Purpose |
|---|---|
| `Scheduler(SchedulerOptions)` / `Start()` / `StopAsync()` | One-shot lifecycle; host-driven |
| `Register(jobId, cron, sink, payload?, options?)` | Register or OVERWRITE (new lifecycle, counters cleared) |
| `Pause / Resume / Reschedule / Unregister(jobId)` | Management — unknown ids are silent |
| `Snapshot` | CQS read — never blocks, never throws |
| `IsRunning` | true while the tick loop is alive — a loop that ended (stopped or faulted) reads false |
| `ITriggerSink.FireAsync(jobId, dueUtc, payload, ct)` | Trigger port — one per job, multi-type coexistence |

## Semantics (summary)

- **Misfire**: `GraceMode.HalfPeriodClamped` (default — half period, 60s..2h
  clamp) / `Fixed` / `Disabled`; beyond grace fast-forwards, never replays.
- **Burst**: `BurstLimit` (default 50) per flush — crash-recovery storms are
  spread over ticks; the excess stays overdue and keeps competing.
- **Execution**: sinks run outside the loop; per-job serial + skip-if-busy;
  cross-job parallelism allowed (sink thread-safety is the host's job).
- **Failure**: fire once, log (`Action<ScheduleLogEntry>`), count; auto-pause
  at `MaxConsecutiveFailures` (stub keeps counters; Resume retries). NO retry
  inside the framework — the next slot is the natural retry.
- **Persistence/recovery**: host-owned. Recovery = re-register (overwrite
  semantics); missed slots are handled by the grace policy.
- **Stop**: `StopAsync()` joins the tick loop, then drains in-flight sinks,
  each wait on its own 5 s budget; both budgets hold under a starved
  `ThreadPool` (armed on a watchdog thread, not a `Timer`), and an expired one
  logs a warning instead of hanging the caller.

## Cron Dialect (language-completeness contract)

`*` `*/n` `a-b` `a,b,c` `?` seconds (6-field) dow 0-7 name aliases
(`MON`/`jan`) `N#K` (K-th weekday) `L`/`NL` (last) `Nw` (nearest weekday)
`@hourly/@daily/@weekly/@monthly/@yearly/@annually/@midnight`.
`Nw` months without that day (e.g. `30W` in February) simply do not match; day/month
combinations that can never match (e.g. `31 2`, `30W 2`) are rejected by `Parse` with
`ArgumentException`.
Excluded by design: `H/R` hash (distributed semantics) and a year field (YAGNI).

## Boundaries

No persistence · no retry · no audit events · no distributed mode ·
no Generic Host integration (host wires Start/Stop). GUID v7 is the
identifier convention (`.NET 9+ Guid.CreateVersion7()`); the framework
does not validate versions.

## Allocations

A tick with nothing to fire **allocates nothing**. The wheel keeps a greedy earliest-slot hint so an
idle tick answers without enumerating it, and the per-tick buffers are allocated only when something
is actually due. Measured with `GC.GetAllocatedBytesForCurrentThread` on a scheduler holding 10,000
jobs, every one of them in a future slot.

Computing a next-fire time allocates nothing either, including the interval estimate that resolves two
of them.

Two consequences worth knowing: the hint is a **lower bound only** — `null` means "unknown, must scan" —
and the tick loop is therefore allocation-free in the steady state but not in a busy one.

## Packages

| Package | TFM | Description |
|---|---|---|
| **PicoSchedule** | net11.0 | The whole module: `Scheduler`, `SchedulerOptions`, `ScheduleJobOptions`, `ITriggerSink`, `CronPattern`, `GraceMode`, `JobSnapshot`, `ScheduleLogEntry`, `ITimeProvider`, `SystemClock`. Zero `PackageReference` by design, `IsAotCompatible` + `IsTrimmable`. |

One package at `net11.0`: `PicoSchedule/src/PicoSchedule/PicoSchedule.csproj` is the only project
under `PicoSchedule/src/`, and it is the only one with `IsPackable=true`. The module has no
embedded source generator — there is no `PicoSchedule.Gen` — so, unlike `PicoAop` / `PicoCfg` /
`PicoDI` / `PicoLog` / `PicoMediator`, this table has no `.Gen` row to mark as embedded.

[← Back to PicoInfra](../README.md)