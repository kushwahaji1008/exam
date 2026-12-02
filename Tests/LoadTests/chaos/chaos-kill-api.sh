#!/usr/bin/env bash
set -euo pipefail

# Chaos Drill 1: Kill 1 API container mid-exam while api-2 & Nginx keep serving students
COMPOSE_FILE="${COMPOSE_FILE:-docker/docker-compose.yml}"
OVERRIDE_FILE="${OVERRIDE_FILE:-docker/docker-compose.k6.yml}"

echo "[chaos-kill-api] Sleeping 20s to let virtual students enter active autosave phase..."
sleep 20

echo "[chaos-kill-api] Terminating api-1 abruptly (SIGKILL)..."
docker compose -f "${COMPOSE_FILE}" -f "${OVERRIDE_FILE}" kill api-1

sleep 5
echo "[chaos-kill-api] Bringing api-1 back up and waiting for /health/ready..."
docker compose -f "${COMPOSE_FILE}" -f "${OVERRIDE_FILE}" up -d --wait api-1

echo "[chaos-kill-api] Completed cleanly."
