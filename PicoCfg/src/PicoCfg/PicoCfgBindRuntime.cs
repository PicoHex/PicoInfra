namespace PicoCfg;

/// <summary>
/// Runtime infrastructure for source-generated PicoCfg.Gen binders.
/// Register, path composition, conversion errors, and registration storage
/// used by compile-time generated binding delegates.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static partial class CfgBindRuntime
{
    /// <summary>Version number used by the source generator to ensure generated code matches this runtime.</summary>
    public const int ContractVersion = 3;

    /// <summary>Registers source-generated binding delegates for <typeparamref name="T"/>.</summary>
    public static void Register<T>(
        int contractVersion,
        Func<ICfg, string?, T>? bind,
        PicoCfgGeneratedTryBindDelegate<T>? tryBind,
        PicoCfgGeneratedBindIntoDelegate<T>? bindInto
    )
    {
        PicoCfgBindRegistrationStore<T>.Registration = new PicoCfgBindRegistration<T>(
            contractVersion,
            bind,
            tryBind,
            bindInto
        );
    }

    /// <summary>Combines an optional section prefix with a property name into a configuration path.</summary>
    public static string CombinePath(string? section, string propertyName)
    {
        ArgumentException.ThrowIfNullOrEmpty(propertyName);
        return string.IsNullOrEmpty(section)
            ? propertyName
            : string.Concat(section, ":", propertyName);
    }

    /// <summary>
    /// Tries to get a configuration value by section + property name,
    /// with case-insensitive fallback.
    /// </summary>
    /// <remarks>
    /// Two-layer lookup:
    /// <list type="number">
    /// <item>
    /// <b>Fast path</b> — exact match via <see cref="ICfg.TryGetValue"/>.
    /// When <paramref name="cfg"/> is a snapshot or composed snapshot,
    /// this also triggers the built-in case-insensitive fallback in
    /// <see cref="CfgSnapshot"/> / <see cref="CfgSnapshotComposer"/>,
    /// so the lookup succeeds even for camelCase / PascalCase mismatches
    /// without reaching step 2.
    /// </item>
    /// <item>
    /// <b>Slow path</b> — case-insensitive scan of the section-scoped key
    /// set.  Only reached when <paramref name="cfg"/> is a non-snapshot
    /// <see cref="ICfg"/> implementation (e.g. inline dictionaries) that
    /// lacks the built-in fallback.  <see cref="PicoCfg.Extensions.CfgEnumerationExtensions.GetAll(ICfg)"/>
    /// uses <see cref="StringComparison.OrdinalIgnoreCase"/> to return
    /// matching keys regardless of casing.
    /// </item>
    /// </list>
    /// </remarks>
    public static bool TryGetValueIgnoreCase(
        ICfg cfg,
        string? section,
        string propertyName,
        out string? value
    )
    {
        // Layer 1: exact match + snapshot built-in case-insensitive fallback
        var path = CombinePath(section, propertyName);
        if (cfg.TryGetValue(path, out value))
            return true;

        // Layer 2 is for a CUSTOM ICfg whose own lookup is case-sensitive — the case the remarks
        // above describe. PicoCfg's own views already retry case-insensitively over the FULL key
        // inside layer 1 (CfgSnapshot's lazily built index, CompositeCfgSnapshot's per-provider
        // views, CfgSection's scoped scan), so for them layer 2 can only re-find what layer 1 just
        // refused. What it costs to try anyway is a scan of every key in the view — and, when a
        // section is in play, one filtered copy of the whole key set per miss. A missing optional
        // member on a 1000-key section therefore cost ~140 us and ~140 KB before this check
        // (measured; see PicoCfg/benchmarks), and nothing after it.
        if (HasBuiltInIgnoreCaseFallback(cfg))
        {
            value = null;
            return false;
        }

        // Layer 2: fallback for non-snapshot ICfg implementations
        var scope = string.IsNullOrEmpty(section) ? cfg : cfg.GetSection(section);
        foreach (var (key, val) in scope.GetAll())
        {
            if (string.Equals(key, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = val;
                return true;
            }
        }

        value = null;
        return false;
    }

    /// <summary>
    /// Whether <paramref name="cfg"/>'s own <see cref="ICfg.TryGetValue"/> already resolves a key
    /// whose casing differs, making <see cref="TryGetValueIgnoreCase"/>'s scan redundant.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A root is answered by the snapshot it currently publishes: a native
    /// <see cref="CfgSnapshot"/> or a composed <c>CompositeCfgSnapshot</c> retries case-insensitively,
    /// but a chained root publishes a <see cref="ChainedSnapshot"/>, whose target is an arbitrary
    /// <see cref="ICfg"/> — so that one keeps the scan.
    /// </para>
    /// <para>
    /// A <see cref="CfgSection"/> is NOT such a case by itself: a section inherits case-insensitivity
    /// from its parent, so whether it covers a casing mismatch has to be asked of the parent rather
    /// than assumed. Answering "yes" unconditionally skipped the only step that could resolve a
    /// section over a root, because <see cref="CfgSection"/>'s own fallback and layer 2 do not have
    /// the same reach — see <see cref="SectionResolvesCaseInsensitively"/>.
    /// </para>
    /// </remarks>
    private static bool HasBuiltInIgnoreCaseFallback(ICfg cfg) =>
        cfg switch
        {
            CfgSection section => SectionResolvesCaseInsensitively(section),
            CfgSnapshot => true,
            CfgSnapshotComposer.CompositeCfgSnapshot => true,
            IInternalCfgRootSnapshotAccessor rootAccessor => rootAccessor.CurrentSnapshot
                is CfgSnapshot
                    or CfgSnapshotComposer.CompositeCfgSnapshot,
            _ => false,
        };

    /// <summary>
    /// Whether a <see cref="CfgSection"/>'s own <see cref="ICfg.TryGetValue"/> already covers a key
    /// whose casing differs, so that layer 2's section-scoped scan would only re-find it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="CfgSection"/>'s own fallback is a relative-key scan over <c>TryGetAll(parent)</c>,
    /// and that helper answers only for a parent that is an <see cref="ICfgSnapshot"/> or another
    /// <see cref="CfgSection"/> — it returns <see langword="null"/> for a <see cref="CfgRoot"/>. That
    /// is narrower than layer 2, whose
    /// <see cref="PicoCfg.Extensions.CfgEnumerationExtensions.GetAll(ICfg)"/> also understands
    /// <see cref="IInternalCfgRootSnapshotAccessor"/>. That gap is the whole point:
    /// <c>root.GetSection("Sec")</c> is a section whose parent is a root, so layer 1 cannot scan a
    /// relative key AND layer 2 can — which is why skipping layer 2 for every section lost the
    /// case-mismatched key over a chained root, a custom snapshot and the JSON provider alike.
    /// </para>
    /// <para>
    /// So the section may only be short-circuited when its own lookup really is equivalent:
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// the chain bottoms out at an <see cref="ICfgSnapshot"/>, and the section's own scan runs over
    /// that snapshot's key set — the same set layer 2 would filter;
    /// </item>
    /// <item>
    /// the chain bottoms out at a root publishing a native/composed snapshot, whose lookup retries
    /// case-insensitively over the FULL key. That is equivalent to layer 2's prefix-strip-then-compare:
    /// the prefix has a fixed length, so two keys match ignoring case iff their remainders do.
    /// </item>
    /// </list>
    /// <para>
    /// Anything else — a root publishing a <see cref="ChainedSnapshot"/> or a custom
    /// <see cref="ICfgSnapshot"/>, or a foreign <see cref="ICfg"/> — keeps the scan, which is what the
    /// pre-change code did. Walking the chain allocates nothing and touches no key.
    /// </para>
    /// </remarks>
    private static bool SectionResolvesCaseInsensitively(CfgSection section)
    {
        // A nested section delegates through its parent section, so unwrap to the real parent first.
        var parent = section.Parent;
        while (parent is CfgSection outer)
            parent = outer.Parent;

        return parent is ICfgSnapshot || HasBuiltInIgnoreCaseFallback(parent);
    }

    /// <summary>Creates a <see cref="FormatException"/> describing a configuration value conversion failure.</summary>
    public static FormatException CreateConversionException(
        string path,
        string targetTypeDisplayName,
        string memberDisplayName
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(targetTypeDisplayName);
        ArgumentException.ThrowIfNullOrEmpty(memberDisplayName);

        return new FormatException(
            $"Configuration value at '{path}' could not be converted to '{targetTypeDisplayName}' for '{memberDisplayName}'."
        );
    }

    internal static PicoCfgBindRegistration<T> GetRequiredRegistration<T>(string operationName)
    {
        var registration = PicoCfgBindRegistrationStore<T>.Registration;
        if (registration is null)
            throw PicoCfgBindRegistrationException.CreateMissing(typeof(T), operationName);

        if (registration.ContractVersion != ContractVersion)
        {
            throw PicoCfgBindRegistrationException.CreateIncompatible(
                typeof(T),
                operationName,
                ContractVersion,
                registration.ContractVersion
            );
        }

        return registration;
    }

    private static class PicoCfgBindRegistrationStore<T>
    {
        public static volatile PicoCfgBindRegistration<T>? Registration;
    }
}
