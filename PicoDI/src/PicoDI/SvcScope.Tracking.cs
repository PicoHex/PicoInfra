namespace PicoDI;

public sealed partial class SvcScope
{
    /// <inheritdoc />
    public ISvcScope CreateScope()
    {
        DisposalGuards.ThrowIfDisposed(ref _disposed, nameof(SvcScope));

        var childScope = new SvcScope(_registrationCache, Owner);

        childScope.ParentScope = this;
        childScope.OwningContainer = OwningContainer;

        try
        {
            LazyInitializer
                .EnsureInitialized(ref _childScopes)
                .AddToHead(childScope, nameof(SvcScope));
        }
        catch (ObjectDisposedException)
        {
            // The parent was disposed between ThrowIfDisposed and AddToHead.
            // Dispose the orphaned child synchronously before rethrowing so it
            // does not leak. Using GetAwaiter().GetResult() (matching the
            // DisposeTrackedInstance pattern) ensures deterministic cleanup.
            try
            {
                childScope.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Owner.OnError?.Invoke(ex, "Error disposing orphaned child scope");
            }
            throw;
        }

        return childScope;
    }

    private void DetachFromParent()
    {
        var parent = ParentScope;
        if (parent != null)
        {
            parent.DetachChildScope(this);
            return;
        }

        OwningContainer?.DetachRootScope(this);
    }

    private void DetachChildScope(SvcScope child)
    {
        if (!ReferenceEquals(child.ParentScope, this))
            return;

        // Null means no child scope was ever created here, so there is nothing to unlink.
        _childScopes?.Remove(child);
    }

    private List<SvcScope> DetachAllChildScopes()
    {
        // Publish the shared sealed tracker when no child scope was ever created, then drain
        // whatever ended up in the field: a CreateScope racing this disposal either added its
        // child to a real tracker (drained here) or finds the sealed one and throws in AddToHead,
        // which is what gets its orphan disposed. See TrackedScopeList.Sealed.
        var tracker = Interlocked.CompareExchange(ref _childScopes, TrackedScopeList.Sealed, null)
            ?? TrackedScopeList.Sealed;

        return tracker.DrainAll();
    }
}
