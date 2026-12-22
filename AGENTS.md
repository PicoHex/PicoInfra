# Upstream: PicoSerDe `2026.20.*` — this repo floats, and reads the newest patch the feed offers

**Read the `picohex-picoserde` skill before adapting.** That skill is the usage source of truth: what the
API is, what each format carries, what is refused, and which target framework you get. This file only says
*what changed since you pinned* and *what it will do to you*.

## Where you are

**The declaration is `2026.20.*` and it floats**, so this file deliberately does not name a patch: naming one
made the header stale on every upstream patch (`2026.18.2` was true when it was written and false within a
day). To see what it resolves to right now:

```bash
grep -ohE '"PicoSerDe\.Core/[0-9.]+"' */src/*/obj/project.assets.json | sort -u
# -> "PicoSerDe.Core/2026.20.1"
```

Verified on `2026.20.1` (all five: PicoSerDe.Core / PicoJetson / PicoYaml / PicoIni / PicoToml):
`restore --force-evaluate --no-http-cache` clean, build 0 errors, **1233/0** across 13 test projects, no
source change required.

**A restore that quietly drops a package can also be the local HTTP cache.** After the mirror index
caught up with `picoserde.core 2026.20.1`, a plain `restore --force-evaluate` still dropped
`PicoSerDe.Core` from `PicoCfg.Yaml`/`PicoCfg.Toml` (build then failed CS0246 'PicoSerDe' not found) —
the cached *index* said 20.0. `--no-http-cache` fixed it; `dotnet nuget locals http-cache --clear` is the
persistent form. So the order is: `--force-evaluate` first for lock files, `--no-http-cache` second for
a stale index — and only then conclude the package is missing.

**`2026.20.1` turns on .NET 11 runtime async** for this repo too: `Directory.Build.props` carries
`<Features>runtime-async=on</Features>` (appended, never assigned). Measured: `PicoDI.AotVerify.exe`
2,134,528 -> 2,107,392 B, state machines PicoDI 25 -> 1 (the iterator), PicoLog 27 -> 1, PicoCfg 16 -> 0,
sync-completing `Publish` ~210 -> ~155 ns/op; a truly suspending await goes the other way (1.2-1.3 us ->
1.3-1.5 us, +42% B/op), and `async IAsyncEnumerable` iterators keep their state machines.

**`2026.20.0` is the capability rule** (the same ruling this repo applied in 2026.14.0): the streaming
reader is emitted only for a type something streams. `HasStreamingDelegate<T>()` now reads **false** for a
type nothing streams (call `DeserializeFromStreamAsync<T>` and it is true again); `[PicoSerializable]` is
unchanged. **This repo calls neither** (grep = 0), so the change is invisible here.

**`2026.19.0` is a bug-fix release, and one of the bugs was in the version this repo was running.**
`2026.18.3` made `TimeSpan` read out of the wire span by decoding into `stackalloc char[128]` **inline at the
call site** — and several call sites are per-element loops, so the buffer was allocated per element and never
released. Measured upstream on JSON: 5,800 elements fine, **6,000 = `Stack overflow`** (process-fatal,
uncatchable) on a perfectly legal `List<TimeSpan>`. **This repository has no `List<TimeSpan>`** (and no
`TimeSpan[]`), which is the only reason the 18.3 window was survivable here — checked, not assumed.

Also in 19.0: ~50 `Dictionary<string,T>` cells in TOML/YAML/INI whose value had no read arm emitted
**non-compiling** code (`CS1503`/`CS0029` into a `.g.cs`); they are now dropped with `PICOSERDE006`. This
repo is not in that set — its dictionary value kinds are `string`, `string`-nested and one `int`. And
`YamlOptions.MaxTokens` (default 100,000, unchanged) makes the YAML token budget adjustable; three
`YamlReader` constructors gained an optional `int maxTokens = 100000`, which is **source-compatible but
binary-breaking** — one call site here (`PicoCfg.Yaml/YamlFlattener.cs:68`), compiled from source, fine.

**Adapting meant changing the band and nothing else**: `2026.19.0` is outside `2026.18.*`, so the five
declarations moved to `2026.19.*`. A floating band does not cross a minor, the same way it does not cross an
`x`.

One restore note: the first `--force-evaluate` still resolved `2026.18.3` even though the mirror index already
listed `2026.19.0` — the local **HTTP cache** held the older index. `--force-evaluate --no-http-cache`
resolved it. That is a different failure from the mirror lag above, and the two are worth telling apart.

The sections below are the record of what the bump cost rather than a to-do list. They are kept because the
two silent defects are worth finding by grep, and because "what `2026.13.x` did differently" is the question
a bisect asks.

## Two defects you may already be exposed to

Both were **silent** — no exception, no diagnostic, a value simply was not there. Both are fixed on the
current pin, so nothing here is being lost *now*; the risk that remains is in data already written while an
affected version was in use.

1. **An `object?` member never reached the wire** (`2026.14.0`). JSON threw
   `Cannot close object: property name was written with no value`; MessagePack and INI returned `null` on
   read while the other side held a value. Fixed by routing the member position through the any-value chain.
2. **A polymorphic type reached as a *member* lost its discriminator and its derived members**
   (`2026.16.0`). TOML, YAML and MessagePack wrote `{Id:3}` with no `$type` and deserialised it back as the
   **base** type. JSON was correct, and MessagePack was correct for list *elements* — which is why this one
   survived so long. Documents written before the fix cannot be recovered: re-serialise from the objects you
   still hold.

## Behaviour changes that surface the moment you bump

These throw where `2026.13.*` accepted (all now enforced, and the suite passes on them). Each names its clause, so a failing document can be checked against
the standard rather than against us.

| Release | Now refused | Arbiter |
|---|---|---|
| `2026.15.0` | TOML duplicate key (`A = 1` twice) | TOML 1.0 section Keys; `tomllib` refuses |
| `2026.15.0` | YAML tab used as indentation | YAML 1.2 section 6.1; PyYAML refuses |
| `2026.15.0` | YAML unterminated quoted scalar (`A: "oops`) | YAML 1.2 section 7.3.1; PyYAML refuses |
| `2026.15.0` | YAML unknown escape (`A: "x\qy"`) | YAML 1.2 section 5.7; the JSON path always refused `\q` |
| `2026.16.0` | Streaming trailing data (`{"N":1} 7`) | the two paths share semantics; the byte path refused it |
| `2026.16.0` | DOM negative index (`RootElement[-1]`) | it silently returned element 0 |
| `2026.17.0` | TOML table header repeated where the spec forbids it | TOML 1.0 sections Table / Array of Tables / Inline Table |
| `2026.17.0` | YAML unknown or application tag | YAML 1.2 sections 6.7-6.9; PyYAML raises |

**`2026.17.0` also starts *applying* YAML tags** (`!!str`, `!!int`, `!!float`, `!!bool`, `!!null`), which
`2026.13.*` silently dropped — a document that relied on `!!str 1` meaning the number `1` now yields `"1"`.

## What is new that you did not have

- **`RegisterCustom<T>` for TOML, YAML and INI** (`2026.17.0`, nine new public members). JSON and MessagePack
  had it all along; the other three had only `Register`. Each format now consults the registry in the
  **member**, **element** and **dictionary-value** positions.
- **One target framework, and as of `2026.18.0` strictly one**: upstream removed its `net10.0` asset, so the
  packages ship `lib/net11.0/` alone and a `net10.0` project gets `NU1202`. This repo had already
  single-targeted its 20 shipped packages to `net11.0`, so the removal cost nothing here. The five source
  generators stay `netstandard2.0` — they are analyzers, and an analyzer has to stay loadable by every SDK
  (that is a loader constraint, not a framework you can target).

## This machine's NuGet path, and the one failure it fakes

`api.nuget.org` **302-redirects to `nuget.azure.cn`** here, and that mirror's index lags the real CDN by hours
to days. The symptom looks exactly like a broken version, and it is not:

```text
error NU1102: Unable to find package PicoSerDe.Core with version (>= 2026.18.2)
  - Found 77 version(s) in nuget.org [ Nearest version: 2026.18.0 ]
```

`Nearest version` equal to your current pin, plus a fresh release that nuget.org's *web page* clearly lists,
means the index is behind — not that the package is missing.

**Check it in two commands** rather than by reasoning about floating vs exact:

```bash
curl -s https://nuget.azure.cn/v3-flatcontainer/<id>/index.json | python -c "import sys,json;v=json.load(sys.stdin)['versions'];print(len(v),v[-3:])"
curl -s -o /dev/null -w '%{http_code}
' https://globalcdn.nuget.org/packages/<id>.<version>.nupkg
```

If the CDN answers `200` while the index does not list the version, the mirror is lagging: **wait for the next
sync** (it does catch up — 77 versions ending `2026.18.0` became 79 ending `2026.18.2` within a day), or pin
the exact version you want, which resolves without the index having to offer it — but as a **temporary local
unblock only**: R1 in `scripts/check-dependency-policy.sh` requires first-party declarations to float, so an
exact pin does not survive CI. Float `2026.18.*` and wait for the mirror if the version is legitimately new.

**What does not help:** `--no-http-cache`, `dotnet nuget locals --clear`, or adding a source. The redirect
happens below NuGet. Clearing the cache only costs you a full re-download.

**What the failure is not:** a defect in floating versions. `2026.18.*` floated to `2026.18.2` on a clean
project the same day this repo could not see it, and floats correctly again now that the mirror synced.

## Lock files fake a missing package a second time

`Directory.Build.props` turns on `RestorePackagesWithLockFile` for the project-reference graph, so ~58
`packages.lock.json` files sit beside the projects — **gitignored, so they never appear in `git status`**. After
a central version bump they still describe the *old* graph, and NuGet reports it as a missing package:

```text
error NU1403: Package content hash validation failed for PicoSerDe.Core.2026.18.0.
```

Reproduced here: with a lock file pinned to `2026.18.0` and the centre floating to `2026.18.2`, that is what a
plain `--force --no-cache` restore answers. **A second shape was reported by PicoNode and is worse** — a
`NU1102` that denies the existence of a version it lists in the same breath:

```text
error NU1102: Unable to find package PicoDI with version (>= 2026.11.5)
  - Found 2 version(s) in picohex-local [ Nearest version: 2026.11.5 ]
```

Their shape is quoted here as reported, not as reproduced: the local feed that produced it (`picohex-local`)
does not exist in this repository. Both come from the same cause.

**`dotnet restore --force-evaluate` is the only flag that rewrites them.** `--force` and `--no-cache` re-evaluate
the *inputs* and leave the lock files alone — measured: with a lock file pinned to `2026.18.0` and the centre
floating to `2026.18.2`, `--force --no-cache` fails with `NU1403` and `--force-evaluate` succeeds and rewrites
the file to `2026.18.2`.

**Diagnostic order after a bump, so the two failures are not confused:**

1. `dotnet restore --force-evaluate` first. Cheap, and it removes the lock-file class entirely.
2. Only if it still fails, suspect the package: CDN `200` + `azuresearch-usnc` latest, as above.
3. Never conclude "not published" from a restore that has not been through step 1 — that mistake was made twice
   downstream, once by this repository's own messaging.

## A second run proves nothing: clean publish, then measure

`dotnet publish` that finds everything up to date **does not re-run ILC**. So a warning that appeared once
and not on the second run was not stale — the analysis simply did not happen. Reported by PicoNode after
they twice dismissed a real `IL3050` as artefact, while CI reproduced it on five fresh runners.

**A clean publish is the only measurement.** Delete `bin/` and `obj/` before believing a zero.

The same shape has now bitten three times in this repository's own work, each time as "the right number
read at the wrong place":

| What was read | Why it lied |
|---|---|
| a second `dotnet publish` | up-to-date, so ILC never analysed |
| files under `-p:CompilerGeneratedFilesOutputPath` | a global `-p:` reaches project references, so a dependency's output lands in the same directory — the file is real and generated, just not by the project you assumed (PicoActor) |
| a lock file pinned to the old graph | `--force --no-cache` re-evaluates inputs and leaves lock files alone, so the failure reads as a missing package |

**A gate that cannot fail is not a gate.** The AOT gate here published a class library from `e633e60`
(2026-05-11) until `2026.11.6` — seven months — and a library has no entry point, so ILC analysed nothing
and the step was green through a released `IL3050` regression. It now publishes `PicoDI.AotVerify`, an
executable.

**Publishing the right thing was still not enough.** `dotnet publish` exits `0` while reporting IL warnings, so
the first version of this gate printed three `IL3050` and passed — reported by PicoActor, who found the same
shape in their own gate. Both gates now pass `-p:WarningsAsErrors=IL3050%3BIL3053`, measured: without the
suppressions publish returns `1`, with them `0` and the executable exits `0`.

**Which code you see depends on where you stand.** A consumer's default publish reports the aggregate
`IL3053: Assembly 'PicoDI' produced AOT analysis warnings`, not `IL3050` — `IL3050` appears only with
`-p:TrimmerSingleWarn=false`. Grepping a consumer log for `IL3050` and finding nothing does not mean the
assembly was clean; it means the detail was collapsed.

## AOT size: the dehydrate switch is the one that matters, and it needs a preference

On Windows ILC passes `--dehydrate` **only** when `OptimizationPreference=Size` (or when the dehydrate
switch is forced on explicitly). The condition in `Microsoft.NETCore.Native.targets:267` reads: `$(_targetOS)
!= 'win'`, or `OptimizationPreference == 'Size'`, or `IlcDehydrate == 'true'`. The Speed default therefore
keeps frozen objects **hydrated** — resident
data plus a resident relocation table — and that is where the megabytes are, not in the optimiser level.

Measured here (win-x64, clean publish, one variable changed):

| Binary | Speed | Size | delta |
|---|---:|---:|---:|
| `PicoDI.AotVerify.exe` | 2,134,528 | **1,906,688** | **-10.7%** |
| `PicoDI.Sample.exe` | 2,351,616 | **1,956,352** | **-16.8%** |

Verified in the generated `.ilc.rsp`: Speed carries neither the dehydrate switch nor the Size optimiser
flag; Size carries both. The Size binaries still run (`PicoDI AOT verification: ok`, and the sample reaches
its final line). Reported by PicoAgent, who found the same missing switch in their own targets and measured
-3.4 MB there.

The tier is `aggressive`, which covers **samples and benchmarks only** — `minimal` (tests, `AotVerify`) is
deliberately left on the default, and the gate binary staying at 2,134,528 B is the check that the change
stayed scoped. Two things that look like costs and are not:

- **Benchmarks are unaffected.** They measure JIT (`dotnet run -c Release`, with `PublishAotOnRun` false
  locally), and `OptimizationPreference` is consumed only by the ILC targets.
- **Nothing that ships is affected.** No packable project is an `Exe` (checked: 0 of 20), and the
  `aggressive` tier does not reach them anyway.

The property carries a `Condition` (`== ''`) so a command line `-p:OptimizationPreference=Speed` or a
csproj-level override still wins. PicoAgent's first version was bare and had no way to override it from a
project file.

**The trap that fell twice, once in each repository:** the XML comment explaining the switch cannot spell
it with leading dashes. `--dehydrate` inside `<!-- ... -->` is an XML comment containing `--`, which is
illegal — MSBuild fails the whole `Directory.Build.targets` with `MSB4024`, and since that file is imported
by every project, **one comment breaks the entire solution build**. Write "the dehydrate switch" in prose.

## Generate by capability, not by shape

The rule: **collect types the way you already do, and generate only the code the capability that
type actually uses requires.** A type that never streams does not need stream code generated for it;
the same holds for every generator here.

**Which of the five is shape-driven today** — audited, not guessed:

| Generator | Trigger | Verdict |
|---|---|---|
| `PicoMediator.Gen` | event inheritance chain (shape) | **only one that can be cut** — the base-typed publish bridge |
| `PicoCfg.Gen` | `Bind<T>`/`TryBind<T>` call sites | already usage-driven (`BindOperation` flags) |
| `PicoDI.Gen` | `Register*`/`GetService` call sites | already usage-driven; typed resolvers already pruned to `referencedResolvers` |
| `PicoLog.Gen` | `[PicoLogMessage]` on a method | already usage-driven (attribute) |
| `PicoAop.Gen` | `InterceptBy`/`AddInterceptor` call sites | already usage-driven |

**The bridge cannot be pruned by inference, and that is the important part.** A base-typed publish
can come from an assembly this compilation cannot see, so "no local call site publishes this through
a base" does not mean "nothing does". Cutting on that inference is a silently dropped event, not a
build error. It is therefore an explicit **opt-out**: `[PicoMediatorHandlerOnly]` (a subclass of
`[PicoMediatorGenerated]`) removes the bridge; the parent and the unmarked default both mean all
capabilities. Measured on the sample: the two bridges cost 8,180 B of the win-x64 AOT image, and
opting out took the image 1,813,504 → 1,805,824. A `PMGEN003` warning names a base-typed publish of
an opted-out type where the generator can see it — which does not cover a cross-assembly publish, and
that gap is why the attribute is an opt-out.

Ruling from the owner, applied the same way across the four repos: (1) when several discoveries of one
type disagree, take the **union** of capabilities and add a compile-time diagnostic rather than
letting the last one win; (2) an **attribute subclass** names one capability and the **parent means
everything**; (3) an attribute that declares `AttributeTargets.Assembly` must actually be read off
the assembly symbol, not only off type declarations — `[assembly: PicoMediatorHandlerOnly]` is covered
by a test here, because a rule the pipeline cannot see silently does nothing.

## What to do

1. **Read the skill first** — `picohex-picoserde`. It is organised by what a caller needs (supported types,
   per-format limits, what throws, TFM choice), not by release.
2. **The bump is done** (`2026.18.*`, floating, in `ece5b80`) — this step is the record of what it cost: the eight
   refusals above were the only failures, and each failing document was checked against its clause. Every one
   of them was invalid input.
3. **Re-check any workaround you wrote against `2026.13.*`.** Two PicoCfg workarounds were recorded upstream as
   removable once the YAML depth handling and the `ObjectStart` convention changed; the current behaviour is
   the standard's.
4. **After bumping, re-serialise anything that went through the two defects above** — a document written by
   `2026.13.*` that carried a polymorphic member is missing the discriminator for good.

*Written by PicoSerDe when it reached `2026.17.0`, as a handoff message; adopted as this repository's
`AGENTS.md` and kept up to date since (the current pin is the header's). It sat untracked for two bumps before
that, which is why the pin it names went stale — a file nobody commits is a file nobody greps.*
