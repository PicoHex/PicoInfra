namespace PicoLog.Tests;

/// <summary>
/// Allocation contract for scope capture, plus the sharing rule the per-node cache introduces.
/// </summary>
/// <remarks>
/// <para>
/// The byte counts are deterministic per thread, so the assertions are exact rather than
/// statistical; no duration is asserted anywhere, because cross-process noise on this machine is
/// far larger than the effect.
/// </para>
/// <para>
/// Before the cache, <c>LoggerScopeProvider.Capture</c> built <c>new object[Depth]</c> on
/// <b>every</b> log call made inside a scope — measured with
/// <see cref="GC.GetAllocatedBytesForCurrentThread"/> at 32 B per line at depth 1, 40 B at depth 2
/// and 48 B at depth 3 (24 + 8 * depth). The array is now built once per scope node and shared,
/// so the same measurement reads 0.
/// </para>
/// </remarks>
public sealed class ScopeCaptureAllocationTests
{
    private const int Iterations = 1000;

    /// <summary>A sink with no allocation of its own, so the number belongs to the logger.</summary>
    private sealed class NullFastSink : IFastLogSink
    {
        public Task WriteAsync(LogEntry entry, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// A plain (queued) sink, deliberately not <see cref="IFastLogSink"/>: on the fast path the
    /// entry goes back to the pool and is reset right after the write, so a sink that keeps the
    /// reference holds an emptied entry. Retention is only observable on the queued path.
    /// </summary>
    private sealed class CollectingSink : ILogSink
    {
        private readonly ConcurrentQueue<LogEntry> _entries = [];

        public IReadOnlyCollection<LogEntry> Entries => _entries.ToArray();

        public Task WriteAsync(LogEntry entry, CancellationToken cancellationToken = default)
        {
            _entries.Enqueue(entry);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static long BytesPerLog(ILogger logger)
    {
        for (var i = 0; i < 100; i++)
            logger.Info("warm");

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Iterations; i++)
            logger.Info("steady");
        return (GC.GetAllocatedBytesForCurrentThread() - before) / Iterations;
    }

    [Test]
    public async Task LogInsideOneScope_AllocatesNothing()
    {
        await using var factory = new LoggerFactory([new NullFastSink()]);
        var logger = factory.CreateLogger("Tests.Scope.Alloc");

        using (logger.BeginScope("request-1"))
        {
            // Warm the node's array first: the build is one allocation per scope, not per line.
            await Assert.That(BytesPerLog(logger)).IsEqualTo(0L);
        }
    }

    [Test]
    public async Task LogInsideNestedScopes_AllocatesNothing()
    {
        await using var factory = new LoggerFactory([new NullFastSink()]);
        var logger = factory.CreateLogger("Tests.Scope.Alloc");

        using (logger.BeginScope("outer"))
        using (logger.BeginScope("middle"))
        using (logger.BeginScope("inner"))
        {
            await Assert.That(BytesPerLog(logger)).IsEqualTo(0L);
        }
    }

    /// <summary>
    /// The scope array is shared between the entries logged inside one scope, which is what makes
    /// it allocation-free — so an entry must keep belonging to the scope it was written in, even
    /// after that scope is gone and a different one is active.
    /// </summary>
    [Test]
    public async Task EntriesKeepTheScopeTheyWereWrittenIn()
    {
        var sink = new CollectingSink();
        await using var factory = new LoggerFactory([sink]);
        var logger = factory.CreateLogger("Tests.Scope.Alloc");

        IDisposable? first;
        using (logger.BeginScope("first"))
        {
            first = logger.BeginScope("first-inner");
            logger.Info("inside-first");
            first.Dispose();
        }

        using (logger.BeginScope("second"))
            logger.Info("inside-second");

        await factory.DisposeAsync();

        var entries = sink.Entries.ToArray();
        await Assert.That(entries.Length).IsEqualTo(2);
        await Assert.That(Scopes(entries[0])).IsEquivalentTo(["first", "first-inner"]);
        await Assert.That(Scopes(entries[1])).IsEquivalentTo(["second"]);
    }

    /// <summary>
    /// Root-first order is part of the entry's shape (the console formatter prints it as
    /// <c>outer => inner</c>), and the cached array is built by the same walk that produced the
    /// per-entry one.
    /// </summary>
    [Test]
    public async Task NestedScopesStayRootFirst()
    {
        var sink = new CollectingSink();
        await using var factory = new LoggerFactory([sink]);
        var logger = factory.CreateLogger("Tests.Scope.Alloc");

        using (logger.BeginScope("a"))
        using (logger.BeginScope("b"))
        using (logger.BeginScope("c"))
            logger.Info("three-deep");

        await factory.DisposeAsync();

        await Assert.That(Scopes(sink.Entries.Single())).IsEquivalentTo(["a", "b", "c"]);
    }

    private static string[] Scopes(LogEntry entry) =>
        [.. (entry.Scopes ?? []).Select(scope => scope.ToString() ?? string.Empty)];
}
