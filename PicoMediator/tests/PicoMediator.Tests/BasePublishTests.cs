namespace PicoMediator.Tests;

// Contract tests for base-typed publish (generated bridge subscribers).
// Event types are dedicated to this class so subscriber counts stay
// deterministic across test files.

public class BasePublishTests
{
    public interface IBpDomain : IEvent { }

    public record BpPaid(int Id) : IBpDomain;

    public record BpShipped(int Id) : IBpDomain;

    // Struct events must be supported by the event graph scan (dispatcher
    // cases + base-typed delivery).
    public readonly record struct BpStructPaid(int Id) : IEvent;

    public sealed class BpStructSubscriber : ISubscriber<BpStructPaid>
    {
        public List<int> Received { get; } = [];

        public ValueTask Handle(BpStructPaid e, CancellationToken ct)
        {
            Received.Add(e.Id);
            return ValueTask.CompletedTask;
        }
    }

    public sealed class BpPaidSubscriber : ISubscriber<BpPaid>
    {
        public bool Throw;
        public List<int> Received { get; } = [];

        public ValueTask Handle(BpPaid e, CancellationToken ct)
        {
            if (Throw)
                throw new InvalidOperationException($"boom:{e.Id}");
            Received.Add(e.Id);
            return ValueTask.CompletedTask;
        }
    }

    public sealed class BpShippedSubscriber : ISubscriber<BpShipped>
    {
        public List<int> Received { get; } = [];

        public ValueTask Handle(BpShipped e, CancellationToken ct)
        {
            Received.Add(e.Id);
            return ValueTask.CompletedTask;
        }
    }

    // Base-declared subscriber (audit-style): receives base-typed publishes directly.
    public sealed class BpAuditSubscriber : ISubscriber<IEvent>
    {
        public List<int> Received { get; } = [];

        public ValueTask Handle(IEvent e, CancellationToken ct)
        {
            Received.Add(1);
            return ValueTask.CompletedTask;
        }
    }

    // Concrete (non-abstract) base event + derived event, both with subscribers of their own.
    // This is the shape that used to make the generated switch arm for the derived type
    // unreachable (CS8120): two related arms in one dispatcher. It is declared here so the TEST
    // PROJECT itself is a compile-time regression fixture - without the depth ordering in
    // PicoMediator.Gen this file does not compile - and so the runtime contract below is pinned
    // on the same graph.
    public interface IBpConcreteDomain : IEvent { }

    public record BpConcreteOrder(int Id) : IBpConcreteDomain;

    public sealed record BpConcretePaid(int Id) : BpConcreteOrder(Id);

    public sealed class BpConcreteOrderSubscriber : ISubscriber<BpConcreteOrder>
    {
        public List<int> Received { get; } = [];

        public ValueTask Handle(BpConcreteOrder e, CancellationToken ct)
        {
            Received.Add(e.Id);
            return ValueTask.CompletedTask;
        }
    }

    public sealed class BpConcretePaidSubscriber : ISubscriber<BpConcretePaid>
    {
        public List<int> Received { get; } = [];

        public ValueTask Handle(BpConcretePaid e, CancellationToken ct)
        {
            Received.Add(e.Id);
            return ValueTask.CompletedTask;
        }
    }

    // Keeps container + scope alive for the duration of the test: disposing the
    // scope inside CreateMediator would strand the mediator and any resolved
    // dispatchers on a disposed scope.
    private sealed class TestHarness(SvcContainer container) : IAsyncDisposable
    {
        public required Mediator Mediator { get; init; }

        public ValueTask DisposeAsync() => container.DisposeAsync();
    }

    private static async Task<TestHarness> CreateMediator(Action<SvcContainer>? register = null)
    {
        var container = new SvcContainer(autoConfigureFromGenerator: false);
        register?.Invoke(container);
        container.AddPicoMediator();
        container.Build();
        var scope = container.CreateScope();
        return new TestHarness(container) { Mediator = (Mediator)scope.GetService<IMediator>() };
    }

    [Test]
    public async Task Publish_BaseTypedList_ReachesConcreteSubscribers()
    {
        var paid = new BpPaidSubscriber();
        await using var h = await CreateMediator(c => c.RegisterSingle<ISubscriber<BpPaid>>(paid));
        var mediator = h.Mediator;

        IReadOnlyList<IEvent> events = [new BpPaid(1), new BpPaid(2)];
        foreach (var e in events)
            await mediator.Publish(e); // static type IEvent

        await Assert.That(paid.Received).IsEquivalentTo([1, 2]);
    }

    [Test]
    public async Task Publish_IntermediateBase_ReachesConcreteSubscribers()
    {
        var paid = new BpPaidSubscriber();
        await using var h = await CreateMediator(c => c.RegisterSingle<ISubscriber<BpPaid>>(paid));
        var mediator = h.Mediator;

        await mediator.Publish<IBpDomain>(new BpPaid(7));

        await Assert.That(paid.Received).IsEquivalentTo([7]);
    }

    [Test]
    public async Task Publish_BaseTyped_OneN_FanOut()
    {
        var a = new BpPaidSubscriber();
        var b = new BpPaidSubscriber();
        await using var h = await CreateMediator(c =>
        {
            c.RegisterSingle<ISubscriber<BpPaid>>(a);
            c.RegisterSingle<ISubscriber<BpPaid>>(b);
        });
        var mediator = h.Mediator;

        IReadOnlyList<IEvent> events = [new BpPaid(3)];
        foreach (var e in events)
            await mediator.Publish(e);

        await Assert.That(a.Received).IsEquivalentTo([3]);
        await Assert.That(b.Received).IsEquivalentTo([3]);
    }

    [Test]
    public async Task Publish_BaseTyped_NoDoubleDelivery()
    {
        var paid = new BpPaidSubscriber();
        var audit = new BpAuditSubscriber();
        await using var h = await CreateMediator(c =>
        {
            c.RegisterSingle<ISubscriber<BpPaid>>(paid);
            c.RegisterSingle<ISubscriber<IEvent>>(audit);
        });
        var mediator = h.Mediator;

        IReadOnlyList<IEvent> events = [new BpPaid(5)];
        foreach (var e in events)
            await mediator.Publish(e);

        await Assert.That(paid.Received).IsEquivalentTo([5]); // once via dispatcher
        await Assert.That(audit.Received).IsEquivalentTo([1]); // once directly
    }

    [Test]
    public async Task Publish_BaseTyped_SubscriberThrows_OthersStillRun_Aggregate()
    {
        var good = new BpPaidSubscriber();
        var bad = new BpPaidSubscriber { Throw = true };
        await using var h = await CreateMediator(c =>
        {
            c.RegisterSingle<ISubscriber<BpPaid>>(bad);
            c.RegisterSingle<ISubscriber<BpPaid>>(good);
        });
        var mediator = h.Mediator;

        IReadOnlyList<IEvent> events = [new BpPaid(9)];
        var ex = await Assert.ThrowsAsync(async () =>
        {
            foreach (var e in events)
                await mediator.Publish(e);
        });

        await Assert.That(ex).IsTypeOf<AggregateException>();
        await Assert.That(good.Received).IsEquivalentTo([9]);
    }

    [Test]
    public async Task Publish_BaseTyped_NoSubscribersForRuntimeType_Silent()
    {
        await using var h = await CreateMediator(); // nothing registered
        var mediator = h.Mediator;

        // Documented delta: base-typed publishes never fire OnNoSubscribers
        // (the bridge always exists) — the real contract here is "no throw and
        // no subscriber notification".
        string? notified = null;
        mediator.OnNoSubscribers = name => notified = name;

        IReadOnlyList<IEvent> events = [new BpPaid(1)];
        foreach (var e in events)
            await mediator.Publish(e); // must not throw

        await Assert.That(notified).IsNull();
    }

    [Test]
    public async Task Publish_BaseTyped_StructEvent_ReachesConcreteSubscribers()
    {
        var sub = new BpStructSubscriber();
        await using var h = await CreateMediator(c =>
            c.RegisterSingle<ISubscriber<BpStructPaid>>(sub)
        );

        IReadOnlyList<IEvent> events = [new BpStructPaid(21)];
        foreach (var e in events)
            await h.Mediator.Publish(e);

        await Assert.That(sub.Received).IsEquivalentTo([21]);
    }

    [Test]
    public async Task Publish_ConcreteBaseHierarchy_OneArmPerInstance()
    {
        // Semantics unchanged by the arm ordering: an instance matches exactly one arm, so
        // Forward runs once and the base arm does NOT also fire - even though the derived type
        // is now emitted before its concrete base. Both bridges are exercised (IEvent and the
        // user interface), because both dispatch the same pair.
        var baseSub = new BpConcreteOrderSubscriber();
        var derivedSub = new BpConcretePaidSubscriber();
        await using var h = await CreateMediator(c =>
        {
            c.RegisterSingle<ISubscriber<BpConcreteOrder>>(baseSub);
            c.RegisterSingle<ISubscriber<BpConcretePaid>>(derivedSub);
        });

        // IEvent-typed publish -> bridge for IEvent
        IReadOnlyList<IEvent> events = [new BpConcretePaid(1)];
        foreach (var e in events)
            await h.Mediator.Publish(e);

        // base-interface-typed publish -> bridge for IBpConcreteDomain
        await h.Mediator.Publish<IBpConcreteDomain>(new BpConcretePaid(2));

        await Assert.That(derivedSub.Received).IsEquivalentTo([1, 2]); // exactly once each
        await Assert.That(baseSub.Received).IsEmpty(); // the derived arm does not fall through

        // A base INSTANCE still reaches the base subscriber - that arm is reachable too.
        await h.Mediator.Publish<IBpConcreteDomain>(new BpConcreteOrder(3));

        await Assert.That(baseSub.Received).IsEquivalentTo([3]);
        await Assert.That(derivedSub.Received).IsEquivalentTo([1, 2]);
    }

    [Test]
    public async Task Publish_ExactType_Unchanged_Regression()
    {
        var paid = new BpPaidSubscriber();
        var audit = new BpAuditSubscriber();
        await using var h = await CreateMediator(c =>
        {
            c.RegisterSingle<ISubscriber<BpPaid>>(paid);
            c.RegisterSingle<ISubscriber<IEvent>>(audit);
        });
        var mediator = h.Mediator;

        await mediator.Publish(new BpPaid(11));

        await Assert.That(paid.Received).IsEquivalentTo([11]); // concrete subscriber
        await Assert.That(audit.Received).IsEmpty(); // base subscriber NOT called (variance boundary)
    }

    [Test]
    public async Task AddPicoMediator_NoAutoRegisterHandlers_NoBridges()
    {
        var paid = new BpPaidSubscriber();
        var container = new SvcContainer(autoConfigureFromGenerator: false);
        container.RegisterSingle<ISubscriber<BpPaid>>(paid);
        container.AddPicoMediator(autoRegisterHandlers: false);
        container.Build();
        await using var scope = container.CreateScope();
        var mediator = (Mediator)scope.GetService<IMediator>();

        IReadOnlyList<IEvent> events = [new BpPaid(1)];
        foreach (var e in events)
            await mediator.Publish(e); // no bridge → silent drop (documented)

        await Assert.That(paid.Received).IsEmpty();
    }
}
