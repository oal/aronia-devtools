#!/usr/bin/env bash
# Runs the window's checks in parts, as many at once as there are processors, and fails when a part fails or a test is in none of them.
# Usage: scripts/window-checks.sh <the built test program> <a folder for the logs>
set -uo pipefail
program="${1:?}" logs="${2:?}"
mkdir -p "$logs"

parts=(
  "PlanChecks"
  "PushChecks PushShots"
  "PageChecks PageShots SyncChecks SyncShots"
  "BulkShots NewShots UploadShots"
  "EditShots OperationShots ChangesetShots"
  "UploadChecks DrawerChecks ChangesetChecks"
  "EditChecks BulkChecks NewChecks ReviewedChecks"
)
most=$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 4)

run() {
  local log=$1 filter=$2 names=() name
  shift 2
  for name in "$@"; do names+=("Aronia.DevTools.Checks.$name"); done
  "$program" --output Detailed --long-running 60 --xunit-diagnostics on --timeout 25m --no-progress --no-ansi "$filter" "${names[@]}" > "$logs/$log.log" 2>&1
  echo $? > "$logs/$log.exit"
}

for i in "${!parts[@]}" rest; do
  while [ "$(jobs -rp | wc -l)" -ge "$most" ]; do sleep 0.5; done
  if [ "$i" = rest ]; then run rest --filter-not-class ${parts[*]} & else run "$i" --filter-class ${parts[$i]} & fi
done
wait

failed=0 ran=0
for i in "${!parts[@]}" rest; do
  if [ "$(cat "$logs/$i.exit")" != 0 ]; then failed=1; echo "== part $i failed"; grep -vE '^(passed|skipped) ' "$logs/$i.log" | tail -n 400; fi
  count=$(tr -d '\r' < "$logs/$i.log" | awk '$1 == "total:" { print $2 }')
  ran=$((ran + ${count:-0}))
done
listed=$("$program" --list-tests --no-ansi | tr -d '\r' | grep -oE 'found [0-9]+ test' | grep -oE '[0-9]+' | tail -n 1)
echo "$ran tests ran, and there are $listed"
[ "$ran" = "$listed" ] || failed=1
exit $failed
