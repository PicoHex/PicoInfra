namespace PicoCfg.Json.Tests;

public class CfgBuilderJsonExtensionsTests
{
    [Test]
    public async Task AddJson_SimpleObject_FlattensCorrectly()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"Name": "test", "Value": "42"}""");

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("Name")).IsEqualTo("test");
        await Assert.That(root.GetValue("Value")).IsEqualTo("42");
    }

    [Test]
    public async Task AddJson_NestedObject_UsesColonSeparator()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"A": {"B": "v", "C": {"D": "w"}}}""");

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("A:B")).IsEqualTo("v");
        await Assert.That(root.GetValue("A:C:D")).IsEqualTo("w");
    }

    [Test]
    public async Task AddJson_WithArrays_SkipsArrays()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"Items": [1, 2, 3], "Name": "t"}""");

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("Name")).IsEqualTo("t");
        // Array keys are silently skipped — no key is created for Items
        await Assert.That(root.GetValue("Items")).IsNull();
    }

    [Test]
    public async Task AddJson_WithDifferentValueTypes_StoredAsStrings()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"Str": "s", "Num": 42, "Bool": true, "NullVal": null}""");

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("Str")).IsEqualTo("s");
        await Assert.That(root.GetValue("Num")).IsEqualTo("42");
        await Assert.That(root.GetValue("Bool")).IsEqualTo("true");
        await Assert.That(root.GetValue("NullVal")).IsNull(); // null becomes missing
    }

    [Test]
    public async Task AddJson_LastSourceOverridesEarlier()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"Key": "first"}""");
        builder.AddJson("""{"Key": "second"}""");

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("Key")).IsEqualTo("second");
    }

    [Test]
    public async Task AddJsonFile_FileChanged_ReloadPublishesNewValue()
    {
        var path = Path.Combine(Path.GetTempPath(), $"picocfg-json-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, """{"Name": "first"}""");

        ICfgRoot? root = null;
        try
        {
            var builder = Cfg.CreateBuilder();
            builder.AddJsonFile(path);
            root = await builder.BuildAsync();

            await Assert.That(root.GetValue("Name")).IsEqualTo("first");

            await File.WriteAllTextAsync(path, """{"Name": "second"}""");
            // Windows file timestamps come from a clock that ticks every ~15.6 ms: a second
            // write inside the same tick leaves File.GetLastWriteTimeUtc unchanged, and the
            // provider treats an equal stamp as 'nothing to re-read' (TryBeginReload) - so
            // this test could wait the full 10 s and fail. Move the stamp, do not race the clock.
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(1));

            // The file source watches the file and re-parses on change; the
            // root is pull-based, so reload until the new value is visible.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (root.GetValue("Name") != "second" && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
                await root.ReloadAsync();
            }

            await Assert.That(root.GetValue("Name")).IsEqualTo("second");
        }
        finally
        {
            if (root is not null)
                await root.DisposeAsync();
            File.Delete(path);
        }
    }

    [Test]
    public async Task GetAll_WithJsonSource_ReturnsAllFlattenedKeys()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"model": "deepseek-v4-flash", "timeout": 30}""");

        var root = await builder.BuildAsync();

        var all = root.GetAll();

        await Assert.That(all.Count).IsEqualTo(2);
        await Assert.That(all["model"]).IsEqualTo("deepseek-v4-flash");
        await Assert.That(all["timeout"]).IsEqualTo("30");
    }
}

// --- BUG-REPORT 2026.8.7 follow-up: opt-in array flattening (Issue B) ---

public sealed class CfgBuilderJsonArrayFlatteningTests
{
    [Test]
    public async Task AddJson_WithoutFlattenArrays_StillSkipsArrays()
    {
        // Backward compatibility: the default keeps the documented skip behavior.
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"Items": [1, 2, 3], "Name": "t"}""");

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("Name")).IsEqualTo("t");
        await Assert.That(root.GetValue("Items:0")).IsNull();
        await Assert.That(root.GetValue("Items")).IsNull();
    }

    [Test]
    public async Task AddJson_WithFlattenArrays_FlattensScalarArrayElements()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"Items": [1, 2, 3], "Name": "t"}""", flattenArrays: true);

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("Items:0")).IsEqualTo("1");
        await Assert.That(root.GetValue("Items:1")).IsEqualTo("2");
        await Assert.That(root.GetValue("Items:2")).IsEqualTo("3");
        await Assert.That(root.GetValue("Name")).IsEqualTo("t");
    }

    [Test]
    public async Task AddJson_WithFlattenArrays_FlattensObjectArrayElements()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson(
            """{"Items": [{"Name": "a", "Port": 1}, {"Name": "b", "Port": 2}]}""",
            flattenArrays: true
        );

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("Items:0:Name")).IsEqualTo("a");
        await Assert.That(root.GetValue("Items:0:Port")).IsEqualTo("1");
        await Assert.That(root.GetValue("Items:1:Name")).IsEqualTo("b");
        await Assert.That(root.GetValue("Items:1:Port")).IsEqualTo("2");
    }

    [Test]
    public async Task AddJson_WithFlattenArrays_FlattensNestedArrays()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"M": [[1, 2], [3, 4]]}""", flattenArrays: true);

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("M:0:0")).IsEqualTo("1");
        await Assert.That(root.GetValue("M:0:1")).IsEqualTo("2");
        await Assert.That(root.GetValue("M:1:0")).IsEqualTo("3");
        await Assert.That(root.GetValue("M:1:1")).IsEqualTo("4");
    }

    [Test]
    public async Task AddJson_WithFlattenArrays_MixedObjectsArraysAndScalars()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson(
            """{"A": {"B": "v"}, "Items": [{"X": 1}, 2], "Name": "t"}""",
            flattenArrays: true
        );

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("A:B")).IsEqualTo("v");
        await Assert.That(root.GetValue("Items:0:X")).IsEqualTo("1");
        await Assert.That(root.GetValue("Items:1")).IsEqualTo("2");
        await Assert.That(root.GetValue("Name")).IsEqualTo("t");
    }

    [Test]
    public async Task AddJson_WithFlattenArrays_ArrayOfArraysWithObjects()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"items": [{"a": [1, 2]}, {"a": [3]}]}""", flattenArrays: true);

        var root = await builder.BuildAsync();

        await Assert.That(root.GetValue("items:0:a:0")).IsEqualTo("1");
        await Assert.That(root.GetValue("items:0:a:1")).IsEqualTo("2");
        await Assert.That(root.GetValue("items:1:a:0")).IsEqualTo("3");
        await Assert.That(root.GetValue("items:0:0")).IsNull();
        await Assert.That(root.GetValue("items:1:0")).IsNull();
    }

    [Test]
    public async Task AddJson_WithFlattenArrays_ArrayWithNullElementsAdvancesIndex()
    {
        var builder = Cfg.CreateBuilder();
        builder.AddJson("""{"Items": [1, null, 3]}""", flattenArrays: true);

        var root = await builder.BuildAsync();

        // null occupies an element slot: the third element is index 2, not 1.
        await Assert.That(root.GetValue("Items:0")).IsEqualTo("1");
        await Assert.That(root.GetValue("Items:1")).IsNull();
        await Assert.That(root.GetValue("Items:2")).IsEqualTo("3");
    }

    [Test]
    public async Task AddJsonFile_WithFlattenArrays_FlattensArrayElements()
    {
        var path = Path.Combine(Path.GetTempPath(), $"picocfg-json-arrays-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, """{"Items": ["text", "image"], "Name": "t"}""");

            var builder = Cfg.CreateBuilder();
            builder.AddJsonFile(path, flattenArrays: true);

            await using var root = await builder.BuildAsync();

            await Assert.That(root.GetValue("Items:0")).IsEqualTo("text");
            await Assert.That(root.GetValue("Items:1")).IsEqualTo("image");
            await Assert.That(root.GetValue("Name")).IsEqualTo("t");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task AddJsonFile_WithoutFlattenArrays_StillSkipsArrays()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"picocfg-json-arrays-skip-{Guid.NewGuid():N}.json"
        );
        try
        {
            await File.WriteAllTextAsync(path, """{"Items": ["text", "image"]}""");

            var builder = Cfg.CreateBuilder();
            builder.AddJsonFile(path);

            await using var root = await builder.BuildAsync();

            await Assert.That(root.GetValue("Items:0")).IsNull();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
