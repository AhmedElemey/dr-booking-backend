#!/usr/bin/env bash
# Fails when the newest stored database dump is older than a stated age.
#
# Why this exists: the backup is a scheduled GitHub workflow, and GitHub delays scheduled runs on a
# quiet repository. This workflow's 02:00 UTC slot has landed anywhere from 10:10 to 14:37 UTC, and a
# run can be skipped entirely. A skipped run used to leave yesterday's dump in place with every run
# green, which reads as "the backup is fine". This guard turns that state red instead.
#
# Usage: dump-age-guard.sh --last-modified <ISO-8601 timestamp> --max-age-hours <hours> [--now <ISO-8601 timestamp>]
# Exit codes: 0 fresh enough, 1 older than the limit, 2 bad input.
set -euo pipefail

usage() { echo "usage: $0 --last-modified <ISO-8601> --max-age-hours <hours> [--now <ISO-8601>]" >&2; }

last_modified=""
max_age_hours=""
now=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    --last-modified) last_modified="${2:-}"; shift 2 ;;
    --max-age-hours) max_age_hours="${2:-}"; shift 2 ;;
    --now) now="${2:-}"; shift 2 ;;
    -h | --help) usage; exit 0 ;;
    *) echo "error: unknown argument: $1" >&2; usage; exit 2 ;;
  esac
done

[ -n "$last_modified" ] || { echo "error: --last-modified is required" >&2; usage; exit 2; }
case "$max_age_hours" in
  '' | *[!0-9]*) echo "error: --max-age-hours must be a whole number of hours" >&2; exit 2 ;;
esac

to_epoch() { date -u -d "$1" +%s 2>/dev/null; }

last_epoch="$(to_epoch "$last_modified" || true)"
[ -n "$last_epoch" ] || { echo "error: cannot read --last-modified as a timestamp: $last_modified" >&2; exit 2; }

if [ -n "$now" ]; then
  now_epoch="$(to_epoch "$now" || true)"
  [ -n "$now_epoch" ] || { echo "error: cannot read --now as a timestamp: $now" >&2; exit 2; }
else
  now_epoch="$(date -u +%s)"
fi

age_s=$((now_epoch - last_epoch))
# A timestamp in the future is a clock disagreement, not a stale backup: treat it as fresh.
[ "$age_s" -lt 0 ] && age_s=0
limit_s=$((max_age_hours * 3600))
age_h=$((age_s / 3600))
age_m=$(((age_s % 3600) / 60))

if [ "$age_s" -gt "$limit_s" ]; then
  echo "::error::The newest stored dump is ${age_h}h ${age_m}m old, past the ${max_age_hours}h limit. A scheduled backup run was skipped or badly delayed, so the freshest copy is stale."
  echo "Newest dump: $last_modified. Age: ${age_h}h ${age_m}m. Limit: ${max_age_hours}h."
  exit 1
fi

echo "Newest stored dump is ${age_h}h ${age_m}m old, inside the ${max_age_hours}h limit."
exit 0
