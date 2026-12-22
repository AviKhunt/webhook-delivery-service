#!/usr/bin/env bash
# Starts Hookline with pretend customers, or runs the load test:
#   scripts/demo.sh
#   scripts/demo.sh load --events 5000
set -euo pipefail
cd "$(dirname "$0")/.."

compose=(docker compose -f compose.yaml -f compose.demo.yaml)
scripts/init-env.sh

if [[ "${1:-}" == "load" ]]; then
  # The load test measures the service, so the per-tenant rate limit has to be out of the way.
  export RATE_LIMIT=1000000
  "${compose[@]}" up --build --detach --wait api worker
  "${compose[@]}" stop simulator
  exec "${compose[@]}" run --rm --use-aliases --no-deps simulator "$@"
fi

"${compose[@]}" up --build --detach --wait api worker simulator
echo
for _ in {1..20}; do
  key=$("${compose[@]}" logs --no-log-prefix simulator | sed -n 's/^API key: *//p' | tail -1)
  if [[ -n "$key" ]]; then
    echo "Dashboard: http://localhost:${HOOKLINE_PORT:-8080}"
    echo "API key:   $key"
    exit 0
  fi
  sleep 0.5
done
echo "The simulator has not printed an API key yet. Try: docker compose logs simulator" >&2
exit 1
