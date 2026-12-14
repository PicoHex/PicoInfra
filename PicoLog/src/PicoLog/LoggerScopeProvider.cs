namespace PicoLog;

internal sealed class LoggerScopeProvider
{
    private readonly AsyncLocal<Scope?> _currentScope = new();

    public ILogScope Push(object state)
    {
        var scope = new Scope(this, state, _currentScope.Value);
        _currentScope.Value = scope;
        return scope;
    }

    public ScopeSnapshot Capture()
    {
        var current = _currentScope.Value;

        if (current is null)
            return default;

        // The scope ARRAY is read from the active scope node, which builds it once and publishes
        // it: `object[depth]` was allocated on every log call inside a scope (measured 32 B at
        // depth 1, 40 B at depth 2, 48 B at depth 3 — 24 + 8 * depth). It is a pure function of
        // the chain: each node's State is set at construction, Parent never changes, and the walk
        // never skips a node (a disposed ancestor is deliberately still captured — see
        // BeginScope_CapturesDisposedOuterScope_WhileInnerIsStillActive), so nothing the array
        // holds can become stale. Disposal only changes which node is *current*, never a chain.
        var scopes = current.Scopes;

        // The properties list is NOT cached, deliberately: its content comes from enumerating the
        // caller's state object, and caching would freeze values the caller is still free to
        // mutate between log calls (today a mutated scope dictionary is re-read per entry).
        List<KeyValuePair<string, object?>>? properties = null;
        for (var node = current; node is not null; node = node.Parent)
        {
            if (node.State is IEnumerable<KeyValuePair<string, object?>> kvPairs)
            {
                properties ??= [];
                properties.AddRange(kvPairs);
            }
        }

        return new ScopeSnapshot(scopes, properties);
    }

    public static ILogScope Empty { get; } = new EmptyScope();

    private static Scope? FindNearestActiveAncestor(Scope? scope)
    {
        while (scope is not null)
        {
            if (!scope.IsDisposed)
                return scope;

            scope = scope.Parent;
        }

        return null;
    }

    private sealed class Scope(LoggerScopeProvider owner, object state, Scope? parent) : ILogScope
    {
        private int _disposed;
        private object[]? _scopes;

        public object State { get; } = state;

        public Scope? Parent { get; } = parent;

        public int Depth { get; } = (parent?.Depth ?? 0) + 1;

        /// <summary>
        /// Root-first snapshot of the chain from this node up, built at most once per node and
        /// shared by every entry logged while this scope is the active one.
        /// </summary>
        /// <remarks>
        /// <para>
        /// THIS ARRAY IS SHARED. A sink that writes into <c>LogEntry.Scopes</c> would corrupt the
        /// scopes of every other entry logged in the same scope, so it must be treated as
        /// read-only — the same rule the formatter and sinks already follow (they only index it).
        /// </para>
        /// <para>
        /// Publishing is <see cref="Interlocked.CompareExchange{T}(ref T, T, T)"/> rather than
        /// <c>LazyInitializer.EnsureInitialized(ref field, Func&lt;T&gt;)</c>: the delegate
        /// overload allocates a closure over <c>this</c> on every call, which is the very cost
        /// this cache exists to remove. Racing threads may each build a copy; the contents are
        /// identical, the first publication wins, and every caller gets a complete array.
        /// </para>
        /// </remarks>
        public object[] Scopes => Volatile.Read(ref _scopes) ?? BuildScopes();

        private object[] BuildScopes()
        {
            var built = new object[Depth];
            var index = built.Length;

            for (var node = this; node is not null; node = node.Parent)
                built[--index] = node.State;

            return Interlocked.CompareExchange(ref _scopes, built, null) ?? built;
        }

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (ReferenceEquals(owner._currentScope.Value, this))
                owner._currentScope.Value = FindNearestActiveAncestor(Parent);
        }
    }

    private sealed class EmptyScope : ILogScope
    {
        public object State { get; } = string.Empty;

        public void Dispose() { }
    }
}

internal readonly record struct ScopeSnapshot(
    IReadOnlyList<object>? Scopes,
    IReadOnlyList<KeyValuePair<string, object?>>? Properties
);
