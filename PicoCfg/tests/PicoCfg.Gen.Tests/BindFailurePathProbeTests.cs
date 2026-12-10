namespace PicoCfg.Gen.Tests;

/// <summary>
/// Review probe for the generator change: the section-scoped path used to be a per-member local
/// (<c>__path_&lt;member&gt;</c>) computed on every bind and is now an expression evaluated only at the
/// conversion-failure throw. The generated code must therefore still report the same fully composed
/// path, and must still report it once per failure.
/// </summary>
public class BindFailurePathProbeTests
{
    public sealed class Probed
    {
        public int Count { get; set; }
        public int Other { get; set; }
    }

    [Test]
    public async Task Bind_ConversionFailure_ReportsSectionScopedPath()
    {
        await using var root = await Cfg.CreateBuilder()
            .Add(new Dictionary<string, string> { ["App:Count"] = "nope" })
            .BuildAsync();

        var thrown = await Assert
            .That(() => CfgBind.Bind<Probed>((ICfg)root, section: "App"))
            .Throws<FormatException>();

        await Assert.That(thrown).IsNotNull();
        await Assert.That(thrown.Message).Contains("App:Count");
    }

    [Test]
    public async Task Bind_ConversionFailure_WithoutSection_ReportsBareMemberName()
    {
        await using var root = await Cfg.CreateBuilder()
            .Add(new Dictionary<string, string> { ["Count"] = "nope" })
            .BuildAsync();

        var thrown = await Assert
            .That(() => CfgBind.Bind<Probed>((ICfg)root))
            .Throws<FormatException>();

        await Assert.That(thrown).IsNotNull();
        await Assert.That(thrown.Message).Contains("Count");
        await Assert.That(thrown.Message.Contains("App:", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task TryBind_ConversionFailure_ReturnsFalseWithoutThrowing()
    {
        await using var root = await Cfg.CreateBuilder()
            .Add(new Dictionary<string, string> { ["App:Count"] = "nope" })
            .BuildAsync();

        var ok = CfgBind.TryBind<Probed>(root, out var value, section: "App");

        await Assert.That(ok).IsFalse();
        await Assert.That(value).IsNull();
    }
}

/// <summary>
/// Deterministic allocation probe for the generator claim: the per-member path local was composed on
/// every bind (<c>string.Concat(section, ":", name)</c>) to feed a diagnostic a successful bind never
/// prints, and <c>TryGetValueIgnoreCase</c> composes the same path again internally. Removing the
/// local must remove exactly one path string per member.
/// </summary>
/// <remarks>
/// PATCH CLAIM, not a regression probe: it measures an improvement, so it is red on the base commit by
/// construction (measured there: 376 B per sectioned bind of a 4-member type). It carries
/// <see cref="ExplicitAttribute"/> so the default run stays a baseline-clean gate; run it by name
/// (<c>scripts/run-picocfg-bind-probes.sh claims</c>). The bound was not relaxed.
/// </remarks>
public class BindPathAllocationProbeTests
{
    public sealed class Wide
    {
        public string? Name { get; set; }
        public int Count { get; set; }
        public bool Enabled { get; set; }
        public int Other { get; set; }
    }

    [Test]
    [Explicit("patch claim: red on the base commit by construction - run by name")]
    public async Task SuccessfulSectionBind_ComposesOnePathPerMemberNotTwo()
    {
        await using var root = await Cfg.CreateBuilder()
            .Add(
                new Dictionary<string, string>
                {
                    ["App:Name"] = "n",
                    ["App:Count"] = "1",
                    ["App:Enabled"] = "true",
                    ["App:Other"] = "2",
                }
            )
            .BuildAsync();

        for (var i = 0; i < 100; i++)
            CfgBind.Bind<Wide>((ICfg)root, section: "App");

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            CfgBind.Bind<Wide>((ICfg)root, section: "App");
        var perBind = (GC.GetAllocatedBytesForCurrentThread() - before) / 1000;

        // Printed as an assertion bound so the measured value is reported by the runner.
        await Assert.That(perBind).IsLessThanOrEqualTo(260L);
    }
}
