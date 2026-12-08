namespace PicoLog;

internal sealed class LoggerFactoryRuntime
{
    private readonly LoggerScopeProvider _scopeProvider = new();
    private readonly LoggerFactoryOptions _options;
    private int _acceptingWrites = 1;
    private int _minLevel;

    public LoggerFactoryRuntime(ILogSink[] sinks, LoggerFactoryOptions? options)
    {
        ArgumentNullException.ThrowIfNull(sinks);
        Sinks = new ILogSink[sinks.Length];

        for (var index = 0; index < sinks.Length; index++)
        {
            var sink = sinks[index]
                ?? throw new ArgumentException($"Sink at index {index} is null.", nameof(sinks));

            Sinks[index] = sink switch
            {
                IFlushableLogSink flushable when flushable is not IConsoleFallbackSink =>
                    new SinkFlushWrapper(flushable),
                var other => other,
            };
        }

        _options = (options ?? new LoggerFactoryOptions()).CreateValidatedCopy();
        _minLevel = (int)_options.MinLevel;

        CanFastPath = Array.TrueForAll(Sinks, static s => s is IFastLogSink);
    }

    public ILogSink[] Sinks { get; }

    /// <summary>
    /// When <see langword="true"/>, all registered sinks implement <see cref="IFastLogSink"/>
    /// and the pipeline can dispatch entries synchronously without the async queue.
    /// </summary>
    public bool CanFastPath { get; }

    public LogLevel MinLevel
    {
        get => (LogLevel)Volatile.Read(ref _minLevel);
        set => Volatile.Write(ref _minLevel, (int)value);
    }

    public bool IsAcceptingWrites => Volatile.Read(ref _acceptingWrites) != 0;

    public int QueueCapacity => _options.QueueCapacity;

    public LogQueueFullMode QueueFullMode => _options.QueueFullMode;

    public TimeSpan SyncWriteTimeout => _options.SyncWriteTimeout;

    public bool DropMessagesOnFlush => _options.DropMessagesOnFlush;

    public TimeProvider TimestampProvider => _options.TimestampProvider;

    public TimeSpan ShutdownTimeout => _options.ShutdownTimeout;

    public bool TryBeginShutdown() => Interlocked.Exchange(ref _acceptingWrites, 0) != 0;

    public bool IsEnabled(LogLevel logLevel, string categoryName)
    {
        var effectiveLevel = MinLevel;

        // Iterate rules in reverse (last added wins), find first prefix match
        for (var i = _options.FilterRules.Count - 1; i >= 0; i--)
        {
            var rule = _options.FilterRules[i];
            if (categoryName.StartsWith(rule.CategoryPrefix, StringComparison.Ordinal))
            {
                effectiveLevel = rule.MinLevel;
                break;
            }
        }

        return effectiveLevel != LogLevel.None && logLevel <= effectiveLevel;
    }

    public ILogScope BeginScope<TState>(TState state)
        where TState : notnull => _scopeProvider.Push(state);

    public ScopeSnapshot CaptureScopes() => _scopeProvider.Capture();

    /// <summary>
    /// Records a dropped log entry metric and invokes the optional <see cref="LoggerFactoryOptions.OnMessagesDropped"/>
    /// callback. When no callback is registered and the dropped count is a power of two (1, 2, 4, 8, …),
    /// a debug trace is emitted to reduce noise during high-pressure scenarios.
    /// </summary>
    /// <param name="categoryName">The logger category that experienced the drop.</param>
    /// <param name="droppedCount">The number of entries dropped since the last notification.</param>
    internal void ReportDroppedMessages(string categoryName, long droppedCount)
    {
        PicoLogMetrics.RecordDroppedEntry();
        _options.OnMessagesDropped?.Invoke(categoryName, droppedCount);

        if (
            _options.OnMessagesDropped is null
            && (droppedCount == 1 || (droppedCount & (droppedCount - 1)) == 0)
        )
        {
#if DEBUG
            Debug.WriteLine(
                $"Dropped {droppedCount} log entr{(droppedCount == 1 ? "y" : "ies")} for '{categoryName}'."
            );
#endif
        }
    }

    public void RecordEntryAccepted() => PicoLogMetrics.RecordEntryAccepted();

    public void RecordSinkFailure() => PicoLogMetrics.RecordSinkFailure();

    public void RecordRejectedAfterShutdown() => PicoLogMetrics.RecordRejectedAfterShutdown();
}
