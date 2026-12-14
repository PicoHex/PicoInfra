namespace PicoLog.Json.Tests;

/// <summary>
/// Allocation contract for one NDJSON line that carries properties.
/// </summary>
/// <remarks>
/// <para>
/// Byte counts are deterministic per thread, so the assertion is a bound rather than a statistic;
/// no duration is asserted (cross-process noise on this machine is far larger than the effect).
/// </para>
/// <para>
/// <c>entry.Properties</c> is typed <c>IReadOnlyList&lt;KeyValuePair&lt;string, object?&gt;&gt;</c>,
/// so <c>foreach</c> bound to <c>IEnumerable&lt;T&gt;.GetEnumerator()</c> and allocated an
/// enumerator on every line that carried properties — the same shape PicoLog's console formatter
/// was already written to avoid. Measured around <c>WriteAsync</c>: <b>512 B per line with the
/// foreach, 464 B with the index loop</b> (four properties). What remains is the line itself:
/// the serialized JSON, the "O" timestamp and one stringified value per property.
/// </para>
/// </remarks>
public sealed class JsonLogSinkAllocationTests
{
    private const int Iterations = 500;

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), $"picolog-alloc-{Guid.NewGuid():N}.jsonl");

    private static LogEntry Entry() =>
        new()
        {
            Timestamp = DateTimeOffset.UnixEpoch,
            Level = LogLevel.Info,
            Category = "Tests.Json",
            Message = "hello",
            Properties = new List<KeyValuePair<string, object?>>
            {
                new("A", 1),
                new("B", "x"),
                new("C", 3.5),
                new("D", true),
            },
        };

    [Test]
    public async Task LineWithProperties_DoesNotPayForAnEnumerator()
    {
        var path = TempPath();
        var entry = Entry();
        long bytes;

        try
        {
            var sink = new JsonLogSink(path);
            try
            {
                for (var i = 0; i < 50; i++)
                    await sink.WriteAsync(entry);

                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < Iterations; i++)
                    await sink.WriteAsync(entry);
                bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / Iterations;

                await sink.FlushAsync();
            }
            finally
            {
                await sink.DisposeAsync();
            }

            // 488 B is the measured figure in a test process (464 B in a standalone probe; the
            // difference is per-process, and the 48 B this contract is about is identical in
            // both). The bound stays below the 536 B the enumerator-allocating loop measured in
            // this same process, so restoring the foreach turns this red.
            await Assert.That(bytes).IsLessThanOrEqualTo(500L);

            var lines = await File.ReadAllLinesAsync(path);
            await Assert.That(lines.Length).IsEqualTo(50 + Iterations);

            // The index loop must still emit every property, and still as strings.
            using var document = JsonDocument.Parse(lines[^1]);
            var properties = document.RootElement.GetProperty("Properties");
            await Assert.That(properties.GetProperty("A").GetString()).IsEqualTo("1");
            await Assert.That(properties.GetProperty("D").GetString()).IsEqualTo("True");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
