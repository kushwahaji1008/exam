#!/bin/sh
set -eu

KEY_FILE="/tmp/rs-keyfile"
REPL_KEY="${MONGO_REPLICA_KEY:-}"

if [ -z "${REPL_KEY}" ]; then
    echo "[mongo-entrypoint] ERROR: MONGO_REPLICA_KEY must be provided." >&2
    exit 1
fi

printf '%s\n' "${REPL_KEY}" > "${KEY_FILE}"
chmod 400 "${KEY_FILE}"
chown mongodb:mongodb "${KEY_FILE}" 2>/dev/null || true

exec /usr/local/bin/docker-entrypoint.sh mongod \
    --replSet rs0 \
    --bind_ip_all \
    --keyFile "${KEY_FILE}" \
    --wiredTigerCacheSizeGB "${MONGO_WIREDTIGER_CACHE_GB:-0.5}"
