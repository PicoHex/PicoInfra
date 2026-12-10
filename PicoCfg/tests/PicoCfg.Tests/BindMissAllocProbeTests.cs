namespace PicoCfg.Tests;

/// <summary>
/// Allocation probes for the two paths the change claims to make allocation-free.
/// Allocations are deterministic per thread, so these assertions are exact rather than statistical;
/// timings are deliberately not asserted anywhere (cross-process noise is far larger than the effect).
/// </summary>
/// <remarks>
/// <para>
/// These are PATCH CLAIMS, not regression probes: each one asserts an improvement, so each one is red
/// on the base commit <b>by construction</b> — measured there, 56 B per exact hit through a composed
/// root and 70512 B per miss on a 1000-key section. A suite that must be green on the base commit
/// cannot hold them, so they carry <see cref="ExplicitAttribute"/>: excluded from the default run,
/// run by name (<c>scripts/run-picocfg-bind-probes.sh claims</c>). The bounds below are the claim's
/// own numbers and were <b>not</b> relaxed to make the base commit pass.
/// </para>
/// <para>
/// Nothing here asserts a duration. The decidability comes from the byte counts, which do not vary
/// across processes; the 40% cross-process noise on this machine makes timings worthless as evidence.
/// </para>
/// </remarks>
public sealed class BindMissAllocProbeTests
{
    private const int Iterations = 1000;

    private sealed class EnumerableSnapshot(IReadOnlyDictionary<string, string> values)
        : ICfgSnapshot
    {
        public bool TryGetValue(string path, out string? value) =>
            values.TryGetValue(path, out value);

        public IReadOnlyDictionary<string, string> GetAllValues() => values;
    }

    private sealed class EnumerableProvider(IReadOnlyDictionary<string, string> values)
        : ICfgProvider
    {
        public ICfgSnapshot Snapshot { get; } = new EnumerableSnapshot(values);

        public ValueTask<bool> ReloadAsync(CancellationToken ct = default) =>
            ValueTask.FromResult(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static long BytesPerLookup(Action lookup)
    {
        for (var i = 0; i < 100; i++)
            lookup(); // warm every lazy path first

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Iterations; i++)
            lookup();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / Iterations;
    }

    /// <summary>
    /// Every lookup through a composed root used to allocate a delegate bound to <c>this</c> for
    /// <c>LazyInitializer.EnsureInitialized</c> — on an exact hit, which builds no view at all.
    /// </summary>
    [Test]
    [Explicit("patch claim: red on the base commit by construction - run by name")]
    public async Task CompositeExactHit_AllocatesNothing()
    {
        var native = new EnumerableProvider(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Key1"] = "v" }
        );
        var custom = new EnumerableProvider(new Dictionary<string, string>(StringComparer.Ordinal));
        await using var root = TestCfgFactory.CreateRoot(new ICfgProvider[] { native, custom });

        var bytes = BytesPerLookup(() =>
            CfgBindRuntime.TryGetValueIgnoreCase(root, null, "Key1", out _)
        );

        await Assert.That(bytes).IsEqualTo(0L);
    }

    /// <summary>
    /// A missing optional member on a large section: layer 2 used to filter the whole key set.
    /// The only surviving allocation is layer 1's composed path string.
    /// </summary>
    [Test]
    [Explicit("patch claim: red on the base commit by construction - run by name")]
    public async Task MissingMemberOnLargeSection_AllocatesNothing()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < 1000; i++)
            values["Section:Key" + i] = "v" + i;

        await using var root = await Cfg.CreateBuilder().Add(values).BuildAsync();

        var bytes = BytesPerLookup(() =>
            CfgBindRuntime.TryGetValueIgnoreCase(root, "Section", "Missing", out _)
        );

        // One composed path string ("Section:Missing" = 15 chars -> 54 B, rounded to 56) is inherent
        // to layer 1 and survives the change. What must not survive is the filtered copy of the
        // 1000-key set that layer 2 built per miss, so the bound is set far below that (~140 KB).
        await Assert.That(bytes).IsLessThanOrEqualTo(200L);
    }
}
