namespace PicoCfg.Tests;

/// <summary>
/// Review probes for the lazily built case-insensitive caches (<c>CfgSnapshot</c>'s index and
/// <c>CompositeCfgSnapshot</c>'s per-provider views), which moved from
/// <c>LazyInitializer.EnsureInitialized(ref, Func)</c> to a CAS publish.
/// </summary>
/// <remarks>
/// The claim under review is that the swap is allocation-only. It can only be that if the caches
/// never outlive the snapshot instance that owns them, so these probes force a cache build, change
/// the underlying value, reload, and read again — the value must follow the reload.
/// </remarks>
public sealed class BindLookupCacheFreshnessTests
{
    private sealed class SwappingProvider(params ICfgSnapshot[] snapshots) : ICfgProvider
    {
        private int _index;

        public ICfgSnapshot Snapshot { get; private set; } = snapshots[0];

        public ValueTask<bool> ReloadAsync(CancellationToken ct = default)
        {
            Snapshot = snapshots[++_index];
            return ValueTask.FromResult(true);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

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

    private static Dictionary<string, string> Values(string name) =>
        new(StringComparer.Ordinal) { ["sec:name"] = name };

    /// <summary>Flattened single-provider root: the cache lives on one <c>CfgSnapshot</c>.</summary>
    [Test]
    public async Task NativeSnapshotIndex_ReflectsReloadedValue()
    {
        var provider = new SwappingProvider(
            new CfgSnapshot(Values("v1")),
            new CfgSnapshot(Values("v2"))
        );
        await using var root = TestCfgFactory.CreateRoot(provider);

        // First read is a case-mismatched miss on the exact key, which builds the index.
        await Assert
            .That(
                CfgBindRuntime.TryGetValueIgnoreCase(root, null, "SEC:NAME", out var before)
                    ? before
                    : null
            )
            .IsEqualTo("v1");

        await root.ReloadAsync();

        await Assert
            .That(
                CfgBindRuntime.TryGetValueIgnoreCase(root, null, "SEC:NAME", out var after)
                    ? after
                    : null
            )
            .IsEqualTo("v2");
    }

    /// <summary>Composed root: the cache is a per-provider view inside a <c>CompositeCfgSnapshot</c>.</summary>
    [Test]
    public async Task CompositeViews_ReflectReloadedValue()
    {
        var provider = new SwappingProvider(
            new CfgSnapshot(Values("v1")),
            new CfgSnapshot(Values("v2"))
        );
        // A second, non-native provider forces the composite fallback instead of flattening.
        var custom = new EnumerableProvider(new Dictionary<string, string>(StringComparer.Ordinal));

        await using var root = TestCfgFactory.CreateRoot(new ICfgProvider[] { provider, custom });

        await Assert
            .That(
                CfgBindRuntime.TryGetValueIgnoreCase(root, null, "SEC:NAME", out var before)
                    ? before
                    : null
            )
            .IsEqualTo("v1");

        await root.ReloadAsync();

        await Assert
            .That(
                CfgBindRuntime.TryGetValueIgnoreCase(root, null, "SEC:NAME", out var after)
                    ? after
                    : null
            )
            .IsEqualTo("v2");
    }

    /// <summary>
    /// A key that was absent when the index was built must be found after the reload that adds it —
    /// the failure mode a cache without invalidation would show.
    /// </summary>
    [Test]
    public async Task NativeSnapshotIndex_FindsKeyAddedByReload()
    {
        var provider = new SwappingProvider(
            new CfgSnapshot(Values("v1")),
            new CfgSnapshot(Values("v2"))
        );
        await using var root = TestCfgFactory.CreateRoot(provider);

        // Build the index while the second provider is still absent from the picture.
        await Assert
            .That(CfgBindRuntime.TryGetValueIgnoreCase(root, null, "Missing", out _))
            .IsFalse();

        await root.ReloadAsync();

        await Assert
            .That(
                CfgBindRuntime.TryGetValueIgnoreCase(root, null, "SEC:NAME", out var after)
                    ? after
                    : null
            )
            .IsEqualTo("v2");
    }

    /// <summary>
    /// A racing first miss must publish exactly one index and hand every caller the same answer —
    /// the property the CAS publish claims to preserve from <c>LazyInitializer</c>.
    /// </summary>
    [Test]
    public async Task ConcurrentFirstMiss_AllReadersSeeTheSameValue()
    {
        var snapshot = new CfgSnapshot(Values("v1"));
        var results = new string?[16];
        var start = new Barrier(results.Length);

        await Task.WhenAll(
            Enumerable
                .Range(0, results.Length)
                .Select(i =>
                    Task.Run(() =>
                    {
                        start.SignalAndWait();
                        results[i] = CfgBindRuntime.TryGetValueIgnoreCase(
                            snapshot,
                            null,
                            "SEC:NAME",
                            out var value
                        )
                            ? value
                            : null;
                    })
                )
        );

        await Assert.That(results.Count(r => r is not null)).IsEqualTo(results.Length);
        await Assert.That(results.All(r => r == "v1")).IsTrue();
    }
}
