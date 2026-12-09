namespace PicoDI;

public sealed partial class SvcContainer
{
    /// <summary>
    /// Adds the <c>IEnumerable&lt;T&gt;</c> wrapper for every service type <c>T</c> present in
    /// <paramref name="cache"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This replaces the per-type wrapper blocks the source generator used to emit — the single
    /// largest remaining source of generated code in a consumer assembly (one 7-line
    /// <c>container.Register(...)</c> call per service type). Nothing replaces it in generated code:
    /// the wrapper is derived here from the registry that <see cref="Build"/> is about to freeze, so
    /// the wrapper is registered for exactly the types that are actually registered.
    /// </para>
    /// <para>
    /// <b>Must be called with the complete registration cache, before it is frozen.</b> After
    /// <see cref="Build"/> the registry is a <see cref="System.Collections.Frozen.FrozenDictionary{TKey,TValue}"/>
    /// and cannot be added to, so a wrapper cannot be created lazily on first resolve — it either
    /// exists when the container is frozen or it never will.
    /// </para>
    /// <para>
    /// <b>Semantics preserved from the generated blocks:</b> lifetime <see cref="SvcLifetime.Transient"/>,
    /// and a single resolution returns a fresh snapshot of <c>GetServices(typeof(T))</c> in
    /// registration order. A user registration of <c>IEnumerable&lt;T&gt;</c> still wins twice over:
    /// it is registered first (so the added wrapper's registration is not the one a single resolve
    /// returns) and the skip below keeps the registry at one built-in wrapper rather than two.
    /// </para>
    /// <para>
    /// <b>One deliberate difference from the generated arrangement.</b> The source generator only saw
    /// the registrations written in source it analysed, so a type registered by hand — or through an
    /// extension method — had no <c>IEnumerable&lt;T&gt;</c> wrapper at all. Deriving the wrappers from the registry covers those too. Nothing that
    /// resolved before changes meaning: the set of resolvable <c>IEnumerable&lt;T&gt;</c> types can
    /// only grow, and a type that is not registered still has no wrapper.
    /// </para>
    /// </remarks>
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:RequiresDynamicCode",
        Justification = "The wrapper key is the only runtime-constructed type here, and it is safe "
            + "for exactly the elements that reach it: value-type elements are skipped above under "
            + "AOT because their T[] has no native code, and a reference-type element resolves "
            + "through ILC's universal canonical sharing, which exists for a generic interface "
            + "instantiated over reference types. Measured on a win-x64 NativeAOT publish of a "
            + "consumer: interface, sealed class, generic class and an interface implemented by a "
            + "struct all resolve to T[]. Suppressed rather than restructured because the "
            + "alternative - emitting one wrapper per type from the generator again - re-adds the "
            + "generated code this method was added to remove."
    )]
    internal static void AddEnumerableRegistrations(
        Dictionary<Type, List<SvcRuntimeRegistration>> cache
    )
    {
        // Collected first, applied after: adding to the dictionary being enumerated is invalid, and
        // materialising the keys is cheaper than a second dictionary of pending keys.
        List<(Type WrapperType, SvcRuntimeRegistration Registration)>? wrappers = null;

        foreach (var (serviceType, _) in cache)
        {
            // IEnumerable<T> is not an element type. A registry that already carries a wrapper — one
            // emitted by an older generator, or registered by the user — must not gain
            // IEnumerable<IEnumerable<T>> on top of it.
            if (IsEnumerableWrapper(serviceType))
                continue;

            // An open generic registration (Register(typeof(IRepo<>), typeof(Repo<>))) is kept in the
            // registry as an OPEN Type. MakeGenericType accepts it — silently producing
            // IEnumerable<IRepo<T>>, a key no closed lookup can ever equal — so without this guard the
            // registry would gain an inert open key and IsRegistered would start answering true for it.
            // The generator never emitted a wrapper for an open type either: it grouped discovered
            // registrations by their CLOSED service type name. Skipping keeps that.
            if (serviceType.ContainsGenericParameters)
                continue;

            // Under NativeAOT the element array for a VALUE-TYPE element cannot be created at run
            // time: Array.CreateInstance needs the native code for `T[]`, which ILC only emits for
            // arrays it can see statically (measured: `int[]` happens to be present, an arbitrary
            // struct's `T[]` is not, and the difference is an implementation detail). Without this
            // guard such a registration would turn Build() itself into a NotSupportedException —
            // a startup crash where the generated arrangement simply had no wrapper. Skipping keeps
            // the pre-change behaviour instead. Under JIT the guard never fires.
            if (serviceType.IsValueType && !RuntimeFeature.IsDynamicCodeSupported)
                continue;

            // The wrapper's key is a closed generic over a type that is only known at runtime.
            // Build() runs once, on the startup path; no resolution ever reaches this.
            var wrapperType = typeof(IEnumerable<>).MakeGenericType(serviceType);

            // A user registration wins, and one wrapper is the whole contribution per type: a second
            // entry would turn GetServices(typeof(IEnumerable<T>)) from one result into two.
            if (cache.ContainsKey(wrapperType))
                continue;

            var elementType = serviceType;
            wrappers ??= [];
            wrappers.Add(
                (
                    wrapperType,
                    SvcRuntimeRegistration.Create(
                        SvcDescriptor.Create(
                            wrapperType,
                            scope =>
                                CreateElementArray(elementType, scope.GetServices(elementType)),
                            SvcLifetime.Transient
                        )
                    )
                )
            );
        }

        if (wrappers is null)
            return;

        foreach (var (wrapperType, registration) in wrappers)
            cache[wrapperType] = [registration];
    }

    /// <summary>True when <paramref name="type"/> is exactly <c>IEnumerable&lt;T&gt;</c> for some T.</summary>
    private static bool IsEnumerableWrapper(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>);

    /// <summary>
    /// Materialises the resolved services as a <c>T[]</c>, the shape the generated wrapper produced
    /// through <c>Enumerable.ToArray(Cast&lt;T&gt;(...))</c>.
    /// </summary>
    /// <remarks>
    /// Hand-written rather than <c>Enumerable.ToArray</c> so the element type can stay a runtime
    /// <see cref="Type"/>. The cast the generated version performed is still applied —
    /// <see cref="Array.SetValue(object, int)"/> rejects an element that is not assignable to
    /// <c>T</c>, so a mis-registered element fails here exactly as it failed there.
    /// </remarks>
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:RequiresDynamicCode",
        Justification = "Only reference-type elements reach this method: the value-type case is "
            + "skipped in AddEnumerableRegistrations under AOT because an arbitrary struct's T[] "
            + "has no native code. For a reference-type element the array type is shared by ILC's "
            + "canonical instantiation, so Array.CreateInstance resolves. Measured on a win-x64 "
            + "NativeAOT publish of a consumer: interface, sealed class, generic class and an "
            + "interface implemented by a struct all yield T[]."
    )]
    private static object CreateElementArray(Type elementType, IReadOnlyList<object> services)
    {
        var array = Array.CreateInstance(elementType, services.Count);
        for (var i = 0; i < array.Length; i++)
            array.SetValue(services[i], i);
        return array;
    }
}
