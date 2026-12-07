#!/usr/bin/env bash
# Play a named session (match, rematch, quit), then casual, ranked, and friend matches.
# Requires Docker. From the repo root: ./scripts/e2e.sh
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
code=0
docker compose -f docker-compose.test.yml up --build --abort-on-container-exit --exit-code-from runner || code=$?
docker compose -f docker-compose.test.yml down -v
exit "$code"
