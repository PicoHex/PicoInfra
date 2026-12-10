namespace PicoCfg.Json.Tests;

/// <summary>
/// The same shape as <c>BindLookupCaseFallbackTests.SectionOverRootWithCustomSnapshot_*</c>, but
/// with a snapshot the SHIPPED package produces rather than a synthetic one: <c>AddJson</c> builds a
/// <c>JsonCfgSnapshot</c>, whose <c>TryGetValue</c> is a plain case-sensitive dictionary lookup, and
/// a single provider is published as itself — so a section's parent never answers a case-mismatched
/// key and the section's own scan cannot run (its parent is a <c>CfgRoot</c>). Layer 2 of
/// <c>TryGetValueIgnoreCase</c> is what resolves it.
/// </summary>
/// <remarks>
/// This is why the finding is not a synthetic-snapshot curiosity: JSON keys are the archetypal
/// case-mismatch source (camelCase on the wire, PascalCase in C#), and it takes one line to reach.
/// GREEN on the base commit 6463254; RED once layer 2 is short-circuited for <c>CfgSection</c>.
/// </remarks>
public sealed class JsonSectionCaseFallbackTests
{
    [Test]
    public async Task SectionOverJsonRoot_ResolvesCaseMismatchedKey()
    {
        await using var root = await Cfg.CreateBuilder()
            .AddJson("""{"sec":{"name":"from-json"}}""")
            .BuildAsync();

        ICfg section = root.GetSection("Sec");
        var found = CfgBindRuntime.TryGetValueIgnoreCase(section, null, "Name", out var value);

        await Assert.That(found).IsTrue();
        await Assert.That(value).IsEqualTo("from-json");
    }

    /// <summary>
    /// The control that shows the choice of receiver is the whole difference: the SAME JSON root,
    /// handed to the binder as root + section instead of a section view, keeps the layer-2 scan
    /// (<c>scope = cfg.GetSection(section)</c>) and resolves on both arms.
    /// </summary>
    [Test]
    public async Task JsonRootWithSectionArgument_ResolvesCaseMismatchedKey()
    {
        await using var root = await Cfg.CreateBuilder()
            .AddJson("""{"sec":{"name":"from-json"}}""")
            .BuildAsync();

        var found = CfgBindRuntime.TryGetValueIgnoreCase(root, "Sec", "Name", out var value);

        await Assert.That(found).IsTrue();
        await Assert.That(value).IsEqualTo("from-json");
    }
}
