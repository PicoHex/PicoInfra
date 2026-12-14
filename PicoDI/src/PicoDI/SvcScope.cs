namespace PicoDI;

/// <summary>
/// Represents a service scope that manages the lifetime of scoped service instances.
/// Supports hierarchical scopes where child scopes are automatically disposed when the parent is disposed.
/// </summary>
/// <remarks>
/// <para>Scope disposal order: when scopes are created in sequence (A → B → C) but
/// disposed out of order (e.g. A before B), the disposal path correctly walks the
/// parent chain via <c>FindNearestActiveAncestor</c> to find the still-active scope.
/// This is safe but non-standard — the expected pattern is LIFO (C → B → A).</para>
/// </remarks>
public sealed partial class SvcScope : ISvcScope
{
    private readonly FrozenDictionary<Type, SvcRuntimeRegistration[]> _registrationCache;

    // Fast singleton instance cache — bypasses registration lookup on warm path.
    // Uses Dictionary+lock for multi-singleton (~20ns), but the last-published singleton
    // is one Volatile.Read of the immutable (type, instance) holder plus a Type reference
    // compare (~2ns): no lock, no dictionary lookup, no allocation on a hit. The pair is a
    // single reference on purpose — two fields published by two Volatile.Writes let a reader
    // pair the NEW type with the PREVIOUS type's instance and hand out the wrong singleton
    // (review-2026-11-02 finding 1: 2 302 wrong objects in 12.8 M resolves). Publishing a
    // pair allocates one holder per (scope, singleton type), i.e. once per scope for a given
    // service, never per resolve.
    private Dictionary<Type, object>? _singletonInstances;
    private readonly Lock _singletonCacheLock = new();
    private SingletonCacheEntry? _lastSingleton; // Volatile: immutable (type, instance) pair

    /// <summary>
    /// Same trick as <see cref="_lastSingleton"/>, for scoped instances: the last resolved
    /// (registration, instance) pair, published as one immutable reference. A cache hit on the
    /// scope's dictionary plus <see cref="Lazy{T}"/> costs a dictionary probe and a volatile read
    /// per resolve; a hot loop resolves the same service repeatedly, and this answers it with one
    /// reference compare. Only the FIRST creation of a scoped service publishes an entry, so a
    /// steady-state resolve allocates nothing.
    /// </summary>
    private ScopedCacheEntry? _lastScoped; // Volatile: immutable (registration, instance) pair

    /// <summary>
    /// Immutable (registration, scoped instance) pair for the warm fast path — one reference so a
    /// reader can never observe a registration next to an instance that is not its own, the same
    /// torn-pair hazard <see cref="SingletonCacheEntry"/> exists to prevent.
    /// </summary>
    private sealed class ScopedCacheEntry(SvcRuntimeRegistration registration, object instance)
    {
        internal readonly SvcRuntimeRegistration Registration = registration;
        internal readonly object Instance = instance;
    }

    /// <summary>
    /// Immutable (service type, singleton instance) pair for the warm fast path. Assigned to
    /// <see cref="_lastSingleton"/> with a single volatile write, so a reader that observes the
    /// reference observes a fully built pair: a type next to an instance it does not belong to
    /// (a torn pair) is not representable.
    /// </summary>
    private sealed class SingletonCacheEntry(Type type, object instance)
    {
        internal readonly Type Type = type;
        internal readonly object Instance = instance;
    }

    // Scoped instances: ConcurrentDictionary with Lazy<T>(ExecutionAndPublication).
    // The Lazy wrapper ensures the factory is called at most once per *successful*
    // construction, even under contention where ConcurrentDictionary.GetOrAdd may
    // invoke the valueFactory multiple times. Discarded Lazy wrappers are lightweight
    // and never execute. An entry whose factory threw is removed again by
    // GetOrAddScopedInstance, because Lazy caches the exception too — see the
    // retry/eviction note there.
    private ConcurrentDictionary<SvcRuntimeRegistration, Lazy<object>>? _scopedInstances;

    // Tracks creation order of scoped instances within this scope.
    // Used by the disposal pass to release instances in reverse construction
    // order (LIFO), so a scoped service can safely use its dependencies in
    // its own Dispose method.
    private ConcurrentQueue<(long Order, object Instance)>? _scopedCreationOrder;

    // Transient disposable instances: ConcurrentQueue for lock-free enqueue on the hot path.
    // Lazily initialized — most scopes never resolve transient IDisposable/IAsyncDisposable services.
    private ConcurrentQueue<object>? _trackedTransients;

    // Child-scope tracking, allocated on the FIRST child scope. Most scopes never create one (a
    // per-request scope resolves services and is disposed), and the eagerly created list cost two
    // allocations per scope — the list and the Lock inside it, 56 B of the 296 B a
    // CreateScope/DisposeAsync pair measured — for a collection that stayed empty for its whole
    // life. Whoever creates a child uses the value EnsureInitialized RETURNS, never the field: a
    // racing thread may have built its own copy, and only the published one is the tracker.
    private TrackedScopeList? _childScopes;

    internal SvcContainer? OwningContainer;
    internal SvcScope? ParentScope;
    internal SvcScope? PreviousTrackedScope;
    internal SvcScope? NextTrackedScope;

    private int _disposed; // 0 = not disposed, 1 = disposed (for thread-safe Interlocked operations)

    internal SvcScope(
        FrozenDictionary<Type, SvcRuntimeRegistration[]> registrationCache,
        SvcContainer owner
    )
    {
        _registrationCache = registrationCache;
        Owner = owner;
    }

    /// <summary>
    /// Immutable owning container reference, assigned once at construction.
    /// Unlike <see cref="OwningContainer"/> — which tracking-list bookkeeping
    /// clears when a scope is detached/disposed — this reference is never
    /// cleared, so in-flight singleton creation stays safe when a scope is
    /// disposed concurrently with resolution.
    /// </summary>
    internal SvcContainer Owner { get; }
}
