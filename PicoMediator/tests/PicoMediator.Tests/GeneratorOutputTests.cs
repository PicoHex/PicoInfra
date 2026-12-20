using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using PicoMediator.Gen;

namespace PicoMediator.Tests;

// Verifies the REAL generator output — not mirrored strings. Guards the
// configurator-ordering invariant (bridge defect #2, 2026-08-04): the emitted
// handlers configurator id must Ordinal-sort BEFORE the emitted bridges
// configurator id for ANY assembly name. If the generator templates change,
// this test fails because it asserts on the generated sources themselves.
//
// Coverage map (bridge defect #2 regression suite):
//   - ordering invariant on REAL generator output  → this test
//   - user base-key subscriber + bridge coexist contract
//     → BasePublishTests.Publish_BaseTyped_NoDoubleDelivery
public sealed class GeneratorOutputTests
{
    private const string InputSource = """
        using PicoMediator.Abs;

        public record Paid(int Id) : IEvent;

        public sealed class PaidSubscriber : ISubscriber<Paid>
        {
            public ValueTask Handle(Paid e, CancellationToken ct) => ValueTask.CompletedTask;
        }

        // Base-key (unified) subscriber — must coexist with the bridge.
        public sealed class UnifiedSubscriber : ISubscriber<IEvent>
        {
            public ValueTask Handle(IEvent e, CancellationToken ct) => ValueTask.CompletedTask;
        }

        public record Ping(string M) : ICommand<string>;

        public sealed class PingHandler : ICommandHandler<Ping, string>
        {
            public ValueTask<string> Handle(Ping c, CancellationToken ct) => new("pong");
        }
        """;

    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    private static GeneratorDriver RunGenerator(string assemblyName)
    {
        var inputTree = CSharpSyntaxTree.ParseText(InputSource, ParseOptions);
        var compilation = CSharpCompilation.Create(
            assemblyName: assemblyName,
            syntaxTrees: [inputTree],
            references: GetMetadataReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        var generator = new MediatorGenerator();
        return CSharpGeneratorDriver
            .Create([generator.AsSourceGenerator()], parseOptions: ParseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
    }

    private static string ExtractConfiguratorId(string generatedSource, string marker)
    {
        // Marker: the quoted configurator id in the ModuleInitializer:
        //   MediatorAutoSubscriptionRegistry.Register("pico-mediator::...", ...)
        var idx = generatedSource.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
            throw new InvalidOperationException(
                $"Configurator marker '{marker}' not found in generated source."
            );
        var start = generatedSource.IndexOf('"', idx) + 1;
        var end = generatedSource.IndexOf('"', start);
        return generatedSource[start..end];
    }

    private static string? FindGeneratedSource(GeneratorDriver driver, string fileNamePart)
    {
        var runResult = driver.GetRunResult();
        foreach (var result in runResult.Results)
        {
            foreach (var source in result.GeneratedSources)
            {
                if (source.HintName.Contains(fileNamePart, StringComparison.Ordinal))
                    return source.SourceText.ToString();
            }
        }
        return null;
    }

    // The bridge Handle must not be async. It only returns what Forward gives back, so an async
    // state machine there is dead weight: on the PicoAgent daemon AOT map (1,425 events) the
    // Handle state machines were 134,578 B of the 376,688 B dispatcher footprint.
    [Test]
    public async Task BridgeHandle_IsNotAsync()
    {
        var bridges = FindGeneratedSource(
            RunGenerator("PicoMediator.Tests"),
            "MediatorEventDispatchers"
        );
        await Assert.That(bridges).IsNotNull();

        await Assert
            .That(bridges!)
            .Contains("public global::System.Threading.Tasks.ValueTask Handle(");
        await Assert
            .That(bridges!)
            .DoesNotContain("public async global::System.Threading.Tasks.ValueTask Handle(");
    }

    // ── Capability opt-out (PicoMediatorHandlerOnlyAttribute) ──
    //
    // The parent attribute PicoMediatorGeneratedAttribute means ALL capabilities (today's
    // behaviour); the subclass PicoMediatorHandlerOnlyAttribute removes exactly one - the
    // base-typed publish bridge. Paired assertions, because either alone is satisfiable by a
    // wrong implementation: the opt-out must actually remove the bridge, and the default must
    // still produce it.

    [Test]
    public async Task HandlerOnlyAttribute_RemovesTheBaseTypedBridge()
    {
        var (driver, _) = RunGeneratorOn(
            """
            using PicoMediator.Abs;
            namespace N;
            public interface IDomain : IEvent { }
            [PicoMediatorHandlerOnly]
            public sealed record OptOut(int V) : IDomain;
            """
        );

        var bridges = FindGeneratedSource(driver, "MediatorEventDispatchers");
        // No base-typed publish bridge at all: the only event type opted out.
        await Assert
            .That(bridges ?? string.Empty)
            .DoesNotContain("EventDispatcher_globalN_IDomain")
            .Because("PicoMediatorHandlerOnly opts out of the base-typed publish bridge");
    }

    [Test]
    public async Task NoAttribute_StillProducesTheBaseTypedBridge()
    {
        var (driver, _) = RunGeneratorOn(
            """
            using PicoMediator.Abs;
            namespace N;
            public interface IDomain : IEvent { }
            public sealed record Default(int V) : IDomain;
            """
        );

        var bridges = FindGeneratedSource(driver, "MediatorEventDispatchers");
        await Assert
            .That(bridges)
            .IsNotNull()
            .Because("not marking anything is the full-capability default");
        await Assert.That(bridges!).Contains("EventDispatcher_globalN_IDomain");
    }

    [Test]
    public async Task ParentAttribute_MeansAllCapabilities()
    {
        // The parent attribute must NOT remove the bridge - only its subclass does.
        var (driver, _) = RunGeneratorOn(
            """
            using PicoMediator.Abs;
            namespace N;
            public interface IDomain : IEvent { }
            [PicoMediatorGenerated]
            public sealed record AllCaps(int V) : IDomain;
            """
        );

        var bridges = FindGeneratedSource(driver, "MediatorEventDispatchers");
        await Assert.That(bridges).IsNotNull();
        await Assert.That(bridges!).Contains("EventDispatcher_globalN_IDomain");
    }

    [Test]
    public async Task OptOutPlusBaseTypedPublish_ReportsPMGEN003()
    {
        // The opt-out removes the bridge, and a base-typed publish of an opted-out type
        // reaches nobody with no runtime signal - so it has to be a compile-time one.
        var (driver, _) = RunGeneratorOn(
            """
            using PicoMediator.Abs;
            namespace N;
            public interface IDomain : IEvent { }
            [PicoMediatorHandlerOnly]
            public sealed record OptOut(int V) : IDomain;
            public static class Caller
            {
                public static void Go(IPublisher p)
                {
                    IDomain e = new OptOut(1);
                    p.Publish(e);
                }
            }
            """
        );

        var reported = driver
            .GetRunResult()
            .Diagnostics.Where(static x => x.Id == "PMGEN003")
            .ToArray();
        await Assert
            .That(reported.Length)
            .IsGreaterThan(0)
            .Because("a base-typed publish of an opted-out type must be reported");
    }

    [Test]
    public async Task HandlerOnlyAtAssemblyLevel_RemovesEveryBridge()
    {
        // The attribute declares AttributeTargets.Assembly, so the generator has to read it
        // off the assembly symbol and not only off type declarations - an assembly-level
        // declaration that the pipeline cannot see is a rule that silently does nothing.
        var (driver, _) = RunGeneratorOn(
            """
            using PicoMediator.Abs;
            [assembly: PicoMediatorHandlerOnly]
            namespace N;
            public interface IDomain : IEvent { }
            public sealed record A(int V) : IDomain;
            public sealed record B(int V) : IDomain;
            """
        );

        var bridges = FindGeneratedSource(driver, "MediatorEventDispatchers");
        await Assert
            .That(bridges ?? string.Empty)
            .DoesNotContain("EventDispatcher_globalN_IDomain")
            .Because("an assembly-level PicoMediatorHandlerOnly must reach the generator too");
    }

    [Test]
    public async Task EmittedConfiguratorIds_HandlersAlwaysSortBeforeBridges()
    {
        // Battery of assembly names: lowercase (the old defect trigger),
        // uppercase, digit, underscore.
        foreach (var asm in new[] { "myapp", "PicoMediator.Tests", "Zapp", "123app", "_app" })
        {
            var driver = RunGenerator(asm);

            var handlersSource = FindGeneratedSource(driver, "MediatorHandlerRegistrations");
            var bridgesSource = FindGeneratedSource(driver, "MediatorEventDispatchers");
            await Assert.That(handlersSource).IsNotNull();
            await Assert.That(bridgesSource).IsNotNull();

            var handlersId = ExtractConfiguratorId(
                handlersSource!,
                "MediatorAutoSubscriptionRegistry.Register("
            );
            var bridgesId = ExtractConfiguratorId(
                bridgesSource!,
                "MediatorAutoSubscriptionRegistry.Register("
            );

            // Both ids must carry the sortable segment, and handlers must
            // sort before bridges regardless of the assembly name.
            await Assert.That(handlersId).Contains("pico-mediator::0::");
            await Assert.That(bridgesId).Contains("pico-mediator::1::");
            await Assert.That(string.CompareOrdinal(handlersId, bridgesId)).IsLessThan(0);
        }
    }

    [Test]
    public async Task EmittedDispatcherTypeNames_ContainTheAssemblyName()
    {
        // CS0436 regression. The dispatcher class names used to derive from the event type
        // alone, so a library and a test project that sees the library's internals through
        // [InternalsVisibleTo] each declared an internal type with the SAME name - and the
        // consumer got CS0436 per type, pointing at a generated .g.cs, which reads as
        // "something is wrong with my code" rather than "two copies of a generated helper".
        // Reproduced in a two-project fixture before this was fixed; the names carry the
        // assembly now, so the two copies cannot collide.
        foreach (var asm in new[] { "MyLib", "MyLib.Tests", "123app", "_app" })
        {
            var driver = RunGenerator(asm);
            var bridgesSource = FindGeneratedSource(driver, "MediatorEventDispatchers");
            await Assert.That(bridgesSource).IsNotNull();

            var sanitized = new string([
                .. asm.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_'),
            ]);
            foreach (var classDecl in bridgesSource!.Split("internal sealed class ").Skip(1))
            {
                var name = classDecl[..classDecl.IndexOfAny([' ', (char)10, (char)13])];
                await Assert
                    .That(name.StartsWith("EventDispatcher_", StringComparison.Ordinal))
                    .IsTrue();
                await Assert
                    .That(name.EndsWith($"_{sanitized}", StringComparison.Ordinal))
                    .IsTrue()
                    .Because($"dispatcher '{name}' must carry the assembly suffix '{sanitized}'");
            }
        }
    }

    // ---- CS8120 regression: emitted switch-arm order -----------------------------------
    //
    // A CONCRETE (non-abstract, non-sealed) base event that carries subscribers of its own is
    // the only shape that can put two related types in one generated switch: a sealed base
    // cannot be derived from (CS0509) and an abstract base is never an arm (GetEventInfos skips
    // abstract types), so neither orders a base/derived pair. The generator used to emit arms in
    // type-NAME order, `A.OrderEvent` sorted before `A.OrderPaid`, and because a type pattern
    // subsumes every pattern beneath it the derived arm became unreachable: four CS8120 errors
    // pointing at lines in a .g.cs the reader cannot edit. Reproduced in a two-file fixture
    // (concrete record base + derived record + a subscriber of each) before this was fixed.
    private const string ConcreteBaseHierarchySource = """
        using System.Threading;
        using System.Threading.Tasks;
        using PicoMediator.Abs;

        namespace A;

        public interface IDomainEvent : IEvent { }

        // Concrete base event - NOT sealed (then CS0509), NOT abstract (then no arm).
        public record OrderEvent : IDomainEvent;

        public sealed record OrderPaid : OrderEvent;

        public sealed class OrderEventSubscriber : ISubscriber<OrderEvent>
        {
            public ValueTask Handle(OrderEvent e, CancellationToken ct) => ValueTask.CompletedTask;
        }

        public sealed class DomainEventSubscriber : ISubscriber<IDomainEvent>
        {
            public ValueTask Handle(IDomainEvent e, CancellationToken ct) => ValueTask.CompletedTask;
        }
        """;

    // Same event graph, declarations reordered. The emitted dispatchers must not care: the arm
    // order comes from inheritance depth, never from the order the syntax provider yielded.
    private const string ConcreteBaseHierarchySourceReordered = """
        using System.Threading;
        using System.Threading.Tasks;
        using PicoMediator.Abs;

        namespace A;

        public interface IDomainEvent : IEvent { }

        public sealed class DomainEventSubscriber : ISubscriber<IDomainEvent>
        {
            public ValueTask Handle(IDomainEvent e, CancellationToken ct) => ValueTask.CompletedTask;
        }

        public sealed record OrderPaid : OrderEvent;

        public sealed class OrderEventSubscriber : ISubscriber<OrderEvent>
        {
            public ValueTask Handle(OrderEvent e, CancellationToken ct) => ValueTask.CompletedTask;
        }

        public record OrderEvent : IDomainEvent;
        """;

    /// <summary>
    /// Runs the real generator on <paramref name="source"/> and returns the driver (generated
    /// text + generator diagnostics) together with the resulting compilation (compiler
    /// diagnostics on the generated code).
    /// </summary>
    // ── Notification taxonomy (INotification root) ──
    //
    // Discovery used to key on IEvent alone. Widening the constraints to INotification without
    // widening this predicate is a SILENT failure: a type that implements only INotification gets
    // no bridge, no registration and no diagnostic - a publish that reaches nobody, with a clean
    // build. These two tests are the guard, and they are deliberately paired: the first would pass
    // if discovery keyed on INotification, the second would pass if it still keyed on IEvent. Only
    // together do they pin "INotification is the key and IEvent is still covered by it".

    [Test]
    public async Task NotificationOnlyType_IsDiscoveredAndBridged()
    {
        var (driver, _) = RunGeneratorOn(
            """
            using PicoMediator.Abs;
            namespace N;
            public interface IEnvelope : INotification { }
            public sealed record EnvelopeA(int V) : IEnvelope;
            public sealed class EnvSub : ISubscriber<IEnvelope>
            {
                public System.Threading.Tasks.ValueTask Handle(
                    IEnvelope e, System.Threading.CancellationToken ct) => default;
            }
            """
        );

        var bridges = FindGeneratedSource(driver, "MediatorEventDispatchers");
        await Assert.That(bridges).IsNotNull();
        await Assert
            .That(bridges!)
            .Contains("EventDispatcher_globalN_IEnvelope")
            .Because("a type reachable only through INotification must still be dispatched");
    }

    [Test]
    public async Task EventType_IsStillDiscoveredAndBridged()
    {
        var (driver, _) = RunGeneratorOn(
            """
            using PicoMediator.Abs;
            namespace N;
            public sealed record OrderPlaced(int V) : IEvent;
            public sealed class OrderSub : ISubscriber<OrderPlaced>
            {
                public System.Threading.Tasks.ValueTask Handle(
                    OrderPlaced e, System.Threading.CancellationToken ct) => default;
            }
            """
        );

        var bridges = FindGeneratedSource(driver, "MediatorEventDispatchers");
        await Assert.That(bridges).IsNotNull();
        // IEvent : INotification, so both keys carry a bridge; asserting both is what proves the
        // widening did not replace the old path with the new one.
        await Assert.That(bridges!).Contains("EventDispatcher_globalPicoMediator_Abs_IEvent");
        await Assert
            .That(bridges!)
            .Contains("EventDispatcher_globalPicoMediator_Abs_INotification");
    }

    private static (GeneratorDriver Driver, Compilation Output) RunGeneratorOn(string source)
    {
        var inputTree = CSharpSyntaxTree.ParseText(source, ParseOptions);
        var compilation = CSharpCompilation.Create(
            assemblyName: "Cs8120Fixture",
            syntaxTrees: [inputTree],
            references: GetMetadataReferencesWithMediatorRuntime(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        var driver = CSharpGeneratorDriver
            .Create([new MediatorGenerator().AsSourceGenerator()], parseOptions: ParseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return (driver, output);
    }

    /// <summary>
    /// Splits the bridges file into per-dispatcher arm lists, in emission order:
    /// (dispatcher class name, ["global::A.OrderPaid", "global::A.OrderEvent"]).
    /// </summary>
    private static List<(string Dispatcher, List<string> Arms)> ExtractDispatcherArms(
        string generatedSource
    )
    {
        const string casePrefix = "            case ";
        const string caseSuffix = " typed:";
        var dispatchers = new List<(string, List<string>)>();

        foreach (var chunk in generatedSource.Split("internal sealed class ").Skip(1))
        {
            var name = chunk[..chunk.IndexOfAny([' ', (char)10, (char)13])];
            var arms = new List<string>();
            var cursor = 0;
            while (true)
            {
                var caseIdx = chunk.IndexOf(casePrefix, cursor, StringComparison.Ordinal);
                if (caseIdx < 0)
                    break;
                var start = caseIdx + casePrefix.Length;
                var end = chunk.IndexOf(caseSuffix, start, StringComparison.Ordinal);
                if (end < 0)
                    break;
                arms.Add(chunk[start..end]);
                cursor = end;
            }
            dispatchers.Add((name, arms));
        }

        return dispatchers;
    }

    [Test]
    public async Task EmittedDispatcherArms_OrderDerivedBeforeConcreteBase()
    {
        // The assertion the fix is judged by, made on the generated TEXT: for the concrete
        // base/derived pair, the derived arm must sit before the base arm.
        var (driver, _) = RunGeneratorOn(ConcreteBaseHierarchySource);
        var bridges = FindGeneratedSource(driver, "MediatorEventDispatchers");
        await Assert.That(bridges).IsNotNull();

        var dispatchers = ExtractDispatcherArms(bridges!);

        // OrderPaid : OrderEvent : IDomainEvent : IEvent : INotification - every interface in the
        // chain with concrete implementors gets its own bridge, so THREE base keys reach both
        // concrete types and the pair has to be ordered three times, not once.
        await Assert.That(dispatchers.Count).IsEqualTo(3);

        foreach (var (name, arms) in dispatchers)
        {
            await Assert.That(arms.Count).IsEqualTo(2).Because($"arms of {name}");

            var derivedArm = arms.IndexOf("global::A.OrderPaid");
            var baseArm = arms.IndexOf("global::A.OrderEvent");
            await Assert.That(derivedArm).IsEqualTo(0).Because($"arms of {name}");
            await Assert.That(baseArm).IsEqualTo(1).Because($"arms of {name}");
            await Assert
                .That(derivedArm)
                .IsLessThan(baseArm)
                .Because(
                    $"{name} must emit the derived arm first; name order gives CS8120. "
                        + $"Arms: [{string.Join(", ", arms)}]"
                );
        }
    }

    [Test]
    public async Task EmittedDispatchers_IndependentOfDeclarationOrder()
    {
        // Determinism guard: depth plus an Ordinal FQN tie-break, so nothing about the emitted
        // text may depend on the order declarations arrived in - otherwise incremental builds
        // would see a different file on every run.
        var (first, _) = RunGeneratorOn(ConcreteBaseHierarchySource);
        var (second, _) = RunGeneratorOn(ConcreteBaseHierarchySourceReordered);

        var firstSource = FindGeneratedSource(first, "MediatorEventDispatchers");
        var secondSource = FindGeneratedSource(second, "MediatorEventDispatchers");
        await Assert.That(firstSource).IsNotNull();
        await Assert.That(secondSource).IsEqualTo(firstSource);
    }

    [Test]
    public async Task GeneratedDispatchers_CompileWithoutCS8120()
    {
        // The defect measured on the compiler's verdict rather than on the arm text: before the
        // fix this exact compilation carried CS8120 for BOTH bridges (4 errors, 2 unique).
        var (_, output) = RunGeneratorOn(ConcreteBaseHierarchySource);
        var errors = output
            .GetDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .ToArray();

        var cs8120 = errors.Where(static d => d.Id == "CS8120").ToArray();
        await Assert
            .That(cs8120.Length)
            .IsEqualTo(0)
            .Because(
                "a concrete base event must not make a derived arm unreachable; got: "
                    + string.Join(" | ", cs8120.Select(static d => d.ToString()))
            );

        // Not just CS8120: the whole generated file must compile, so a future arm-ordering
        // mistake cannot hide behind a different error id.
        await Assert
            .That(errors.Length)
            .IsEqualTo(0)
            .Because(
                "the generated dispatchers must compile cleanly; got: "
                    + string.Join(" | ", errors.Select(static d => d.ToString()))
            );
    }

    [Test]
    public async Task ConcreteBasePair_ReportsGeneratorDiagnosticNamingBothTypes()
    {
        // PMGEN002 exists so the shape reads as "these two of YOUR types share a bridge", not
        // as CS8120 against a .g.cs line. One report per bridge that orders the pair - three
        // bridges since INotification joined the chain as the root.
        var (driver, _) = RunGeneratorOn(ConcreteBaseHierarchySource);
        var reported = driver
            .GetRunResult()
            .Diagnostics.Where(static d => d.Id == "PMGEN002")
            .ToArray();

        await Assert.That(reported.Length).IsEqualTo(3);
        await Assert.That(reported.All(static d => d.Severity == DiagnosticSeverity.Info)).IsTrue();

        foreach (var diagnostic in reported)
        {
            var message = diagnostic.GetMessage();
            await Assert.That(message).Contains("global::A.OrderPaid");
            await Assert.That(message).Contains("derives from 'global::A.OrderEvent'");
            // The location is the user's own declaration, never a generated file.
            await Assert.That(diagnostic.Location.IsInSource).IsTrue();
            await Assert.That(diagnostic.Location.GetLineSpan().Path).DoesNotContain(".g.cs");
        }
    }

    private static MetadataReference[] GetMetadataReferences()
    {
        var trustedPlatformAssemblies = (
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
        )!.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        var refs = trustedPlatformAssemblies
            .Select(static p => MetadataReference.CreateFromFile(p))
            .ToList();

        refs.Add(
            MetadataReference.CreateFromFile(typeof(PicoMediator.Abs.IEvent).Assembly.Location)
        );
        refs.Add(MetadataReference.CreateFromFile(typeof(PicoDI.Abs.ISvcScope).Assembly.Location));
        return [.. refs];
    }

    /// <summary>
    /// References the runtime halves too (PicoMediator, PicoDI, PicoMediator.DI and everything in
    /// the output directory), so a fixture compilation can be required to be clean END TO END -
    /// the generated bridges and registrations reference those types, not only the .Abs pairs.
    /// </summary>
    private static MetadataReference[] GetMetadataReferencesWithMediatorRuntime()
    {
        var refs = GetMetadataReferences().ToList();
        foreach (
            var dll in Directory
                .GetFiles(AppContext.BaseDirectory, "*.dll")
                .OrderBy(static path => path, StringComparer.Ordinal)
        )
        {
            refs.Add(MetadataReference.CreateFromFile(dll));
        }
        return [.. refs];
    }
}
