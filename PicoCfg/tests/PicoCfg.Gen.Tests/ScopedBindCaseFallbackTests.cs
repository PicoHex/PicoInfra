namespace PicoCfg.Gen.Tests;

/// <summary>
/// End-to-end probe for the generated binder: a bind scoped with <c>GetSection</c> over a chained
/// root, against a key whose casing differs. The section view's own scan cannot run (its parent is a
/// <see cref="CfgRoot"/>, not an <see cref="ICfgSnapshot"/>), so this lookup depended on layer 2 of
/// <c>TryGetValueIgnoreCase</c>.
/// </summary>
/// <remarks>
/// A regression probe: measured GREEN on the base commit 6463254 (both tests) and RED on the change,
/// because the change short-circuits layer 2 for <see cref="CfgSection"/>. It belongs to the
/// baseline-clean gate, so it carries no <see cref="ExplicitAttribute"/>.
/// </remarks>
public class ScopedBindCaseFallbackTests
{
    public sealed class Scoped
    {
        public string? Name { get; set; }
    }

    private sealed class ExactOnlySnapshot(IReadOnlyDictionary<string, string> values)
        : ICfgSnapshot
    {
        public bool TryGetValue(string path, out string? value) =>
            values.TryGetValue(path, out value);

        public IReadOnlyDictionary<string, string> GetAllValues() => values;
    }

    [Test]
    public async Task ScopedBindOverChainedRoot_BindsCaseMismatchedKey()
    {
        var inner = new ExactOnlySnapshot(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["sec:name"] = "chained" }
        );
        await using var root = await Cfg.CreateBuilder().AddConfiguration(inner).BuildAsync();

        var model = CfgBind.Bind<Scoped>(root.GetSection("Sec"));

        await Assert.That(model.Name).IsEqualTo("chained");
    }

    /// <summary>Control: a native root keeps working, before and after.</summary>
    [Test]
    public async Task ScopedBindOverNativeRoot_BindsCaseMismatchedKey()
    {
        await using var root = await Cfg.CreateBuilder()
            .Add(new Dictionary<string, string> { ["sec:name"] = "native" })
            .BuildAsync();

        var model = CfgBind.Bind<Scoped>(root.GetSection("Sec"));

        await Assert.That(model.Name).IsEqualTo("native");
    }
}
