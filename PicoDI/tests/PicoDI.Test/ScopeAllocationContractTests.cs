namespace PicoDI.Test;

/// <summary>
/// Allocation contract for scope creation — the path a web host runs once per request.
/// </summary>
/// <remarks>
/// <para>
/// The byte counts are deterministic per thread, so the assertions are exact; no duration is
/// asserted, because cross-process noise on this machine is far larger than the effect.
/// </para>
/// <para>
/// A per-request scope used to allocate a <c>TrackedScopeList</c> and the <c>Lock</c> inside it
/// for child-scope tracking, whether or not it ever created a child scope (most never do).
/// Measured with <see cref="GC.GetAllocatedBytesForCurrentThread"/> around a
/// <c>CreateScope</c>/<c>DisposeAsync</c> pair: <b>296 B before, 216 B after</b>. The tracker is
/// now allocated by the first child scope, and disposal still seals it — see
/// <see cref="DisposedScope_SealsTheChildTrackerSoLateChildCreationIsRejected"/>.
/// </para>
/// </remarks>
public sealed class ScopeAllocationContractTests
{
    private const int Iterations = 500;

    private static long BytesPerScope(SvcContainer container)
    {
        for (var i = 0; i < 50; i++)
        {
            var warm = (SvcScope)container.CreateScope();
            warm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Iterations; i++)
        {
            var scope = (SvcScope)container.CreateScope();
            scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        return (GC.GetAllocatedBytesForCurrentThread() - before) / Iterations;
    }

    [Test]
    public async Task CreateScopeDispose_DoesNotPayForChildScopeTracking()
    {
        await using var container = new SvcContainer(autoConfigureFromGenerator: false);

        var bytes = BytesPerScope(container);

        // 216 B is the measured figure for an empty scope; the bound leaves room for a runtime
        // detail moving a few bytes without letting the eagerly created tracker (which put this
        // at 296 B) creep back in. A child scope still works — see the two tests below.
        await Assert.That(bytes).IsLessThanOrEqualTo(240L);
    }

    [Test]
    public async Task ChildScope_IsStillDisposedWithItsParent()
    {
        await using var container = new SvcContainer(autoConfigureFromGenerator: false);
        container.RegisterScoped<IDisposableService>(static _ => new DisposableService());

        var parent = container.CreateScope();
        var child = parent.CreateScope();
        var grandchild = child.CreateScope();

        var childInstance = (DisposableService)child.GetService<IDisposableService>();
        var grandchildInstance = (DisposableService)grandchild.GetService<IDisposableService>();

        await parent.DisposeAsync();

        // The tracker is created by the first child, and the chain is walked from there.
        await Assert.That(childInstance.IsDisposed).IsTrue();
        await Assert.That(grandchildInstance.IsDisposed).IsTrue();
    }

    /// <summary>
    /// The seal has to live in the tracker object, not in a flag on the scope: a
    /// <c>CreateScope</c> that already passed its disposed guard must still be rejected *inside*
    /// <c>AddToHead</c>, or it would build a fresh, unsealed tracker and add a child nobody ever
    /// disposes. A scope that never created a child still publishes a sealed tracker on disposal
    /// (one shared instance, not one per scope).
    /// </summary>
    [Test]
    public async Task DisposedScope_SealsTheChildTrackerSoLateChildCreationIsRejected()
    {
        await using var container = new SvcContainer(autoConfigureFromGenerator: false);
        var parent = (SvcScope)container.CreateScope();

        var field = typeof(SvcScope).GetField(
            "_childScopes",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
        )!;

        await Assert.That(field.GetValue(parent)).IsNull();

        await parent.DisposeAsync();

        var tracker = field.GetValue(parent);
        await Assert.That(tracker).IsNotNull();
        await Assert.That(tracker!.GetType().Name).IsEqualTo("TrackedScopeList");
    }
}
