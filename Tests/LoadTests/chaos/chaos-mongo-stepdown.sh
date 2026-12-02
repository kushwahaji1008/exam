#!/usr/bin/env bash
set -euo pipefail

# Chaos Drill 3: Trigger MongoDB Replica Set Primary rs.stepDown() during active exam load
COMPOSE_FILE="${COMPOSE_FILE:-docker/docker-compose.yml}"
OVERRIDE_FILE="${OVERRIDE_FILE:-docker/docker-compose.k6.yml}"

: "${MONGO_ROOT_USER:?MONGO_ROOT_USER must be set}"
: "${MONGO_ROOT_PASSWORD:?MONGO_ROOT_PASSWORD must be set}"

AUTH_URI="mongodb://${MONGO_ROOT_USER}:${MONGO_ROOT_PASSWORD}@mongo-1:27017,mongo-2:27017,mongo-3:27017/?replicaSet=rs0&authSource=admin"

echo "[chaos-mongo-stepdown] Sleeping 25s to build active exam write load..."
sleep 25

echo "[chaos-mongo-stepdown] Stepping down current PRIMARY for 30s..."
docker compose -f "${COMPOSE_FILE}" -f "${OVERRIDE_FILE}" exec -T mongo-1 \
    mongosh "${AUTH_URI}" --quiet --eval "rs.stepDown(30)" || true

sleep 10
echo "[chaos-mongo-stepdown] Checking Replica Set re-election status..."
docker compose -f "${COMPOSE_FILE}" -f "${OVERRIDE_FILE}" exec -T mongo-2 \
    mongosh "${AUTH_URI}" --quiet --eval "JSON.stringify(rs.status().members.map(m => ({ name: m.name, state: m.stateStr })))"

echo "[chaos-mongo-stepdown] Completed cleanly."
