#!/usr/bin/env bash
# Runs the window's checks in parts beside each other, and fails when a part fails or a test is in none of them.
# Usage: scripts/window-checks.sh <the built test program> <a folder for the logs>
set -uo pipefail
program="${1:?}" logs="${2:?}"
mkdir -p "$logs"

plans=(PlanChecks PushChecks PushShots PageChecks PageShots SyncChecks SyncShots)
shots=(Shots BulkShots NewShots UploadShots EditShots OperationShots ChangesetShots UploadChecks DrawerChecks)
options=(--output Detailed --long-running 60 --xunit-diagnostics on --timeout 25m --no-progress --no-ansi)

names() { for name in "$@"; do echo "Aronia.DevTools.Checks.$name"; done; }
"$program" "${options[@]}" --filter-class $(names "${plans[@]}") > "$logs/plans.log" 2>&1 & first=$!
"$program" "${options[@]}" --filter-class $(names "${shots[@]}") > "$logs/shots.log" 2>&1 & second=$!
"$program" "${options[@]}" --filter-not-class $(names "${plans[@]}" "${shots[@]}") > "$logs/rest.log" 2>&1 & third=$!

failed=0
for part in "plans $first" "shots $second" "rest $third"; do
  wait "${part#* }" || { failed=1; echo "== ${part% *} failed"; grep -vE '^(passed|skipped) ' "$logs/${part% *}.log" | tail -n 400; }
done
ran=$(cat "$logs"/{plans,shots,rest}.log | tr -d '\r' | awk '$1 == "total:" { sum += $2 } END { print sum + 0 }')
listed=$("$program" --list-tests --no-ansi | tr -d '\r' | grep -oE 'found [0-9]+ test' | grep -oE '[0-9]+' | tail -n 1)
echo "$ran tests ran, and there are $listed"
[ "$ran" = "$listed" ] || failed=1
exit $failed
