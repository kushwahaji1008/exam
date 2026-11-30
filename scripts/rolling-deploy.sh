#!/usr/bin/env bash
set -euo pipefail

# Zero-downtime rolling update script across Worker, API Replica 1, API Replica 2, Frontend, and Nginx.
# Usage: ./scripts/rolling-deploy.sh [docker/docker-compose.yml] [docker/docker-compose.staging.yml]

COMPOSE_BASE="${1:-docker/docker-compose.yml}"
COMPOSE_OVERRIDE="${2:-}"

COMPOSE_ARGS=(-f "${COMPOSE_BASE}")
if [[ -n "${COMPOSE_OVERRIDE}" ]]; then
    COMPOSE_ARGS+=(-f "${COMPOSE_OVERRIDE}")
fi

echo "[deploy] Ensuring stateful data services (Mongo RS + Redis) are healthy..."
docker compose "${COMPOSE_ARGS[@]}" up -d mongo-1 mongo-2 mongo-3 redis
docker compose "${COMPOSE_ARGS[@]}" up -d --no-deps --wait worker

echo "[deploy] Rolling update api-1 (api-2 stays active serving requests)..."
docker compose "${COMPOSE_ARGS[@]}" up -d --no-deps --force-recreate --wait api-1

echo "[deploy] Rolling update api-2 (api-1 now serves active requests)..."
docker compose "${COMPOSE_ARGS[@]}" up -d --no-deps --force-recreate --wait api-2

echo "[deploy] Updating frontend & reloading Nginx..."
docker compose "${COMPOSE_ARGS[@]}" up -d --no-deps --force-recreate --wait frontend
docker compose "${COMPOSE_ARGS[@]}" up -d --no-deps nginx
docker compose "${COMPOSE_ARGS[@]}" exec -T nginx nginx -s reload || true

./scripts/smoke-test.sh
