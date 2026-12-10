namespace PicoCfg.Tests;

/// <summary>
/// Review probes for the "bind miss path" change.
/// </summary>
/// <remarks>
/// <para>
/// The change short-circuits layer 2 of <see cref="CfgBindRuntime.TryGetValueIgnoreCase"/> for a
/// receiver whose own lookup is assumed to retry case-insensitively. For a <see cref="CfgSection"/>
/// that assumption is about the <em>parent</em>, not about the section: <c>CfgSection.TryGetValue</c>
/// only scans when <c>TryGetAll(parent)</c> answers, and that helper returns <see langword="null"/>
/// for a parent that is neither an <see cref="ICfgSnapshot"/> nor another <see cref="CfgSection"/> —
/// a <see cref="CfgRoot"/> in particular, and therefore every chained root (which publishes a
/// <c>ChainedSnapshot</c> whose target is an arbitrary <see cref="ICfg"/>).
/// </para>
/// <para>
/// The first three tests pin behaviour the pre-change code produced: they PASS on the base commit and
/// FAIL on the change, which makes them a regression probe rather than a gap report. Measured on
/// 6463254, which is what makes them decidable rather than merely asserted — layer 1 refuses, the
/// section's own scan cannot run, and layer 2 is the only thing that answers:
/// <code>
/// root=CfgRoot layer1=False sectionOwnScanPossible=False all=[name=from-chained-inner] layer2=True
/// </code>
/// </para>
/// <para>
/// One test in this file is a PATCH CLAIM rather than a regression probe:
/// <c>TryParseEnum_TooWideNumeric_AnswersFalseInsteadOfThrowing</c> pins an intended behaviour change
/// and is red on the base commit by construction. It carries <see cref="ExplicitAttribute"/> so the
/// default run stays a baseline-clean gate (run it by name — see
/// <c>scripts/run-picocfg-bind-probes.sh claims</c>). Its assertions are NOT relaxed for that.
/// </para>
/// </remarks>
public sealed class BindLookupCaseFallbackTests
{
    private enum Wide : byte
    {
        Low = 1,
    }

    /// <summary>A snapshot whose own lookup is case-SENSITIVE and which can enumerate its keys.</summary>
    private sealed class ExactOnlySnapshot(IReadOnlyDictionary<string, string> values)
        : ICfgSnapshot
    {
        public bool TryGetValue(string path, out string? value) =>
            values.TryGetValue(path, out value);

        public IReadOnlyDictionary<string, string> GetAllValues() => values;
    }

    private sealed class ExactOnlyProvider(IReadOnlyDictionary<string, string> values)
        : ICfgProvider
    {
        public ICfgSnapshot Snapshot { get; } = new ExactOnlySnapshot(values);

        public ValueTask<bool> ReloadAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static Dictionary<string, string> Keys(params (string Key, string Value)[] pairs)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
            values[key] = value;
        return values;
    }

    /// <summary>
    /// A chained root publishes <c>ChainedSnapshot</c>, so the root itself keeps the scan. Wrapped in
    /// a section, the section's own scan cannot run (its parent is a <see cref="CfgRoot"/>, not an
    /// <see cref="ICfgSnapshot"/>), so layer 2 was the only thing that resolved this lookup.
    /// </summary>
    [Test]
    public async Task SectionOverChainedRoot_ResolvesCaseMismatchedKey()
    {
        var inner = new ExactOnlySnapshot(Keys(("sec:name", "from-chained-inner")));
        await using var root = await Cfg.CreateBuilder().AddConfiguration(inner).BuildAsync();

        ICfg section = root.GetSection("Sec");
        var found = CfgBindRuntime.TryGetValueIgnoreCase(section, null, "Name", out var value);

        await Assert.That(found).IsTrue();
        await Assert.That(value).IsEqualTo("from-chained-inner");
    }

    /// <summary>
    /// Same shape without chaining: one provider whose snapshot is a custom (case-sensitive)
    /// <see cref="ICfgSnapshot"/>. A single provider is published as itself, so the root is not a
    /// <c>CfgSnapshot</c>/<c>CompositeCfgSnapshot</c>, and the section again has no scan of its own.
    /// </summary>
    [Test]
    public async Task SectionOverRootWithCustomSnapshot_ResolvesCaseMismatchedKey()
    {
        await using var root = TestCfgFactory.CreateRoot(
            new ExactOnlyProvider(Keys(("sec:name", "from-custom-snapshot")))
        );

        ICfg section = root.GetSection("Sec");
        var found = CfgBindRuntime.TryGetValueIgnoreCase(section, null, "Name", out var value);

        await Assert.That(found).IsTrue();
        await Assert.That(value).IsEqualTo("from-custom-snapshot");
    }

    /// <summary>The section prefix itself mismatched, same receiver — old code resolved it too.</summary>
    [Test]
    public async Task SectionOverChainedRoot_ResolvesCaseMismatchedSectionPrefix()
    {
        var inner = new ExactOnlySnapshot(Keys(("sec:name", "v")));
        await using var root = await Cfg.CreateBuilder().AddConfiguration(inner).BuildAsync();

        ICfg section = root.GetSection("SEC");
        var found = CfgBindRuntime.TryGetValueIgnoreCase(section, null, "name", out var value);

        await Assert.That(found).IsTrue();
        await Assert.That(value).IsEqualTo("v");
    }

    /// <summary>
    /// The control the patch's own remarks rely on: a chained root handed to the binder DIRECTLY
    /// publishes a <c>ChainedSnapshot</c>, so it must keep the layer-2 scan and resolve.
    /// </summary>
    [Test]
    public async Task ChainedRootWithoutSection_ResolvesCaseMismatchedKey()
    {
        var inner = new ExactOnlySnapshot(Keys(("sec:name", "chained-direct")));
        await using var root = await Cfg.CreateBuilder().AddConfiguration(inner).BuildAsync();

        var found = CfgBindRuntime.TryGetValueIgnoreCase(root, "Sec", "Name", out var value);

        await Assert.That(found).IsTrue();
        await Assert.That(value).IsEqualTo("chained-direct");
    }

    /// <summary>
    /// The control: the same receiver shape over a NATIVE root must keep working after the change
    /// (the section's parent is a <c>CfgSnapshot</c>, whose own index retries case-insensitively).
    /// </summary>
    [Test]
    public async Task SectionOverNativeRoot_ResolvesCaseMismatchedKey()
    {
        await using var root = await Cfg.CreateBuilder()
            .Add(Keys(("sec:name", "native")))
            .BuildAsync();

        ICfg section = root.GetSection("Sec");
        var found = CfgBindRuntime.TryGetValueIgnoreCase(section, null, "Name", out var value);

        await Assert.That(found).IsTrue();
        await Assert.That(value).IsEqualTo("native");
    }

    /// <summary>
    /// <c>Enum.Parse</c> threw <see cref="OverflowException"/> for a numeric value wider than the
    /// enum's underlying type, and <c>TryParseEnum</c> only caught <see cref="ArgumentException"/>, so
    /// a Try* API escaped with an exception. <c>Enum.TryParse</c> answers <see langword="false"/>.
    /// This pins the NEW shape: it documents an intended behaviour change, not a regression.
    /// </summary>
    [Test]
    [Explicit("patch claim: red on the base commit by construction - run by name")]
    public async Task TryParseEnum_TooWideNumeric_AnswersFalseInsteadOfThrowing()
    {
        var ok = CfgBindRuntime.TryParseEnum<Wide>("256", out var value);

        await Assert.That(ok).IsFalse();
        await Assert.That((byte)value).IsEqualTo((byte)0);
    }

    /// <summary>
    /// The narrow numeric case must keep working in both shapes: the value fits the underlying type
    /// and is not a declared member, which both implementations accept.
    /// </summary>
    [Test]
    public async Task TryParseEnum_UndefinedButInRangeNumeric_IsAcceptedByBoth()
    {
        var ok = CfgBindRuntime.TryParseEnum<Wide>("7", out var value);

        await Assert.That(ok).IsTrue();
        await Assert.That((byte)value).IsEqualTo((byte)7);
    }

    /// <summary>
    /// The change's own remarks claim a null value used to escape the Try* API. ArgumentNullException
    /// derives from ArgumentException, so the old catch (ArgumentException) already answered false.
    /// This pins that the claim is wrong but the behaviour is unchanged.
    /// </summary>
    [Test]
    public async Task TryParseEnum_Null_AnswersFalseInBothShapes()
    {
        var ok = CfgBindRuntime.TryParseEnum<Wide>(null, out var value);

        await Assert.That(ok).IsFalse();
        await Assert.That((byte)value).IsEqualTo((byte)0);
    }
}
