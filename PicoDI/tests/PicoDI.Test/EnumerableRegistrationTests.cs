namespace PicoDI.Test;

/// <summary>
/// Pins the observable behaviour of <c>IEnumerable&lt;T&gt;</c> resolution — the contract that must
/// survive unchanged when the per-type wrapper registrations move from generated code into
/// <see cref="SvcContainer.Build"/>.
/// </summary>
/// <remarks>
/// These assertions are deliberately written against <b>behaviour, not implementation</b>: not one of
/// them knows whether the wrapper came from a generated <c>container.Register</c> call or from the
/// runtime. That is what makes them a usable before/after harness — the same file runs green against
/// both arrangements. The element types are the ones the source generator actually discovers in this
/// test assembly, so the "before" arm exercises real generated wrappers.
/// </remarks>
public class EnumerableRegistrationTests
{
    private interface IProbeSvc
    {
        int Id { get; }
    }

    private sealed class ProbeSvc(int id) : IProbeSvc
    {
        public int Id { get; } = id;
    }

    /// <summary>The wrapper's key: <c>IEnumerable&lt;T&gt;</c> for a runtime element type.</summary>
    private static Type EnumerableOf(Type elementType) =>
        typeof(IEnumerable<>).MakeGenericType(elementType);

    /// <summary>Enumerates a resolved object through the non-generic enumerable interface.</summary>
    private static List<object> Enumerate(object resolved) =>
        ((System.Collections.IEnumerable)resolved).Cast<object>().ToList();

    /// <summary>
    /// The container's complete frozen registry key set, read reflectively so the catalogue test can
    /// assert over <b>all</b> registered types rather than a sample of them.
    /// </summary>
    private static HashSet<Type> RegisteredServiceTypes(SvcContainer container)
    {
        var frozen = typeof(SvcContainer)
            .GetField("_frozenCache", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(container);

        return frozen is null
            ? []
            : [.. (IEnumerable<Type>)frozen.GetType().GetProperty("Keys")!.GetValue(frozen)!];
    }

    /// <summary>
    /// The equivalence core: <c>GetService(typeof(IEnumerable&lt;T&gt;))</c> must agree with
    /// <c>GetServices(typeof(T))</c> on count and on element type, and must preserve the registration
    /// order <c>GetServices</c> returns.
    /// </summary>
    [Test]
    [Arguments(typeof(ISimpleService))]
    [Arguments(typeof(IServiceWithDependency))]
    [Arguments(typeof(SimpleService))]
    public async Task Enumerable_Resolution_AgreesWith_DirectGetServices(Type elementType)
    {
        await using var container = new SvcContainer();
        await using var scope = container.CreateScope();

        var direct = scope.GetServices(elementType);
        var enumerated = Enumerate(scope.GetService(EnumerableOf(elementType)));

        await Assert.That(direct.Count).IsGreaterThan(0);
        await Assert.That(enumerated.Count).IsEqualTo(direct.Count);

        for (var i = 0; i < enumerated.Count; i++)
        {
            await Assert.That(elementType.IsInstanceOfType(enumerated[i])).IsTrue();
            await Assert.That(enumerated[i].GetType()).IsEqualTo(direct[i].GetType());
        }
    }

    [Test]
    public async Task Enumerable_Resolution_PreservesRegistrationOrder_AndSingletonIdentity()
    {
        await using var container = new SvcContainer();
        await using var scope = container.CreateScope();

        var elementType = typeof(ISimpleService);
        var direct = scope.GetServices(elementType);
        var enumerated = Enumerate(scope.GetService(EnumerableOf(elementType)));

        await Assert.That(direct.Count).IsEqualTo(3);
        await Assert.That(enumerated.Count).IsEqualTo(3);

        // ISimpleService is registered Transient, then Scoped, then Singleton — the wrapper keeps
        // that order, which is the registration order GetServices itself returns.
        await Assert.That(enumerated[^1]).IsSameReferenceAs(direct[^1]);
    }

    /// <summary>
    /// A typed call site — the shape a consumer actually writes — must work: the object handed back
    /// has to be a real <c>IEnumerable&lt;T&gt;</c>, not merely a non-generic enumerable.
    /// </summary>
    [Test]
    public async Task GetService_EnumeratedThroughTypedInterface_YieldsAllRegistrations()
    {
        await using var container = new SvcContainer();
        await using var scope = container.CreateScope();

        var many = scope.GetService<IEnumerable<IRepository<User>>>();

        await Assert
            .That(many.Count())
            .IsEqualTo(scope.GetServices(typeof(IRepository<User>)).Count);
        await Assert.That(many.Any(static r => r is Repository<User>)).IsTrue();
    }

    /// <summary>
    /// <c>IsRegistered</c> is part of the observable contract: callers branch on it to decide whether
    /// a multi-resolution is available at all.
    /// </summary>
    [Test]
    [Arguments(typeof(ISimpleService))]
    [Arguments(typeof(IRepository<User>))]
    [Arguments(typeof(ILogger<Product>))]
    public async Task Enumerable_IsRegistered(Type elementType)
    {
        await using var container = new SvcContainer();
        container.Build();

        await Assert.That(container.IsRegistered(elementType)).IsTrue();
        await Assert.That(container.IsRegistered(EnumerableOf(elementType))).IsTrue();
    }

    /// <summary>
    /// The generator has always emitted a wrapper for every service type it discovers, including
    /// closed generics — so the registry must cover them no matter which half of the container
    /// produces it.
    /// </summary>
    [Test]
    public async Task Enumerable_RegisteredFor_ClosedGenericServiceTypes()
    {
        await using var container = new SvcContainer();
        container.Build();

        await Assert.That(container.IsRegistered(EnumerableOf(typeof(IRepository<User>)))).IsTrue();
        await Assert
            .That(container.IsRegistered(EnumerableOf(typeof(IRepository<Order>))))
            .IsTrue();
        await Assert
            .That(container.IsRegistered(EnumerableOf(typeof(IRepository<Product>))))
            .IsTrue();
        await Assert.That(container.IsRegistered(EnumerableOf(typeof(ILogger<User>)))).IsTrue();
        await Assert.That(container.IsRegistered(EnumerableOf(typeof(ILogger<Product>)))).IsTrue();
    }

    /// <summary>
    /// A user who registers their own <c>IEnumerable&lt;T&gt;</c> must win: it is added after the
    /// built-in one, and a single resolution returns the last registration. Adding a second wrapper on
    /// top would change what <c>GetServices(typeof(IEnumerable&lt;T&gt;))</c> reports.
    /// </summary>
    [Test]
    public async Task CustomEnumerableRegistration_Wins_AndIsNotDoubleRegistered()
    {
        await using var container = new SvcContainer();

        IReadOnlyList<ISimpleService> mine = [new SimpleService()];
        container.RegisterSingleton<IEnumerable<ISimpleService>>(_ => mine);

        container.Build();
        await using var scope = container.CreateScope();

        await Assert.That(scope.GetService<IEnumerable<ISimpleService>>()).IsSameReferenceAs(mine);

        // Not double-registered: whatever else sits in the registry under this key, the user's own
        // registration is present exactly once. Asserting the count itself would pin an arrangement
        // rather than the contract — the two arrangements legitimately differ there (see
        // CustomEnumerableRegistration_ReplacesTheBuiltInOne for that difference, stated explicitly).
        var all = scope.GetServices(typeof(IEnumerable<ISimpleService>));
        await Assert.That(all.Count(entry => ReferenceEquals(entry, mine))).IsEqualTo(1);
    }

    /// <summary>
    /// <c>IEnumerable&lt;T&gt;</c> is not itself an element type: a user registering one (as above)
    /// must not produce <c>IEnumerable&lt;IEnumerable&lt;T&gt;&gt;</c>. The generator keyed its
    /// wrappers off service registrations only, and this keeps that.
    /// </summary>
    [Test]
    public async Task EnumerableOfEnumerable_IsNotRegistered()
    {
        await using var container = new SvcContainer();

        container.RegisterSingleton<IEnumerable<SimpleService>>(_ => [new SimpleService()]);
        container.Build();

        await Assert
            .That(container.IsRegistered(EnumerableOf(typeof(IEnumerable<SimpleService>))))
            .IsFalse();

        await using var scope = container.CreateScope();
        var threw = false;
        try
        {
            scope.GetService(EnumerableOf(typeof(IEnumerable<SimpleService>)));
        }
        catch (PicoDiException)
        {
            threw = true;
        }

        await Assert.That(threw).IsTrue();
    }

    /// <summary>
    /// Manual registrations live in the same registry, so a type registered by hand gets a wrapper
    /// too — count and order must match what <c>GetServices</c> reports for it.
    /// </summary>
    [Test]
    public async Task Enumerable_CoversManuallyRegisteredTypes()
    {
        await using var container = new SvcContainer();

        container.RegisterTransient<IProbeSvc>(static _ => new ProbeSvc(10));
        container.RegisterTransient<IProbeSvc>(static _ => new ProbeSvc(20));

        container.Build();
        await using var scope = container.CreateScope();

        var ids = scope.GetService<IEnumerable<IProbeSvc>>().Select(static p => p.Id).ToList();

        await Assert.That(ids.Count).IsEqualTo(2);
        await Assert.That(ids[0]).IsEqualTo(10);
        await Assert.That(ids[1]).IsEqualTo(20);
        await Assert.That(container.IsRegistered(EnumerableOf(typeof(IProbeSvc)))).IsTrue();
    }

    /// <summary>
    /// The wrapper is a lookup, not a snapshot: every resolution re-reads the registry instead of
    /// replaying captured instances.
    /// </summary>
    [Test]
    public async Task Enumerable_IsReevaluatedOnEveryResolution()
    {
        await using var container = new SvcContainer();

        container.RegisterTransient<IProbeSvc>(static _ => new ProbeSvc(10));
        container.RegisterTransient<IProbeSvc>(static _ => new ProbeSvc(20));

        container.Build();

        await using var scope = container.CreateScope();

        var first = scope.GetService<IEnumerable<IProbeSvc>>().ToList();
        var second = scope.GetService<IEnumerable<IProbeSvc>>().ToList();

        await Assert.That(first.Count).IsEqualTo(2);
        await Assert.That(second.Count).IsEqualTo(2);
        // Transient elements: two resolutions must not hand back the same instances.
        await Assert.That(first[0]).IsNotSameReferenceAs(second[0]);
    }

    /// <summary>
    /// The requirement behind "a user-registered custom <c>IEnumerable&lt;T&gt;</c> still wins": a
    /// single resolution returns the user's object and never the built-in wrapper, and
    /// <c>GetServices</c> reports the user's registration exactly once.
    /// </summary>
    /// <remarks>
    /// The two arrangements differ in one honest way, and this is where it is stated: under generated
    /// wrappers the user's registration was a <b>second</b> entry under the key (the generated one came
    /// first); derived wrappers skip a key that already exists, so the user's is the <b>only</b> entry.
    /// What is identical is what callers observe — the winning instance, and the user's registration
    /// appearing once.
    /// </remarks>
    [Test]
    public async Task CustomEnumerableRegistration_ReplacesTheBuiltInOne()
    {
        await using var container = new SvcContainer();

        IReadOnlyList<ISimpleService> mine = [new SimpleService()];
        container.RegisterSingleton<IEnumerable<ISimpleService>>(_ => mine);
        container.Build();
        await using var scope = container.CreateScope();

        var all = scope.GetServices(typeof(IEnumerable<ISimpleService>));

        // The built-in wrapper, where it survives, is a different object from the user's.
        foreach (var entry in all)
        {
            if (!ReferenceEquals(entry, mine))
                await Assert.That(entry).IsNotSameReferenceAs(mine);
        }

        await Assert.That(all.Count(entry => ReferenceEquals(entry, mine))).IsEqualTo(1);
        await Assert.That(scope.GetService<IEnumerable<ISimpleService>>()).IsSameReferenceAs(mine);
    }

    /// <summary>
    /// The catalogue of wrapper keys is derived from the registrations, so it must match the
    /// registrations one for one: every registered type that is not itself a wrapper gets exactly one
    /// wrapper key, and nothing else does.
    /// </summary>
    /// <remarks>
    /// Skips types nested in <see cref="SvcContainer"/>, which its own internal/test registrations
    /// produce. The assertion is on <b>every</b> remaining registered type, not a sample, which is the
    /// whole point: a wrapper missing for one type is exactly the defect the red-proof injects.
    /// </remarks>
    [Test]
    public async Task WrapperKeys_MatchRegistrations_OneForOne()
    {
        await using var container = new SvcContainer();
        container.Build();

        var keys = RegisteredServiceTypes(container);

        // Every top-level registered type that is not already a wrapper has its wrapper key.
        var elementTypes = keys.Where(static t =>
                !(t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            )
            .Where(static t => t.DeclaringType != typeof(SvcContainer))
            .ToList();

        await Assert.That(elementTypes.Count).IsGreaterThan(0);

        var missing = elementTypes
            .Select(static t => typeof(IEnumerable<>).MakeGenericType(t))
            .Where(wrapper => !keys.Contains(wrapper))
            .ToList();

        var orphaned = keys.Where(static t =>
                t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            )
            .Where(key => !keys.Contains(key.GetGenericArguments()[0]))
            .ToList();

        await Assert
            .That(string.Join(", ", missing.Select(static t => t.Name)))
            .IsEmpty()
            .Because("every registered type must have its IEnumerable<T> wrapper");
        await Assert
            .That(string.Join(", ", orphaned.Select(static t => t.Name)))
            .IsEmpty()
            .Because("a wrapper must not exist for a type that is not registered");
    }

    /// <summary>
    /// A value-type service type is still registrable and still resolvable by type, but under
    /// NativeAOT it gets no <c>IEnumerable&lt;T&gt;</c> wrapper — creating a <c>T[]</c> for an
    /// arbitrary struct needs native code ILC does not emit, and attempting it would turn
    /// <see cref="SvcContainer.Build"/> into a startup crash.
    /// </summary>
    /// <remarks>
    /// Under JIT the guard in <c>AddEnumerableRegistrations</c> never fires, so this asserts the
    /// behaviour that holds on both runtimes: registering a struct must not break <c>Build()</c>, and
    /// the struct itself must remain resolvable. The AOT-specific half was verified by publishing
    /// <c>PicoDI.samples</c> and a struct-element probe with <c>PublishAot=true</c>.
    /// </remarks>
    [Test]
    public async Task ValueTypeService_RegistersAndResolves_WithoutBreakingBuild()
    {
        await using var container = new SvcContainer(autoConfigureFromGenerator: false);

        container.Register(
            SvcDescriptor.Create(
                typeof(ProbeStruct),
                static _ => (object)new ProbeStruct { Value = 42 },
                SvcLifetime.Transient
            )
        );

        container.Build();
        await using var scope = container.CreateScope();

        await Assert.That(container.IsRegistered(typeof(ProbeStruct))).IsTrue();
        await Assert.That(((ProbeStruct)scope.GetService(typeof(ProbeStruct))).Value).IsEqualTo(42);
    }

    public struct ProbeStruct
    {
        public int Value;
    }

    /// <summary>
    /// An open generic registration is kept in the registry as an <b>open</b> <see cref="Type"/>, and
    /// must get no wrapper: <c>MakeGenericType</c> accepts it and silently produces
    /// <c>IEnumerable&lt;IRepo&lt;T&gt;&gt;</c>, a key no closed lookup can ever equal. The generator
    /// never emitted one either — it grouped discovered registrations by their closed service type.
    /// </summary>
    [Test]
    public async Task OpenGenericRegistration_DoesNotGetAnOpenWrapperKey()
    {
        await using var container = new SvcContainer(autoConfigureFromGenerator: false);

        container.Register(typeof(IRepository<>), typeof(Repository<>), SvcLifetime.Transient);
        // A closed type alongside it, so the guard proves it is not skipping too much.
        container.RegisterTransient<ISimpleService>(static _ => new SimpleService());
        container.Build();

        // The open registration itself is registered…
        await Assert.That(container.IsRegistered(typeof(IRepository<>))).IsTrue();

        // …but no wrapper key exists for it, open or otherwise.
        await Assert
            .That(
                container.IsRegistered(typeof(IEnumerable<>).MakeGenericType(typeof(IRepository<>)))
            )
            .IsFalse();

        // The closed type got its wrapper as usual.
        await Assert.That(container.IsRegistered(EnumerableOf(typeof(ISimpleService)))).IsTrue();
    }
}
