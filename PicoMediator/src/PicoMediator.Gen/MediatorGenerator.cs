namespace PicoMediator.Gen;

[Generator(LanguageNames.CSharp)]
public sealed class MediatorGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var handlerDeclarations = context
            .SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) =>
                    node is ClassDeclarationSyntax c && c.BaseList?.Types.Count > 0,
                transform: static (ctx, ct) => GetHandlerInfos(ctx, ct)
            )
            .Where(static x => x.Length > 0)
            .SelectMany(static (x, _) => x);

        var collectedHandlers = handlerDeclarations.Collect();

        // The compilation is needed to decide whether the referenced runtime can take a typed
        // dispatch slot at all (see HasTypedDispatchSupport).
        var combinedDispatch = context.CompilationProvider.Combine(collectedHandlers);

        context.RegisterSourceOutput(combinedDispatch, static (spc, pair) =>
            GenerateDispatch(spc, pair.Left, pair.Right)
        );

        var combined = context.CompilationProvider.Combine(collectedHandlers);

        context.RegisterSourceOutput(combined, static (spc, pair) =>
            GenerateRegistrations(spc, pair.Left, pair.Right)
        );

        var eventDeclarations = context
            .SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) =>
                    node is ClassDeclarationSyntax or RecordDeclarationSyntax
                    && ((TypeDeclarationSyntax)node).BaseList?.Types.Count > 0,
                transform: static (ctx, ct) => GetEventInfos(ctx, ct)
            )
            .Where(static x => x is not null);

        var combinedEvents = context.CompilationProvider.Combine(eventDeclarations.Collect());

        context.RegisterSourceOutput(combinedEvents, static (spc, pair) =>
            GenerateEventDispatchers(spc, pair.Left, pair.Right)
        );

        var callSites = context
            .SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => node is InvocationExpressionSyntax,
                transform: static (ctx, ct) => AnalyzePublishCallSite(ctx, ct)
            )
            .Where(static x => x is not null);

        context.RegisterSourceOutput(
            context
                .CompilationProvider.Combine(eventDeclarations.Collect())
                .Combine(callSites.Collect()),
            static (spc, pair) => ReportBasePublishDiagnostics(spc, pair.Left.Right, pair.Right)
        );
    }

    private enum HandlerKind
    {
        Command,
        Subscribe,
    }

    private static ImmutableArray<HandlerInfo> GetHandlerInfos(
        GeneratorSyntaxContext ctx,
        CancellationToken ct
    )
    {
        if (ctx.Node is not ClassDeclarationSyntax classDecl)
            return [];

        var typeSymbol = ctx.SemanticModel.GetDeclaredSymbol(classDecl, ct) as INamedTypeSymbol;
        var accessibility = typeSymbol?.DeclaredAccessibility;
        if (
            typeSymbol is null
            || typeSymbol.IsAbstract
            || typeSymbol.IsGenericType
            // Private/protected nested classes cannot be instantiated by the
            // generated code (same assembly access only) — skip them.
            || (accessibility != Accessibility.Public && accessibility != Accessibility.Internal)
        )
            return [];

        var results = ImmutableArray.CreateBuilder<HandlerInfo>();
        foreach (var iface in typeSymbol.AllInterfaces)
        {
            if (!iface.IsGenericType)
                continue;

            var constructed = iface.ConstructedFrom;
            if (constructed.ContainingNamespace.ToDisplayString() != "PicoMediator.Abs")
                continue;

            if (constructed.MetadataName == "ICommandHandler`2")
            {
                results.Add(CreateHandlerInfo(HandlerKind.Command, typeSymbol, iface));
            }
            else if (constructed.MetadataName == "ISubscriber`1")
            {
                results.Add(CreateHandlerInfo(HandlerKind.Subscribe, typeSymbol, iface));
            }
        }

        return results.ToImmutable();
    }

    private static HandlerInfo CreateHandlerInfo(
        HandlerKind kind,
        INamedTypeSymbol typeSymbol,
        INamedTypeSymbol iface
    )
    {
        // First public instance ctor wins; ambiguous ctors are the author's
        // responsibility. No public ctor (e.g. internal default ctor) -> no
        // arguments (generated code is in the same assembly, so `new Impl()`
        // still works).
        var ctor = typeSymbol.InstanceConstructors.FirstOrDefault(c =>
            c.DeclaredAccessibility == Accessibility.Public && !c.IsStatic
        );
        var ctorParams = ctor is null
            ? []
            : ctor
                .Parameters.Select(p =>
                    p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                )
                .ToImmutableArray();

        return new HandlerInfo(
            kind,
            iface.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            kind == HandlerKind.Command
                ? iface.TypeArguments[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                : null,
            typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ctorParams
        );
    }

    private static void GenerateRegistrations(
        SourceProductionContext context,
        Compilation compilation,
        ImmutableArray<HandlerInfo> handlers
    )
    {
        if (handlers.IsDefaultOrEmpty)
            return;

        var assemblyName = compilation.AssemblyName ?? "Unknown";
        var safeAssemblyName = SanitizeIdentifier(assemblyName);
        var className = $"MediatorHandlerRegistrations_{safeAssemblyName}";
        var configuratorId = $"pico-mediator::0::{assemblyName}::{className}";

        var sb = new StringBuilder(8192);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine();
        sb.AppendLine("namespace PicoMediator.Generated;");
        sb.AppendLine();
        sb.AppendLine("public static class " + className);
        sb.AppendLine("{");
        sb.AppendLine("    [ModuleInitializer]");
        sb.AppendLine("    internal static void AutoRegister()");
        sb.AppendLine("    {");
        sb.AppendLine("        global::PicoMediator.MediatorAutoSubscriptionRegistry.Register(");
        sb.AppendLine(
            $"            \"{EscapeStringLiteral(configuratorId)}\", static container => ConfigureGeneratedHandlers(container));"
        );
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine(
            "    internal static void ConfigureGeneratedHandlers(global::PicoDI.Abs.ISvcContainer container)"
        );
        sb.AppendLine("    {");

        foreach (var h in handlers)
        {
            var serviceType =
                h.Kind == HandlerKind.Command
                    ? $"global::PicoMediator.Abs.ICommandHandler<{h.RequestType}, {h.ResponseType}>"
                    : $"global::PicoMediator.Abs.ISubscriber<{h.RequestType}>";

            sb.AppendLine($"        if (!container.IsRegistered(typeof({serviceType})))");
            sb.AppendLine("        {");
            sb.AppendLine(
                "            container.Register(global::PicoDI.Abs.SvcDescriptor.Create("
            );
            sb.AppendLine($"                typeof({serviceType}),");
            sb.AppendLine($"                {EmitFactory(h)},");
            sb.AppendLine("                global::PicoDI.Abs.SvcLifetime.Transient));");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        context.AddSource($"MediatorHandlerRegistrations.{safeAssemblyName}.g.cs", sb.ToString());
    }

    private static string EmitFactory(HandlerInfo h)
    {
        if (h.ConstructorParameterTypes.IsEmpty)
            return $"static _ => new {h.ImplementationType}()";

        var args = string.Join(
            ", ",
            h.ConstructorParameterTypes.Select(p => $"({p})scope.GetService(typeof({p}))")
        );
        return $"static scope => new {h.ImplementationType}({args})";
    }

    private static readonly DiagnosticDescriptor BasePublishNoDerivedRule = new(
        id: "PMGEN001",
        title: "Base-typed publish cannot reach concrete subscribers",
        messageFormat: "Publish of base type '{0}' cannot reach concrete subscribers: "
            + "no concrete event type deriving from '{0}' is visible to PicoMediator.Gen",
        category: "PicoMediator.Gen",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true
    );

    // The pre-fix generator emitted switch arms in type-NAME order, so a concrete (non-abstract)
    // event type that had subscribers of its own produced CS8120 in the generated file. The arms
    // are depth-ordered now, so the build is clean; this note names the pair and the bridge that
    // orders them, where a CS8120 named only a line in a .g.cs the reader cannot edit.
    private static readonly DiagnosticDescriptor ConcreteBaseDerivedOrderRule = new(
        id: "PMGEN002",
        title: "Derived event is ordered before its concrete base in the generated dispatcher",
        messageFormat: "'{0}' derives from '{1}' and both are dispatched from the generated bridge "
            + "for '{2}', so the arm for '{0}' is emitted first to keep every switch case reachable",
        category: "PicoMediator.Gen",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true
    );

    // A type that opted out of the base-typed bridge while a base-typed publish of it is
    // visible here. The publish reaches nobody - silently, because the compiler cannot know the
    // base-typed publish was meant for that type. This is the compile-time diagnostic that
    // replaces the missing runtime one.
    private static readonly DiagnosticDescriptor BridgeOptedOutButPublishedRule = new(
        id: "PMGEN003",
        title: "Base-typed publish of a type that opted out of the generated bridge",
        messageFormat: "'{0}' publishes '{1}' through a base type, but that type is marked "
            + "PicoMediatorHandlerOnly, so no base-typed publish bridge is generated and the "
            + "publish reaches no subscriber. Remove the attribute or publish the concrete type.",
        category: "PicoMediator.Gen",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true
    );

    private sealed class CallSiteInfo
    {
        public Location Location { get; }
        public string ArgTypeFqn { get; }
        public bool IsEventFamily { get; }
        public bool IsConcrete { get; }

        public CallSiteInfo(
            Location location,
            string argTypeFqn,
            bool isEventFamily,
            bool isConcrete
        )
        {
            Location = location;
            ArgTypeFqn = argTypeFqn;
            IsEventFamily = isEventFamily;
            IsConcrete = isConcrete;
        }
    }

    private static CallSiteInfo? AnalyzePublishCallSite(
        GeneratorSyntaxContext ctx,
        CancellationToken ct
    )
    {
        if (ctx.Node is not InvocationExpressionSyntax inv)
            return null;
        if (inv.ArgumentList.Arguments.Count < 1)
            return null;

        var methodSymbol = ctx.SemanticModel.GetSymbolInfo(inv, ct).Symbol as IMethodSymbol;
        if (methodSymbol is null)
            return null;
        if (methodSymbol.Name is not ("Publish" or "PublishParallel"))
            return null;
        // Matches both interface-typed receivers (symbol declaring type is
        // IPublisher itself, whose AllInterfaces is empty) and concrete
        // receivers (Mediator : IMediator : IPublisher).
        var containingType = methodSymbol.ContainingType;
        var isPublisher =
            containingType.ToDisplayString() == "PicoMediator.Abs.IPublisher"
            || containingType.AllInterfaces.Any(i =>
                i.ToDisplayString() == "PicoMediator.Abs.IPublisher"
            );
        if (!isPublisher)
            return null;

        var argType = ctx
            .SemanticModel.GetTypeInfo(inv.ArgumentList.Arguments[0].Expression, ct)
            .Type;

        if (argType is not INamedTypeSymbol named)
            return null; // type parameters and unresolved types are skipped

        var isEventFamily =
            named.ToDisplayString() == "PicoMediator.Abs.INotification"
            || named.AllInterfaces.Any(i =>
                i.ToDisplayString() == "PicoMediator.Abs.INotification"
            );
        if (!isEventFamily)
            return null; // not an event publish (e.g. ICommand) — no diagnostic

        var isConcrete = named.TypeKind == TypeKind.Class && !named.IsAbstract;

        return new CallSiteInfo(
            inv.GetLocation(),
            named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            true,
            isConcrete
        );
    }

    private static void ReportBasePublishDiagnostics(
        SourceProductionContext context,
        ImmutableArray<INamedTypeSymbol?> events,
        ImmutableArray<CallSiteInfo?> callSites
    )
    {
        var baseMap = BuildBaseMap([
            .. events.Where(static e => e is not null).Cast<INamedTypeSymbol>(),
        ]);

        // Types that opted out of the bridge. A base-typed publish through one of their bases
        // now reaches nobody with no runtime signal, so it has to be a compile-time one.
        var optedOut = new List<INamedTypeSymbol>();
        foreach (var e in events)
        {
            if (e is not null && BridgeOptedOut(e))
                optedOut.Add(e);
        }

        foreach (var cs in callSites)
        {
            if (cs is null || cs.IsConcrete)
                continue;

            if (optedOut.Count > 0)
            {
                foreach (var t in optedOut)
                {
                    var reachable = GetEventBases(t)
                        .Any(b =>
                            b.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                            == cs.ArgTypeFqn
                        );
                    if (!reachable)
                        continue;

                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            BridgeOptedOutButPublishedRule,
                            cs.Location,
                            cs.Location.SourceTree?.FilePath ?? "publish",
                            t.ToDisplayString()
                        )
                    );
                }
            }

            if (baseMap.ContainsKey(cs.ArgTypeFqn))
                continue; // covered by a dispatcher

            context.ReportDiagnostic(
                Diagnostic.Create(BasePublishNoDerivedRule, cs.Location, cs.ArgTypeFqn)
            );
        }
    }

    // Capability opt-out (PicoMediatorHandlerOnlyAttribute, a subclass of
    // PicoMediatorGeneratedAttribute). The parent attribute means ALL capabilities, which is
    // today's behaviour; the subclass removes exactly one - the base-typed publish bridge.
    //
    // This is an explicit opt-OUT and not an inferred one, and that is deliberate: a base-typed
    // publish can come from an assembly this compilation cannot see, so inferring "nobody
    // publishes this through a base" from local call sites would be wrong across assemblies.
    // The cost of not inferring is real - on a 1,425-event application the bridges were
    // 376,688 bytes - so the attribute is the way to say it out loud.
    private const string GeneratedAttrName = "PicoMediator.Abs.PicoMediatorGeneratedAttribute";
    private const string HandlerOnlyAttrName = "PicoMediator.Abs.PicoMediatorHandlerOnlyAttribute";

    private static bool HasAttribute(ISymbol symbol, string metadataName)
    {
        foreach (var a in symbol.GetAttributes())
        {
            if (a.AttributeClass?.ToDisplayString() == metadataName)
                return true;
        }
        return false;
    }

    /// <summary>
    /// True when this event type asked for the handler side only: no base-typed publish bridge.
    /// Checked on the type itself and on the assembly (attribute targets include Assembly).
    /// </summary>
    private static bool BridgeOptedOut(INamedTypeSymbol type) =>
        HasAttribute(type, HandlerOnlyAttrName)
        || HasAttribute(type.ContainingAssembly, HandlerOnlyAttrName);

    private static INamedTypeSymbol? GetEventInfos(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.Node is not (ClassDeclarationSyntax or RecordDeclarationSyntax))
            return null;

        var typeSymbol = ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) as INamedTypeSymbol;
        if (typeSymbol is null || typeSymbol.IsAbstract || typeSymbol.IsGenericType)
            return null;
        // Class OR struct (record struct) events are both supported — the
        // dispatcher's switch matches boxed struct instances on the interface
        // parameter, and Forward<TEvent> handles struct TEvent.
        if (typeSymbol.TypeKind is not (TypeKind.Class or TypeKind.Struct))
            return null;
        if (
            !typeSymbol.AllInterfaces.Any(i =>
                i.ToDisplayString() == "PicoMediator.Abs.INotification"
            )
        )
            return null;

        return typeSymbol;
    }

    /// <summary>
    /// base type FQN -> concrete derived event cases (in-compilation).
    /// Only non-concrete bases (interfaces + abstract classes) qualify —
    /// concrete intermediate bases keep direct-key semantics (recursion invariant).
    /// Each case carries its inheritance depth: the emitted switch arms are ordered by it
    /// (see <see cref="OrderCases"/>). A concrete base event is also the only shape that puts
    /// two related types into one dispatcher, which is why the depth has to travel this far.
    /// </summary>
    private static Dictionary<string, List<EventCase>> BuildBaseMap(
        ImmutableArray<INamedTypeSymbol> events
    )
    {
        var map = new Dictionary<string, List<EventCase>>(StringComparer.Ordinal);
        var depths = new Dictionary<INamedTypeSymbol, int>(SymbolEqualityComparer.Default);
        foreach (var e in events)
        {
            // Opted out of the bridge (PicoMediatorHandlerOnlyAttribute): this type gets no
            // base-typed publish bridge. See BridgeOptedOut for why this is explicit.
            if (BridgeOptedOut(e))
                continue;

            var eCase = new EventCase(
                e,
                e.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                InheritanceDepth(e, depths)
            );
            foreach (var b in GetEventBases(e))
            {
                var bFqn = b.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (!map.TryGetValue(bFqn, out var list))
                    map[bFqn] = list = [];
                if (!list.Exists(c => string.Equals(c.Fqn, eCase.Fqn, StringComparison.Ordinal)))
                    list.Add(eCase);
            }
        }
        return map;
    }

    /// <summary>
    /// One emitted switch arm: the concrete event type, its fully-qualified name, and the
    /// inheritance depth the arm order is derived from.
    /// </summary>
    private readonly struct EventCase(INamedTypeSymbol symbol, string fqn, int depth)
    {
        public INamedTypeSymbol Symbol { get; } = symbol;

        public string Fqn { get; } = fqn;

        public int Depth { get; } = depth;
    }

    // Longest chain of base types / interfaces above a type (a leaf type is 1, its
    // parent 2, and so on). Two properties are load-bearing:
    //
    //   1. Strict monotonicity: when X is a proper ancestor of Y - base class or
    //      interface, direct or transitive - then depth(Y) > depth(X), because Y's
    //      longest chain can always be extended by the Y -> X path. That is what makes
    //      "depth descending" emit every derived type before its base, which is the
    //      whole point (see OrderCases).
    //   2. Purity: the value is a function of the type graph alone, never of the order
    //      types were discovered in, so the emitted text cannot drift between
    //      incremental runs.
    //
    // Nothing reads the absolute value - only the comparison - so the origin is free.
    private static int InheritanceDepth(
        INamedTypeSymbol type,
        Dictionary<INamedTypeSymbol, int> cache
    )
    {
        if (cache.TryGetValue(type, out var cached))
            return cached;

        // Cycle guard: an interface cycle does not compile, but this generator runs on
        // compilations that still carry the user's errors, and unbounded recursion here
        // would take the compiler thread down instead of letting it report that cycle.
        cache[type] = 1;

        var longestBase = 0;
        if (type.BaseType is { } baseType && baseType.SpecialType != SpecialType.System_Object)
            longestBase = InheritanceDepth(baseType, cache);
        foreach (var iface in type.Interfaces)
            longestBase = Math.Max(longestBase, InheritanceDepth(iface, cache));

        var depth = longestBase + 1;
        cache[type] = depth;
        return depth;
    }

    // Most-derived-first arm order. This is a correctness constraint, not cosmetics: a
    // type pattern subsumes every pattern under it, so an arm for a base type emitted
    // before its derived type makes the derived arm unreachable and the compiler refuses
    // the generated file with CS8120 ("The switch case is unreachable"). Ordering the arms
    // by type NAME hit exactly that the moment a concrete (non-abstract) event type carried
    // subscribers of its own: `A.OrderEvent` Ordinal-sorts before `A.OrderPaid`, so the
    // OrderPaid arm was dead and the whole assembly failed to build pointing at a .g.cs.
    // Depth descending puts the derived arm first, so every arm stays reachable. Arms of
    // equal depth are unrelated types, and their order is fixed by Ordinal FQN, so the
    // emitted text does not depend on dictionary or discovery order.
    private static IEnumerable<EventCase> OrderCases(List<EventCase> cases) =>
        cases
            .OrderByDescending(static c => c.Depth)
            .ThenBy(static c => c.Fqn, StringComparer.Ordinal);

    private static IEnumerable<INamedTypeSymbol> GetEventBases(INamedTypeSymbol e)
    {
        // interfaces in the chain (including IEvent itself)
        foreach (var i in e.AllInterfaces)
        {
            if (i.ToDisplayString() == "PicoMediator.Abs.INotification")
            {
                yield return i;
                continue;
            }
            if (i.AllInterfaces.Any(x => x.ToDisplayString() == "PicoMediator.Abs.INotification"))
                yield return i;
        }

        // abstract base classes in the chain
        for (
            var b = e.BaseType;
            b is not null && b.SpecialType != SpecialType.System_Object;
            b = b.BaseType
        )
        {
            if (
                b.IsAbstract
                && b.AllInterfaces.Any(x => x.ToDisplayString() == "PicoMediator.Abs.INotification")
            )
                yield return b;
        }
    }

    private static void GenerateEventDispatchers(
        SourceProductionContext context,
        Compilation compilation,
        ImmutableArray<INamedTypeSymbol?> events
    )
    {
        var concrete = new List<INamedTypeSymbol>();
        foreach (var e in events)
            if (e is not null)
                concrete.Add(e);

        var baseMap = BuildBaseMap([.. concrete]);
        if (baseMap.Count is 0)
            return;

        var assemblyName = compilation.AssemblyName ?? "Unknown";
        var safeAssemblyName = SanitizeIdentifier(assemblyName);
        var className = $"MediatorEventDispatchers_{safeAssemblyName}";
        var configuratorId = $"pico-mediator::1::{assemblyName}::{className}";

        var sb = new StringBuilder(8192);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// Base-type publish bridges. Invariant: registered ONLY under");
        sb.AppendLine("// non-concrete base keys; switch cases target derived concrete types");
        sb.AppendLine("// only — forwarding keys and registration keys are disjoint, so");
        sb.AppendLine("// there is no double delivery and no self-forwarding recursion.");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine();
        sb.AppendLine("namespace PicoMediator.Generated;");
        sb.AppendLine();

        foreach (var pair in baseMap.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            EmitDispatcherClass(sb, pair.Key, pair.Value, safeAssemblyName);
            ReportAncestorCasePairs(context, pair.Key, pair.Value);
            sb.AppendLine();
        }

        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine("    [ModuleInitializer]");
        sb.AppendLine("    internal static void AutoRegister()");
        sb.AppendLine("    {");
        sb.AppendLine("        global::PicoMediator.MediatorAutoSubscriptionRegistry.Register(");
        sb.AppendLine(
            $"            \"{EscapeStringLiteral(configuratorId)}\", static container => ConfigureGeneratedHandlers(container));"
        );
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine(
            "    internal static void ConfigureGeneratedHandlers(global::PicoDI.Abs.ISvcContainer container)"
        );
        sb.AppendLine("    {");

        foreach (var baseFqn in baseMap.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            var dispatcherName = DispatcherClassName(baseFqn, safeAssemblyName);
            // Infrastructure registration — intentionally no IsRegistered dedup:
            // bridges coexist with manual base-key registrations (disjoint keys).
            sb.AppendLine("        container.Register(global::PicoDI.Abs.SvcDescriptor.Create(");
            sb.AppendLine($"            typeof(global::PicoMediator.Abs.ISubscriber<{baseFqn}>),");
            sb.AppendLine($"            static scope => new {dispatcherName}(scope),");
            // Scoped, not Transient: a bridge's only state is the scope it was resolved from, so a
            // fresh instance per publish is a throwaway object on every base-typed publish. With N
            // bridges registered under one key that was measured at 1024 B/op of a 1448 B/op
            // publish (32 registrations); scoped costs nothing per publish after the first.
            sb.AppendLine("            global::PicoDI.Abs.SvcLifetime.Scoped));");
            sb.AppendLine();
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        context.AddSource($"MediatorEventDispatchers.{safeAssemblyName}.g.cs", sb.ToString());
    }

    // The assembly suffix is not decoration. Without it the class name derives from the event type
    // alone, so an assembly and a second assembly that sees its internals through
    // [InternalsVisibleTo] each declare the same internal type and the consumer gets CS0436 - a
    // warning that names a generated file, so it reads as "something is wrong with my code".
    // PicoSerDe hit the same defect and fixed it the same way (its helpers carry an assembly suffix).
    private static string DispatcherClassName(string baseFqn, string safeAssemblyName) =>
        "EventDispatcher_" + SanitizeIdentifier(baseFqn) + "_" + safeAssemblyName;

    private static void EmitDispatcherClass(
        StringBuilder sb,
        string baseFqn,
        List<EventCase> derived,
        string safeAssemblyName
    )
    {
        var name = DispatcherClassName(baseFqn, safeAssemblyName);
        sb.AppendLine(
            $"internal sealed class {name} : global::PicoMediator.Abs.ISubscriber<{baseFqn}>"
        );
        sb.AppendLine("{");
        sb.AppendLine("    private readonly global::PicoDI.Abs.ISvcScope _scope;");
        sb.AppendLine();
        sb.AppendLine($"    public {name}(global::PicoDI.Abs.ISvcScope scope) => _scope = scope;");
        sb.AppendLine();
        // NOT async. Handle only returns the ValueTask Forward gives back, so an async state
        // machine here costs one EEType plus a MoveNext per dispatcher class and buys nothing.
        // Measured on the PicoAgent daemon AOT map (1,425 events): 134,578 B of the 376,688 B
        // dispatcher footprint lives in Handle state machines, up to 33,154 B for one dispatcher.
        sb.AppendLine("    public global::System.Threading.Tasks.ValueTask Handle(");
        sb.AppendLine($"        {baseFqn} e,");
        sb.AppendLine("        global::System.Threading.CancellationToken ct)");
        sb.AppendLine("    {");
        sb.AppendLine("        switch (e)");
        sb.AppendLine("        {");

        foreach (var d in OrderCases(derived))
        {
            sb.AppendLine($"            case {d.Fqn} typed:");
            sb.AppendLine("            {");
            sb.AppendLine(
                $"                if (!_scope.TryGetServices(typeof(global::PicoMediator.Abs.ISubscriber<{d.Fqn}>), out var raws))"
            );
            sb.AppendLine("                    return default;");
            sb.AppendLine("                return Forward(raws!, typed, ct);");
            sb.AppendLine("            }");
        }

        sb.AppendLine("        }");
        sb.AppendLine("        return default;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine(
            "    private static async global::System.Threading.Tasks.ValueTask Forward<TEvent>("
        );
        sb.AppendLine("        global::System.Collections.Generic.IReadOnlyList<object> raws,");
        sb.AppendLine("        TEvent e,");
        sb.AppendLine("        global::System.Threading.CancellationToken ct)");
        sb.AppendLine("        where TEvent : global::PicoMediator.Abs.INotification");
        sb.AppendLine("    {");
        sb.AppendLine(
            "        global::System.Collections.Generic.List<global::System.Exception>? exceptions = null;"
        );
        sb.AppendLine("        for (var i = 0; i < raws.Count; i++)");
        sb.AppendLine("        {");
        sb.AppendLine(
            "            var sub = (global::PicoMediator.Abs.ISubscriber<TEvent>)raws[i];"
        );
        sb.AppendLine("            try { await sub.Handle(e, ct); }");
        sb.AppendLine(
            "            catch (global::System.Exception ex) { (exceptions ??= []).Add(ex); }"
        );
        sb.AppendLine("        }");
        sb.AppendLine("        if (exceptions is { Count: > 0 })");
        sb.AppendLine("            throw new global::System.AggregateException(exceptions);");
        sb.AppendLine("    }");
        sb.AppendLine("}");
    }

    // Reports, per dispatcher, every case pair where one case type derives from the other -
    // i.e. every place where the arm order carries correctness. Iterating OrderCases makes the
    // diagnostic order independent of discovery order too.
    private static void ReportAncestorCasePairs(
        SourceProductionContext context,
        string baseFqn,
        List<EventCase> cases
    )
    {
        var ordered = OrderCases(cases).ToList();
        foreach (var derived in ordered)
        {
            foreach (var ancestor in ordered)
            {
                // An ancestor always has the strictly smaller depth, so this skips both the
                // self-pair and every pair the order already separates.
                if (derived.Depth <= ancestor.Depth)
                    continue;
                if (!DerivesFrom(derived.Symbol, ancestor.Symbol))
                    continue;

                context.ReportDiagnostic(
                    Diagnostic.Create(
                        ConcreteBaseDerivedOrderRule,
                        derived.Symbol.Locations.FirstOrDefault(),
                        derived.Fqn,
                        ancestor.Fqn,
                        baseFqn
                    )
                );
            }
        }
    }

    private static bool DerivesFrom(INamedTypeSymbol derived, INamedTypeSymbol ancestor)
    {
        for (var b = derived.BaseType; b is not null; b = b.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(b, ancestor))
                return true;
        }
        foreach (var iface in derived.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(iface, ancestor))
                return true;
        }
        return false;
    }

    private static string SanitizeIdentifier(string value) =>
        new(
            value
                .Select(c => c == '.' ? '_' : c)
                .Where(static c => char.IsLetterOrDigit(c) || c == '_')
                .ToArray()
        );

    private static string EscapeStringLiteral(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static void GenerateDispatch(
        SourceProductionContext context,
        Compilation compilation,
        ImmutableArray<HandlerInfo> handlers
    )
    {
        var commands = new List<HandlerInfo>();
        foreach (var h in handlers)
        {
            if (h.Kind == HandlerKind.Command)
                commands.Add(h);
        }

        // Subscribers only: no switch file in this task — the registrations
        // file (Task 3) carries them. Emit the switch only when commands exist.
        if (commands.Count is 0)
            return;

        var sb = new StringBuilder(4096);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine($"// Found {commands.Count} command handler(s)");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine();
        sb.AppendLine("namespace PicoMediator.Generated;");
        sb.AppendLine();

        sb.AppendLine("internal static class MediatorSwitchDispatch");
        sb.AppendLine("{");
        sb.AppendLine("    internal static object? Dispatch(");
        sb.AppendLine("        global::System.Type requestType,");
        sb.AppendLine("        global::PicoDI.Abs.ISvcScope scope,");
        sb.AppendLine("        object request,");
        sb.AppendLine("        global::System.Threading.CancellationToken ct)");
        sb.AppendLine("    {");
        sb.AppendLine("        switch (request)");
        sb.AppendLine("        {");

        foreach (var h in commands)
        {
            AppendTypedCommandCase(sb, h);
        }

        sb.AppendLine("        }");
        sb.AppendLine("        return null;");
        sb.AppendLine("    }");

        // Typed dispatch slots. Only emitted when the referenced runtime exposes the API, so a
        // consumer that upgraded PicoMediator.Abs (which embeds this generator) but not the
        // PicoMediator runtime keeps compiling and keeps working through the legacy path.
        var typedDispatch = HasTypedDispatchSupport(compilation);
        if (typedDispatch)
        {
            for (var i = 0; i < commands.Count; i++)
                AppendTypedDispatchMethod(sb, commands[i], i);
        }

        sb.AppendLine("}");
        sb.AppendLine();

        // ModuleInitializer wires it into GeneratedDispatch via RegisterSwitch
        sb.AppendLine("internal static class MediatorSwitchInitializer");
        sb.AppendLine("{");
        sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("    internal static void Init()");
        sb.AppendLine("    {");
        sb.AppendLine(
            "        global::PicoMediator.GeneratedDispatch.RegisterSwitch(MediatorSwitchDispatch.Dispatch);"
        );

        if (typedDispatch)
        {
            for (var i = 0; i < commands.Count; i++)
            {
                var h = commands[i];
                sb.AppendLine(
                    $"        global::PicoMediator.GeneratedDispatch.RegisterTypedSwitch<{h.RequestType}, {h.ResponseType}>(MediatorSwitchDispatch.TypedDispatch{i});"
                );
            }
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        context.AddSource("MediatorSwitch.g.cs", sb.ToString());
    }

    /// <summary>
    /// True when the runtime being compiled against declares the typed dispatch slot. Decided at
    /// generation time, so the emitted code never names an API the referenced runtime lacks.
    /// </summary>
    private static bool HasTypedDispatchSupport(Compilation compilation)
    {
        var dispatch = compilation.GetTypeByMetadataName("PicoMediator.GeneratedDispatch");
        if (dispatch is null)
            return false;

        foreach (var member in dispatch.GetMembers("RegisterTypedSwitch"))
        {
            if (member is IMethodSymbol { IsGenericMethod: true, TypeParameters.Length: 2 })
                return true;
        }

        return false;
    }

    /// <summary>
    /// Emits the typed counterpart of one command case: same handler resolution, same casting, but
    /// a ValueTask&lt;TResponse&gt;? return instead of object?, so neither the request (when it is a
    /// struct) nor the ValueTask is boxed. Returns null to mean "fall through to the legacy path".
    /// </summary>
    private static void AppendTypedDispatchMethod(StringBuilder sb, HandlerInfo h, int index)
    {
        var handlerType =
            $"global::PicoMediator.Abs.ICommandHandler<{h.RequestType}, {h.ResponseType}>";

        sb.AppendLine();
        sb.AppendLine(
            $"    internal static global::System.Threading.Tasks.ValueTask<{h.ResponseType}>? TypedDispatch{index}("
        );
        sb.AppendLine("        global::PicoDI.Abs.ISvcScope scope,");
        sb.AppendLine($"        {h.RequestType} request,");
        sb.AppendLine("        global::System.Threading.CancellationToken ct)");
        sb.AppendLine("    {");
        sb.AppendLine($"        var handler = ({handlerType})");
        sb.AppendLine($"            scope.GetService(typeof({handlerType}));");
        sb.AppendLine("        if (handler is null)");
        sb.AppendLine("            return null; // fall through to the legacy path");
        sb.AppendLine("        return handler.Handle(request, ct);");
        sb.AppendLine("    }");
    }

    private static void AppendTypedCommandCase(StringBuilder sb, HandlerInfo h)
    {
        var handlerType =
            $"global::PicoMediator.Abs.ICommandHandler<{h.RequestType}, {h.ResponseType}>";
        sb.AppendLine($"            case {h.RequestType} typed:");
        sb.AppendLine("            {");
        sb.AppendLine($"                var handler = ({handlerType})");
        sb.AppendLine($"                    scope.GetService(typeof({handlerType}));");
        sb.AppendLine("                if (handler is null)");
        sb.AppendLine("                    return null; // fall through to runtime dispatch");
        sb.AppendLine("                var vt = handler.Handle(typed, ct);");
        sb.AppendLine("                return vt; // boxed as object");
        sb.AppendLine("            }");
    }

    private sealed class HandlerInfo
    {
        public HandlerKind Kind { get; }
        public string RequestType { get; }
        public string? ResponseType { get; }
        public string ImplementationType { get; }
        public ImmutableArray<string> ConstructorParameterTypes { get; }

        public HandlerInfo(
            HandlerKind kind,
            string requestType,
            string? responseType,
            string implementationType,
            ImmutableArray<string> constructorParameterTypes
        )
        {
            Kind = kind;
            RequestType = requestType;
            ResponseType = responseType;
            ImplementationType = implementationType;
            ConstructorParameterTypes = constructorParameterTypes;
        }
    }
}
