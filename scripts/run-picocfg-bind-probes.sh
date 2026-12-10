#!/usr/bin/env bash
# run-picocfg-bind-probes.sh - the two arms that make a PicoCfg bind patch decidable.
#
#   bash scripts/run-picocfg-bind-probes.sh gate    [CONFIG]   # default: Release
#   bash scripts/run-picocfg-bind-probes.sh claims  [CONFIG]
#
# The probe suite splits into two sets, and the split is the whole point:
#
#   gate    Regression probes: they assert behaviour that EXISTS on the commit under test.
#           They must be GREEN on the base commit, or they cannot distinguish "the patch
#           introduced a regression" from "the probe was written wrong". Run this on the
#           base commit first, then again with the patch applied - a red gate on the
#           patched arm is a regression, and the failing name says where.
#
#   claims  Improvement claims: they assert a behaviour or allocation the patch ADDS, so
#           they are red on the base commit BY CONSTRUCTION (measured on 6463254:
#           56 B per composed exact hit, 70512 B per miss on a 1000-key section, 376 B per
#           sectioned 4-member bind, and OverflowException out of TryParseEnum). They carry
#           [Explicit] so the gate can stay green on the base commit, and they are run here
#           by name: MTP excludes an explicit test unless it is named - a class-scoped
#           treenode filter (`/*/<asm>/<Class>/*`) does NOT include them.
#
# Nothing here reads a duration. Byte counts are deterministic per thread; this machine's
# cross-process timing noise (+-40%) makes any timing below ~15% meaningless as evidence.
#
# Exit: 0 = the arm is green, 1 = the arm is red, 2 = usage error.
set -uo pipefail

mode="${1:-}"
config="${2:-Release}"
case "$mode" in
    gate|claims) ;;
    *) echo "usage: $0 {gate|claims} [Debug|Release]" >&2; exit 2 ;;
esac

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root" || exit 2

PROJECTS=(
    PicoCfg.Tests PicoCfg.Gen.Tests PicoCfg.DI.Tests PicoCfg.Json.Tests
    PicoCfg.Yaml.Tests PicoCfg.Toml.Tests PicoCfg.Ini.Tests
)

# project|assembly|class|method  - the four claim probes, named one by one on purpose.
CLAIMS=(
    "PicoCfg.Tests|PicoCfg.Tests|BindMissAllocProbeTests|CompositeExactHit_AllocatesNothing"
    "PicoCfg.Tests|PicoCfg.Tests|BindMissAllocProbeTests|MissingMemberOnLargeSection_AllocatesNothing"
    "PicoCfg.Tests|PicoCfg.Tests|BindLookupCaseFallbackTests|TryParseEnum_TooWideNumeric_AnswersFalseInsteadOfThrowing"
    "PicoCfg.Gen.Tests|PicoCfg.Gen.Tests|BindPathAllocationProbeTests|SuccessfulSectionBind_ComposesOnePathPerMemberNotTwo"
)

failed=0

run_one() {
    local proj="$1"; shift
    local log rc
    log="$(mktemp)"
    dotnet test "PicoCfg/tests/$proj/$proj.csproj" -c "$config" --nologo "$@" >"$log" 2>&1
    rc=$?
    grep -E "^passed |^failed |^  total:|^  failed:|^  succeeded:|error |but (found|received)" "$log" || true
    [ "$rc" -eq 0 ] || { echo "   RED"; failed=1; }
    rm -f "$log"
}

if [ "$mode" = gate ]; then
    for p in "${PROJECTS[@]}"; do
        echo "== gate: $p"
        run_one "$p"
    done
else
    for entry in "${CLAIMS[@]}"; do
        IFS='|' read -r proj asm cls method <<< "$entry"
        echo "== claim: $cls.$method"
        run_one "$proj" --no-build --treenode-filter "/*/$asm/$cls/$method"
    done
fi

echo
if [ "$failed" -eq 0 ]; then echo "ARM GREEN ($mode, $config)"; exit 0; fi
echo "ARM RED ($mode, $config)"; exit 1
