using System;
using System.Collections.Generic;
using PicoDI;
using PicoDI.Abs;

// The AOT gate. This file exists to be *reachable code* in an executable AOT publish, because
// that is the only shape where ILC performs whole-program analysis and can report IL3050.
//
// Why the library publish was not enough (2026.11.5 regression, reported by PicoNode):
// `dotnet publish PicoDI/src/PicoDI/` publishes a class library, so ILC has no entry point and
// analyses nothing — it emitted zero warnings while a real consumer's publish emitted one.
// The regression survived a release because the gate could not see it.
//
// Every call below must stay: each one pulls a different part of the startup path into the
// reachable graph. If one is removed the gate gets quieter without getting safer.

await using var container = new SvcContainer();

// Registration → Build() → the IEnumerable<T> wrapper derivation. This is the path that
// carried `MakeGenericType` and produced IL3050.
container.RegisterTransient<IAotProbe, AotProbe>();
container.RegisterTransient<IAotValueProbe, AotValueProbe>();
container.Build();

// Resolution through the derived wrappers, by the type of the wrapper rather than a static
// `typeof(IEnumerable<...>)`: a static reference lets ILC pre-generate the instantiation and
// hides whether the runtime path actually works.
var wrapperTypes = new[]
{
    typeof(IEnumerable<>).MakeGenericType(typeof(IAotProbe)),
    typeof(IEnumerable<>).MakeGenericType(typeof(IAotValueProbe)),
};

foreach (var wrapperType in wrapperTypes)
{
    if (!container.IsRegistered(wrapperType))
    {
        return 2;
    }
}

await using var scope = container.CreateScope();
var resolved = scope.GetService(typeof(IEnumerable<>).MakeGenericType(typeof(IAotProbe)));
if (resolved is not IAotProbe[] { Length: 1 })
{
    return 3;
}

Console.WriteLine("PicoDI AOT verification: ok");
return 0;

// A reference-type element and a value-type element, because they take different paths: the
// value-type wrapper is skipped under AOT by design (no native `T[]` for an arbitrary struct).
public interface IAotProbe
{
    int Value { get; }
}

public sealed class AotProbe : IAotProbe
{
    public int Value => 1;
}

public interface IAotValueProbe
{
    int Value { get; }
}

public struct AotValueProbe : IAotValueProbe
{
    public int Value => 2;
}
