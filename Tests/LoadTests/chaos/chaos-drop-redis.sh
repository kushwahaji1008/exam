#!/usr/bin/env bash
set -euo pipefail

# Chaos Drill 2: Pause/drop Redis briefly during an active exam (verifies graceful fallback to IMemoryCache/MongoDB)
COMPOSE_FILE="${COMPOSE_FILE:-docker/docker-compose.yml}"
OVERRIDE_FILE="${OVERRIDE_FILE:-docker/docker-compose.k6.yml}"
OUTAGE_SECONDS="${OUTAGE_SECONDS:-15}"

echo "[chaos-drop-redis] Sleeping 20s to build active exam load..."
sleep 20

echo "[chaos-drop-redis] Pausing Redis container for ${OUTAGE_SECONDS}s..."
docker compose -f "${COMPOSE_FILE}" -f "${OVERRIDE_FILE}" pause redis
sleep "${OUTAGE_SECONDS}"

echo "[chaos-drop-redis] Restoring Redis container..."
docker compose -f "${COMPOSE_FILE}" -f "${OVERRIDE_FILE}" unpause redis

echo "[chaos-drop-redis] Completed cleanly."
