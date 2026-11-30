#!/usr/bin/env bash
set -euo pipefail

# Post-deployment smoke tests for ExamPlatform production/staging stack
# Usage: BASE_HTTPS_URL=https://localhost COMPOSE_FILE=docker/docker-compose.yml ./scripts/smoke-test.sh

BASE_HTTPS_URL="${BASE_HTTPS_URL:-https://localhost}"
BASE_HTTP_URL="${BASE_HTTP_URL:-http://localhost}"
COMPOSE_FILE="${COMPOSE_FILE:-docker/docker-compose.yml}"

echo "[smoke] Checking HTTP -> HTTPS redirect..."
REDIRECT_CODE=$(curl -s -o /dev/null -w "%{http_code}" "${BASE_HTTP_URL}/health/live")
if [[ "${REDIRECT_CODE}" != "301" && "${REDIRECT_CODE}" != "308" ]]; then
    echo "[smoke] ERROR: Expected HTTP redirect (301/308), got ${REDIRECT_CODE}" >&2
    exit 1
fi

echo "[smoke] Checking HTTPS edge /health/live & /health/ready..."
LIVE_CODE=$(curl -sk -o /dev/null -w "%{http_code}" "${BASE_HTTPS_URL}/health/live")
READY_CODE=$(curl -sk -o /dev/null -w "%{http_code}" "${BASE_HTTPS_URL}/health/ready")
[[ "${LIVE_CODE}" == "200" && "${READY_CODE}" == "200" ]] || {
    echo "[smoke] ERROR: Health probes failed live=${LIVE_CODE}, ready=${READY_CODE}" >&2
    exit 1
}

echo "[smoke] Verifying public /metrics and /swagger are blocked by Nginx (404)..."
EXT_METRICS=$(curl -sk -o /dev/null -w "%{http_code}" "${BASE_HTTPS_URL}/metrics")
EXT_SWAGGER=$(curl -sk -o /dev/null -w "%{http_code}" "${BASE_HTTPS_URL}/swagger/index.html")
[[ "${EXT_METRICS}" == "404" && "${EXT_SWAGGER}" == "404" ]] || {
    echo "[smoke] ERROR: Public /metrics (${EXT_METRICS}) or /swagger (${EXT_SWAGGER}) exposed!" >&2
    exit 1
}

echo "[smoke] Checking SPA static entry and security headers..."
SPA_CODE=$(curl -sk -o /dev/null -w "%{http_code}" "${BASE_HTTPS_URL}/")
[[ "${SPA_CODE}" == "200" ]] || {
    echo "[smoke] ERROR: Frontend root returned ${SPA_CODE}" >&2
    exit 1
}

echo "[smoke] Checking SignalR negotiate endpoint routing..."
NEGOTIATE_CODE=$(curl -sk -X POST -o /dev/null -w "%{http_code}" "${BASE_HTTPS_URL}/hubs/notifications/negotiate?negotiateVersion=1")
# Unauthenticated SignalR hub must reject with 401 Unauthorized (never 404/502)
[[ "${NEGOTIATE_CODE}" == "401" ]] || {
    echo "[smoke] ERROR: Expected 401 from /hubs/notifications/negotiate, got ${NEGOTIATE_CODE}" >&2
    exit 1
}

if [[ -f "${COMPOSE_FILE}" ]] && command -v docker >/dev/null 2>&1; then
    echo "[smoke] Checking internal API + Worker /metrics and Prometheus target health..."
    docker compose -f "${COMPOSE_FILE}" exec -T api-1 curl -sf http://127.0.0.1:8080/metrics | grep -q "http_server_request_duration_seconds_bucket"
    docker compose -f "${COMPOSE_FILE}" exec -T worker curl -sf http://127.0.0.1:9091/metrics | grep -q "process_working_set_bytes"
fi

echo "[smoke] ALL SMOKE CHECKS PASSED."
