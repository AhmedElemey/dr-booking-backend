#!/usr/bin/env bash
# Proves the dump-age guard turns red on a stale dump and green on a fresh one, and refuses bad input.
# Run by CI on every change, so the guard cannot quietly stop guarding.
set -uo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
guard="$here/dump-age-guard.sh"
now="2026-12-10T12:00:00Z"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

failures=0
checks=0

# run <expected exit> <arguments...>
run() {
  local expected="$1"
  shift
  local got
  bash "$guard" "$@" >"$tmp/out" 2>&1
  got=$?
  checks=$((checks + 1))
  if [ "$got" -eq "$expected" ]; then
    printf 'ok   exit %s  %s\n' "$got" "$*"
  else
    failures=$((failures + 1))
    printf 'FAIL expected exit %s, got %s  %s\n' "$expected" "$got" "$*"
    sed 's/^/     /' "$tmp/out"
  fi
}

# Fresh: a dump from an hour ago.
run 0 --last-modified 2026-12-10T11:00:00Z --max-age-hours 24 --now "$now"

# Stale: a dump from 30 hours ago, the state a skipped scheduled run leaves behind.
run 1 --last-modified 2026-12-09T06:00:00Z --max-age-hours 24 --now "$now"

# Exactly at the limit is still inside it.
run 0 --last-modified 2026-12-09T12:00:00Z --max-age-hours 24 --now "$now"

# One minute past the limit is not.
run 1 --last-modified 2026-12-09T11:59:00Z --max-age-hours 24 --now "$now"

# The message has to name the age and the limit, or nobody can act on the red run.
bash "$guard" --last-modified 2026-12-09T06:00:00Z --max-age-hours 24 --now "$now" >"$tmp/msg" 2>&1 || true
checks=$((checks + 1))
if grep -q '30h 0m' "$tmp/msg" && grep -q '24h limit' "$tmp/msg"; then
  printf 'ok   the failure names the age and the limit\n'
else
  failures=$((failures + 1))
  printf 'FAIL the failure message does not name the age and the limit\n'
  sed 's/^/     /' "$tmp/msg"
fi

# A timestamp in the future is a clock disagreement, not a stale backup.
run 0 --last-modified 2026-12-10T13:00:00Z --max-age-hours 24 --now "$now"

# Bad input is refused, never read as fresh.
run 2 --max-age-hours 24 --now "$now"
run 2 --last-modified 2026-12-09T06:00:00Z --max-age-hours "" --now "$now"
run 2 --last-modified 2026-12-09T06:00:00Z --max-age-hours 24 --now "not-a-date"
run 2 --last-modified "not-a-date" --max-age-hours 24 --now "$now"

printf '\n%d checks, %d failed\n' "$checks" "$failures"
[ "$failures" -eq 0 ]
