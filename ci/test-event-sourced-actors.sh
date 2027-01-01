#!/usr/bin/env bash
# Run the shared tests for event-sourced durable actors with actors that oresnet compiled.
# LLVM is a checkout of atto-source.llvm at the commit in
# verification/fixtures/event-sourced-actor-v1/SOURCE. Needs Linux or macOS, clang, SQLite and
# Node 24. ORESNET may name a built oresnet.dll; otherwise it is built here.
#
# compare needs ATTO_LLVM, a built atto-llvm. power needs root.
set -euo pipefail
usage='usage: bash ci/test-event-sourced-actors.sh LLVM storage|syntax|service|compare|power'
[[ $# -eq 2 ]] || { echo "$usage" >&2; exit 2; }
llvm="$(cd "$1" && pwd -P)" part=$2
root="$(cd "$(dirname "$0")/.." && pwd -P)"
fixtures="$root/verification/fixtures/event-sourced-actor-v1"
for name in syntax.json bank_account.atto publishing_account.atto; do
  cmp "$fixtures/$name" "$llvm/tests/fixtures/event-sourced-actor-v1/$name"
done

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
if [[ -z "${ORESNET:-}" ]]; then
  dotnet build "$root/compiler/Ores.Net.Compiler" -c Release -o "$work/compiler" --nologo -v q
  ORESNET="$work/compiler/oresnet.dll"
fi
export ORESNET ATTO_ACTOR_OUTPUT=.o
# The tests start a compiler with these options.
cat >"$work/compiler.sh" <<SH
#!/usr/bin/env bash
[[ \$1 == --event-sourced-actor-v1 && \$3 == -o ]] || exit 2
exec bash "$root/scripts/build-event-sourced-actor.sh" "\$2" "\$4"
SH
chmod +x "$work/compiler.sh"

cd "$llvm"
case $part in
  storage) ATTO_LLVM="$work/compiler.sh" node --test tests/event_sourced_actor_v1.test.mjs ;;
  syntax) ATTO_LLVM="$work/compiler.sh" node --test tests/event_sourced_actor_v1_syntax.test.mjs ;;
  service) ATTO_LLVM="$work/compiler.sh" node --test tests/event_sourced_service_v1.test.mjs ;;
  power) ATTO_LLVM="$work/compiler.sh" node tests/event_sourced_service_v1_power_cut.mjs 40 ;;
  compare) ATTO_OTHER="$work/compiler.sh" node --test tests/event_sourced_two_compilers.test.mjs ;;
  *) echo "$usage" >&2; exit 2 ;;
esac
