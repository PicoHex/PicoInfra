namespace PicoMediator.Tests;

// REVIEW PROBE (adversarial review of the perf lane's "Transient -> Scoped" on the base-publish
// bridge). These tests make the lifetime of the generated bridge subscriber an OBSERVABLE
// contract instead of an accident, and record why reuse is or is not safe.
//
// The bridge is the generated `EventDispatcher_<Base>_<Assembly>` class that a base-typed
// publish resolves in order to reach subscribers of derived concrete events. It has its own
// event hierarchy here so the bridge population is deterministic.
public class Review_BridgeLifetimeTests
{
    public interface IRvDomain : IEvent { }

    public sealed record RvPaid(int Id) : IRvDomain;

    public sealed class RvPaidSubscriber : ISubscriber<RvPaid>
    {
        public List<int> Received { get; } = [];

        public ValueTask Handle(RvPaid e, CancellationToken ct)
        {
            Received.Add(e.Id);
            return ValueTask.CompletedTask;
        }
    }

    private const string BridgeTypePrefix = "EventDispatcher_";

    /// <summary>
    /// Returns the generated bridge(s) registered under the base key. Throws if none is found:
    /// a test that silently found nothing would "pass" while proving nothing.
    /// </summary>
    private static List<object> Bridges(ISvcScope scope)
    {
        var bridges = new List<object>();
        if (!scope.TryGetServices(typeof(ISubscriber<IRvDomain>), out var services))
            throw new InvalidOperationException(
                "no ISubscriber<IRvDomain> registration at all - bridge generation assumption is wrong"
            );

        for (var i = 0; i < services.Count; i++)
        {
            var t = services[i].GetType();
            if (t.Name.StartsWith(BridgeTypePrefix, StringComparison.Ordinal))
                bridges.Add(services[i]);
        }

        if (bridges.Count == 0)
            throw new InvalidOperationException(
                "no bridge found under ISubscriber<IRvDomain>; found: "
                    + string.Join(", ", services.Select(s => s.GetType().Name))
            );

        return bridges;
    }

    private static async Task PublishDerivedTwice(IMediator mediator)
    {
        await mediator.Publish<IRvDomain>(new RvPaid(1));
        await mediator.Publish<IRvDomain>(new RvPaid(2));
    }

    // THE DISCRIMINATOR: with Transient every resolution is a fresh instance; with Scoped the
    // scope hands back the same one. Nothing else in the suite observes this.
    // FAILS on Transient, PASSES on Scoped.
    [Test]
    public async Task Bridge_SameScope_IsReusedAcrossPublishes()
    {
        var container = new SvcContainer();
        container.RegisterScoped<ISubscriber<RvPaid>>(_ => new RvPaidSubscriber());
        container.AddPicoMediator();
        container.Build();

        await using var scope = container.CreateScope();
        var mediator = scope.GetService<IMediator>();

        var first = Bridges(scope);
        await PublishDerivedTwice(mediator);
        var second = Bridges(scope);

        await Assert.That(first.Count).IsEqualTo(second.Count);
        for (var i = 0; i < first.Count; i++)
        {
            await Assert
                .That(ReferenceEquals(first[i], second[i]))
                .IsTrue()
                .Because(
                    "the bridge is a pure function of the scope it was resolved from, so a scoped "
                        + "registration must hand back one instance per scope; a fresh instance per "
                        + "resolve means the registration is Transient"
                );
        }
    }

    // Pins that the cache is PER SCOPE and not global.
    [Test]
    public async Task Bridge_DifferentScopes_AreNotReused()
    {
        var container = new SvcContainer();
        container.RegisterScoped<ISubscriber<RvPaid>>(_ => new RvPaidSubscriber());
        container.AddPicoMediator();
        container.Build();

        await using var scope1 = container.CreateScope();
        await using var scope2 = container.CreateScope();

        var inScope1 = Bridges(scope1);
        var inScope2 = Bridges(scope2);

        await Assert.That(inScope1.Count).IsEqualTo(inScope2.Count);
        for (var i = 0; i < inScope1.Count; i++)
        {
            await Assert
                .That(ReferenceEquals(inScope1[i], inScope2[i]))
                .IsFalse()
                .Because(
                    "a bridge captures the ISvcScope it was resolved from; sharing it across scopes "
                        + "would forward events into the wrong scope"
                );
        }
    }

    // SAFETY of reuse: a reused bridge must still route to the RESOLVING scope's handlers.
    // Passes on both Transient and Scoped - that is the point: reuse must not change delivery.
    [Test]
    public async Task Bridge_Reused_StillDeliversToScopeLocalHandlers()
    {
        var container = new SvcContainer();
        container.RegisterScoped<ISubscriber<RvPaid>>(_ => new RvPaidSubscriber());
        container.AddPicoMediator();
        container.Build();

        await using var scope1 = container.CreateScope();
        await using var scope2 = container.CreateScope();

        var m1 = scope1.GetService<IMediator>();
        var m2 = scope2.GetService<IMediator>();

        await m1.Publish<IRvDomain>(new RvPaid(10));
        await m2.Publish<IRvDomain>(new RvPaid(20));
        await m1.Publish<IRvDomain>(new RvPaid(11));

        var s1 = (RvPaidSubscriber)scope1.GetService<ISubscriber<RvPaid>>();
        var s2 = (RvPaidSubscriber)scope2.GetService<ISubscriber<RvPaid>>();

        await Assert.That(s1.Received).IsEquivalentTo(new[] { 10, 11 });
        await Assert.That(s2.Received).IsEquivalentTo(new[] { 20 });
    }

    // WHY the lifetime change is not a disposal-behaviour change: the bridge is not disposable,
    // so "never disposed" (Transient) and "tracked by the scope, disposed at scope end" (Scoped)
    // coincide - the scope has nothing to dispose.
    [Test]
    public async Task Bridge_IsNotDisposable_SoDisposalSemanticsAreUnchanged()
    {
        var container = new SvcContainer();
        container.RegisterScoped<ISubscriber<RvPaid>>(_ => new RvPaidSubscriber());
        container.AddPicoMediator();
        container.Build();

        await using var scope = container.CreateScope();
        foreach (var bridge in Bridges(scope))
        {
            await Assert.That(bridge is IDisposable).IsFalse();
            await Assert.That(bridge is IAsyncDisposable).IsFalse();
        }
    }

    // WHY reuse is safe at all: the bridge holds no mutable state beyond the scope reference.
    // If a future bridge grew a mutable field, Scoped would start sharing it across publishes
    // and this test is the tripwire.
    [Test]
    public async Task Bridge_HasNoMutableState()
    {
        var container = new SvcContainer();
        container.RegisterScoped<ISubscriber<RvPaid>>(_ => new RvPaidSubscriber());
        container.AddPicoMediator();
        container.Build();

        await using var scope = container.CreateScope();
        foreach (var bridge in Bridges(scope))
        {
            var fields = bridge
                .GetType()
                .GetFields(
                    System.Reflection.BindingFlags.Instance
                        | System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic
                );
            await Assert.That(fields.Length).IsEqualTo(1);
            await Assert.That(fields[0].IsInitOnly).IsTrue();
            await Assert
                .That(typeof(ISvcScope).IsAssignableFrom(fields[0].FieldType))
                .IsTrue()
                .Because(
                    "the only state a bridge may hold is the scope it forwards through; anything "
                        + "else would be shared across every publish in the scope once it is Scoped"
                );
        }
    }

    // Resolving after the scope is disposed must still fail, and fail the same way as before
    // the lifetime change (the guard runs before any lifetime is consulted).
    [Test]
    public async Task Bridge_AfterScopeDisposed_Throws()
    {
        var container = new SvcContainer();
        container.RegisterScoped<ISubscriber<RvPaid>>(_ => new RvPaidSubscriber());
        container.AddPicoMediator();
        container.Build();

        var scope = container.CreateScope();
        _ = Bridges(scope);
        await scope.DisposeAsync();

        var threw = false;
        try
        {
            _ = Bridges(scope);
        }
        catch (ObjectDisposedException)
        {
            threw = true;
        }

        await Assert.That(threw).IsTrue().Because("a disposed scope must not serve resolutions");
    }
}

// Concurrency probe: with Scoped every publish in a scope shares ONE bridge instance, where
// Transient gave each publish its own. This is the test that would fail if the bridge were not
// the immutable object the change assumes, or if scoped resolution were not thread-safe.
public class Review_BridgeConcurrencyTests
{
    public interface IRvCDomain : IEvent { }

    public sealed record RvC(int Id) : IRvCDomain;

    public sealed class RvCSubscriber : ISubscriber<RvC>
    {
        public static int Count;

        public ValueTask Handle(RvC e, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            return ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task ConcurrentPublishes_OnOneScope_ShareOneBridgeWithoutInterference()
    {
        const int Threads = 16;
        const int PerThread = 200;

        var container = new SvcContainer();
        container.AddPicoMediator();
        container.Build();

        await using var scope = container.CreateScope();
        var mediator = scope.GetService<IMediator>();

        scope.TryGetServices(typeof(ISubscriber<RvC>), out var subs);
        var registrations = subs?.Count ?? 0;
        await Assert.That(registrations).IsGreaterThan(0);

        Interlocked.Exchange(ref RvCSubscriber.Count, 0);

        var tasks = new Task[Threads];
        for (var t = 0; t < Threads; t++)
        {
            tasks[t] = Task.Run(async () =>
            {
                for (var i = 0; i < PerThread; i++)
                    await mediator.Publish<IRvCDomain>(new RvC(i));
            });
        }

        await Task.WhenAll(tasks);

        await Assert
            .That(Volatile.Read(ref RvCSubscriber.Count))
            .IsEqualTo(Threads * PerThread * registrations);
    }
}
