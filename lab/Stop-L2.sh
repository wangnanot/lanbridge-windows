#!/usr/bin/env bash
set -euo pipefail
for process in /proc/[0-9]*/cmdline; do
  if [[ -r "$process" ]] && tr '\0' ' ' < "$process" 2>/dev/null | grep -Fq 'bash /mnt/' &&
     tr '\0' ' ' < "$process" 2>/dev/null | grep -Fq '/lab/start-l2.sh '; then
    pid=$(basename "$(dirname "$process")")
    kill -TERM "$pid"
    exit 0
  fi
done
echo "Lab runner was not found." >&2
exit 1

