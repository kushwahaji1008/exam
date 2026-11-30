#!/usr/bin/env bash
set -euo pipefail

# Verified MongoDB Replica Set Oplog Restore Script
# Usage:
#   ./scripts/restore-mongo.sh /path/to/examplatform_mongo_20261130T120000Z.archive.gz --yes

if [[ $# -lt 2 || "${2:-}" != "--yes" ]]; then
    echo "Usage: $0 <archive.gz> --yes" >&2
    echo "Refusing destructive --drop restore without explicit --yes confirmation." >&2
    exit 1
fi

ARCHIVE_PATH="$1"
CONTAINER_MODE="${CONTAINER_MODE:-auto}"
COMPOSE_FILE="${COMPOSE_FILE:-docker/docker-compose.yml}"

if [[ ! -f "${ARCHIVE_PATH}" ]]; then
    echo "[restore-mongo] ERROR: Archive not found: ${ARCHIVE_PATH}" >&2
    exit 1
fi

if [[ -f "${ARCHIVE_PATH}.sha256" ]]; then
    echo "[restore-mongo] Verifying SHA-256 checksum..."
    (cd "$(dirname "${ARCHIVE_PATH}")" && sha256sum -c "$(basename "${ARCHIVE_PATH}").sha256")
else
    echo "[restore-mongo] WARNING: No .sha256 file found alongside ${ARCHIVE_PATH}; proceeding without checksum verify." >&2
fi

if [[ "${CONTAINER_MODE}" == "direct" ]] || { [[ "${CONTAINER_MODE}" == "auto" ]] && command -v mongorestore >/dev/null 2>&1; }; then
    : "${MONGO_URI:?MONGO_URI required for direct mongorestore}"
    mongorestore \
        --uri="${MONGO_URI}" \
        --drop \
        --oplogReplay \
        --gzip \
        --archive="${ARCHIVE_PATH}"
    mongosh "${MONGO_URI}" --quiet --eval 'printjson(db.adminCommand({ listDatabases: 1 }).databases.map(d => d.name))'
else
    : "${MONGO_ROOT_USER:?MONGO_ROOT_USER required in compose mode}"
    : "${MONGO_ROOT_PASSWORD:?MONGO_ROOT_PASSWORD required in compose mode}"
    local_uri="mongodb://${MONGO_ROOT_USER}:${MONGO_ROOT_PASSWORD}@mongo-1:27017,mongo-2:27017,mongo-3:27017/?replicaSet=rs0&authSource=admin"
    docker compose -f "${COMPOSE_FILE}" exec -T mongo-1 \
        mongorestore \
        --uri="${local_uri}" \
        --drop \
        --oplogReplay \
        --gzip \
        --archive < "${ARCHIVE_PATH}"
    docker compose -f "${COMPOSE_FILE}" exec -T mongo-1 \
        mongosh "${local_uri}" --quiet --eval 'printjson(db.adminCommand({ listDatabases: 1 }).databases.map(d => d.name))'
fi

echo "[restore-mongo] Restore & database verification completed."
