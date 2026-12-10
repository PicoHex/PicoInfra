namespace PicoCfg;

/// <summary>
/// Tracks the published provider snapshot, its current one-shot change signal, and the optional version stamp
/// used as the provider's authoritative reload baseline before re-materializing source data.
/// </summary>
internal sealed class CfgProviderState
{
    private readonly Lock _syncRoot = new();
    private readonly Func<CfgChangeSignal> _changeSignalFactory;
    private readonly Func<IReadOnlyDictionary<string, string>, int, CfgSnapshot> _snapshotFactory;
    private bool _hasAcceptedVersionStamp;
    private object? _acceptedVersionStamp;
    private CfgSnapshot _snapshot = CfgSnapshot.Empty;
    private CfgChangeSignal _changeSignal;

    public CfgProviderState(
        Func<CfgChangeSignal> changeSignalFactory,
        Func<IReadOnlyDictionary<string, string>, int, CfgSnapshot> snapshotFactory
    )
    {
        ArgumentNullException.ThrowIfNull(changeSignalFactory);
        ArgumentNullException.ThrowIfNull(snapshotFactory);
        _changeSignalFactory = changeSignalFactory;
        _snapshotFactory = snapshotFactory;
        _changeSignal = _changeSignalFactory();
    }

    public ICfgSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public bool TryBeginReload(
        Func<object?>? versionStampFactory,
        CancellationToken ct,
        out object? candidateVersionStamp
    )
    {
        ct.ThrowIfCancellationRequested();
        candidateVersionStamp = null;

        if (versionStampFactory is not null)
        {
            candidateVersionStamp = versionStampFactory();
            if (IsAcceptedVersionStampUnchanged(candidateVersionStamp))
                return false;
        }

        ct.ThrowIfCancellationRequested();
        return true;
    }

    public bool PublishIfChanged(
        IReadOnlyDictionary<string, string> values,
        object? candidateVersionStamp
    )
    {
        CfgChangeSignal? changedSignal;
        lock (_syncRoot)
        {
            // A completed materialization attempt advances the authoritative baseline even when the visible
            // snapshot does not publish, so repeated equal stamps can skip later source work.
            _hasAcceptedVersionStamp = true;
            _acceptedVersionStamp = candidateVersionStamp;

            // Compare the values themselves first, and hash only once the answer is "publish".
            // The fingerprint is a full O(n) hash pass whose single use is the fast-mismatch
            // pre-check the snapshot overload of Equals performs; the deep comparison below is
            // authoritative anyway (it is what answers true). Computing it up front therefore
            // charged every UNCHANGED reload — the common case, and the one where no snapshot is
            // published and the hash is thrown away — an extra pass over every key, and made a
            // first build hash a value set it had already established was not equal to the empty
            // snapshot by count alone.
            if (ConfigDataComparer.Equals(_snapshot.Values, values))
                return false;

            Volatile.Write(
                ref _snapshot,
                _snapshotFactory(values, ConfigDataComparer.ComputeFingerprint(values))
            );
            changedSignal = _changeSignal;
            _changeSignal = _changeSignalFactory();
        }

        changedSignal.NotifyChanged();
        return true;
    }

    private bool IsAcceptedVersionStampUnchanged(object? candidateVersionStamp)
    {
        lock (_syncRoot)
            return _hasAcceptedVersionStamp && Equals(_acceptedVersionStamp, candidateVersionStamp);
    }
}
