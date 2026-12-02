#!/usr/bin/env bash
set -euo pipefail

# End-to-End Phase 9 Repeatable Execution Orchestrator
# Runs:
#   1) 1,000 -> 3,000 -> 5,000 ramp exam lifecycle + SignalR WebSockets
#   2) Chaos: Kill api-1 mid-exam
#   3) Chaos: Pause/drop Redis briefly
#   4) Chaos: MongoDB Primary rs.stepDown()

COMPOSE_BASE="${COMPOSE_BASE:-docker/docker-compose.yml}"
COMPOSE_K6="${COMPOSE_K6:-docker/docker-compose.k6.yml}"
SCALE_PROFILE="${SCALE_PROFILE:-full-ramp}"

mkdir -p Tests/LoadTests/reports

echo "=== [Phase 9.1] Running k6 Load Test (profile=${SCALE_PROFILE}) ==="
docker compose -f "${COMPOSE_BASE}" -f "${COMPOSE_K6}" run --rm \
    -e SCALE_PROFILE="${SCALE_PROFILE}" \
    k6 run scenarios/full-exam-5k.js

echo "=== [Phase 9.2] Running Chaos Drill 1: Kill api-1 Mid-Exam ==="
bash Tests/LoadTests/chaos/chaos-kill-api.sh &
CHAOS_PID=$!
docker compose -f "${COMPOSE_BASE}" -f "${COMPOSE_K6}" run --rm \
    -e CHAOS_VUS="${CHAOS_VUS:-1000}" \
    -e CHAOS_DURATION=2m \
    k6 run chaos/chaos-exam-5k.js
wait "${CHAOS_PID}"

echo "=== [Phase 9.3] Running Chaos Drill 2: Temporary Redis Drop ==="
bash Tests/LoadTests/chaos/chaos-drop-redis.sh &
CHAOS_PID=$!
docker compose -f "${COMPOSE_BASE}" -f "${COMPOSE_K6}" run --rm \
    -e CHAOS_VUS="${CHAOS_VUS:-1000}" \
    -e CHAOS_DURATION=2m \
    k6 run chaos/chaos-exam-5k.js
wait "${CHAOS_PID}"

echo "=== [Phase 9.4] Running Chaos Drill 3: MongoDB Primary rs.stepDown() ==="
bash Tests/LoadTests/chaos/chaos-mongo-stepdown.sh &
CHAOS_PID=$!
docker compose -f "${COMPOSE_BASE}" -f "${COMPOSE_K6}" run --rm \
    -e CHAOS_VUS="${CHAOS_VUS:-1000}" \
    -e CHAOS_DURATION=2m \
    k6 run chaos/chaos-exam-5k.js
wait "${CHAOS_PID}"

echo "=== ALL PHASE 9 LOAD & CHAOS SCENARIOS COMPLETED ==="
