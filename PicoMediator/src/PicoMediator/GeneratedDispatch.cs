namespace PicoMediator;

public static class GeneratedDispatch
{
    private static readonly Lock _switchesLock = new();
    private static List<Func<Type, ISvcScope, object, CancellationToken, object?>>? _switches;

    /// <summary>
    /// Cached snapshot of the switches array, updated after each write to _switches.
    /// Allows lock-free reads on the hot Send path.
    /// </summary>
    private static volatile Func<
        Type,
        ISvcScope,
        object,
        CancellationToken,
        object?
    >[]? _switchesSnapshot;

    /// <summary>
    /// Bumped by <see cref="ClearSwitches"/>. A typed dispatch slot records the generation it was
    /// registered in and is ignored once the generation moves on, so clearing the registry cannot
    /// leave a fast path alive that the registry no longer knows about.
    /// </summary>
    private static int _switchGeneration;

    /// <summary>
    /// Registers a compile-time dispatch switch. Called by
    /// PicoMediator.Gen's [ModuleInitializer] from each assembly that contains
    /// handler implementations. Multiple assemblies can register switches —
    /// each is tried in registration order until one returns a non-null result.
    /// Not intended for direct use — generated code only.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RegisterSwitch(
        Func<Type, ISvcScope, object, CancellationToken, object?> dispatch
    )
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        lock (_switchesLock)
        {
            _switches ??= [];
            _switches.Add(dispatch);
            _switchesSnapshot = [.. _switches];
        }
    }

    /// <summary>
    /// Registers the typed dispatch slot for one closed (TCommand, TResponse) pair. Emitted by
    /// PicoMediator.Gen's [ModuleInitializer] alongside <see cref="RegisterSwitch"/>.
    /// <para>
    /// The legacy <see cref="RegisterSwitch"/> contract takes and returns <see cref="object"/>,
    /// which forces the generated switch to box the ValueTask it produces and to box a struct
    /// command on the way in. This slot is per generic instantiation, so neither happens.
    /// </para>
    /// Not intended for direct use — generated code only.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RegisterTypedSwitch<TCommand, TResponse>(
        Func<ISvcScope, TCommand, CancellationToken, ValueTask<TResponse>?> dispatch
    )
        where TCommand : ICommand<TResponse>
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        TypedSwitchCache<TCommand, TResponse>.Dispatcher = dispatch;
        TypedSwitchCache<TCommand, TResponse>.Generation = Volatile.Read(ref _switchGeneration);
    }

    /// <summary>
    /// Exposed for testing: clears all registered switches.
    /// </summary>
    internal static void ClearSwitches()
    {
        lock (_switchesLock)
        {
            _switches?.Clear();
            _switchesSnapshot = null;
            Interlocked.Increment(ref _switchGeneration);
        }
    }

    internal static ValueTask<TResponse> Send<TCommand, TResponse>(
        ISvcScope scope,
        TCommand command,
        CancellationToken ct
    )
        where TCommand : ICommand<TResponse>
    {
        // Typed fast path, tried before anything else. The legacy switch below is one delegate
        // shared by every request type, so it receives and returns object: it boxes the request
        // when TCommand is a struct, and it boxes the ValueTask<TResponse> it produces (measured on
        // the benchmark command: 24 B/op and 40 B/op respectively). A per-instantiation slot also
        // removes the typeof(TCommand) call, the scan over the switch array and the type switch on
        // a boxed request. Falls through when no typed slot is registered (generated code from an
        // older PicoMediator.Gen) or when the registry was cleared after it was registered.
        var typed = TypedSwitchCache<TCommand, TResponse>.Dispatcher;
        if (
            typed is not null
            && TypedSwitchCache<TCommand, TResponse>.Generation
                == Volatile.Read(ref _switchGeneration)
            && typed(scope, command, ct) is { } dispatched
        )
            return dispatched;

        // Legacy path: lock-free cached snapshot of the object-based switches
        var switches = _switchesSnapshot;

        if (switches is not null)
        {
            foreach (var s in switches)
            {
                var result = s(typeof(TCommand), scope, command, ct);
                if (result is ValueTask<TResponse> typedResult)
                    return typedResult;

                if (result is not null)
                {
                    throw new InvalidOperationException(
                        $"Generated dispatch type mismatch for request '{typeof(TCommand).FullName}': "
                            + $"expected ValueTask<{typeof(TResponse).FullName}>, "
                            + $"got '{result.GetType().FullName}'. "
                            + "This typically indicates a version mismatch between "
                            + "the PicoMediator.Gen generated code and the PicoMediator runtime."
                    );
                }
            }
        }

        // No generated switch handled this request — fall back to direct
        // container resolution. Use TryGetService so the missing-handler
        // failure carries a descriptive message instead of a raw DI
        // resolution exception.
        if (!scope.TryGetService(typeof(ICommandHandler<TCommand, TResponse>), out var handler))
            throw new InvalidOperationException(
                $"No handler registered for {typeof(TCommand).FullName}. "
                    + "Register an ICommandHandler for the command or ensure PicoMediator.Gen "
                    + "can discover its handler implementation."
            );

        return ((ICommandHandler<TCommand, TResponse>)handler).Handle(command, ct);
    }
}

/// <summary>
/// One typed dispatch slot per closed (TCommand, TResponse) pair. A static field of a generic type
/// is per instantiation — reference-type arguments included — so this is an exact slot and not a
/// shared one.
/// </summary>
internal static class TypedSwitchCache<TCommand, TResponse>
    where TCommand : ICommand<TResponse>
{
    internal static Func<ISvcScope, TCommand, CancellationToken, ValueTask<TResponse>?>? Dispatcher;

    internal static int Generation;
}
