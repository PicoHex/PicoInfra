namespace PicoMediator;

public sealed class Mediator(ISvcScope scope) : IMediator
{
    /// <summary>
    /// Optional callback invoked when a notification has no registered handlers.
    /// Receives the notification type name. Silent drop by default (PUB/SUB semantics).
    /// </summary>
    public Action<string>? OnNoSubscribers { get; set; }

    public ValueTask<TResponse> Send<TCommand, TResponse>(
        TCommand command,
        CancellationToken ct = default
    )
        where TCommand : ICommand<TResponse> =>
        GeneratedDispatch.Send<TCommand, TResponse>(scope, command, ct);

    public async ValueTask Publish<TEvent>(TEvent @event, CancellationToken ct = default)
        where TEvent : INotification
    {
        if (!scope.TryGetServices(typeof(ISubscriber<TEvent>), out var rawServices))
        {
            OnNoSubscribers?.Invoke(typeof(TEvent).FullName!);
            return;
        }

        // Index loop, not foreach: `rawServices` is typed IReadOnlyList<object>, so foreach
        // binds to IEnumerable<object>.GetEnumerator() and allocates an array enumerator on every
        // publish (measured: 32 B/op of the 88 B a one-subscriber publish cost). The list is built
        // fresh by TryGetServices for this very call, so indexing cannot observe a mutation that
        // enumerating would have rejected. Delivery order is unchanged.
        List<Exception>? exceptions = null;
        for (var i = 0; i < rawServices.Count; i++)
        {
            var h = (ISubscriber<TEvent>)rawServices[i];
            try
            {
                await h.Handle(@event, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                exceptions ??= [];
                exceptions.Add(ex);
            }
        }

        if (exceptions is { Count: > 0 })
            throw new AggregateException(exceptions);
    }

    public async ValueTask PublishParallel<TEvent>(TEvent @event, CancellationToken ct = default)
        where TEvent : INotification
    {
        if (!scope.TryGetServices(typeof(ISubscriber<TEvent>), out var rawServices))
        {
            OnNoSubscribers?.Invoke(typeof(TEvent).FullName!);
            return;
        }

        var count = rawServices.Count;
        var tasks = new Task[count];
        var exceptions = new Exception?[count];

        for (var i = 0; i < count; i++)
        {
            var idx = i;
            var handler = (ISubscriber<TEvent>)rawServices[idx];
            tasks[i] = HandleSafelyAsync(handler, @event, ct, exceptions, idx);
        }

        await Task.WhenAll(tasks);

        // Built only when something actually failed. Success is the common path, and this list
        // plus its backing array used to be allocated on every call and thrown away.
        List<Exception>? actual = null;
        foreach (var e in exceptions)
        {
            if (e is not null)
                (actual ??= new List<Exception>(count)).Add(e);
        }

        if (actual is { Count: > 0 })
            throw new AggregateException(actual);
    }

    private static async Task HandleSafelyAsync<TEvent>(
        ISubscriber<TEvent> subscriber,
        TEvent @event,
        CancellationToken ct,
        Exception?[] exceptions,
        int index
    )
        where TEvent : INotification
    {
        try
        {
            await subscriber.Handle(@event, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            exceptions[index] = ex;
        }
    }
}
