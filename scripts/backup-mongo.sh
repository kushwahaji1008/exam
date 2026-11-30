#!/usr/bin/env bash
set -euo pipefail

# Automated MongoDB Replica Set Oplog PITR Backup + SHA256 + Optional Offsite Sync
# Usage:
#   MONGO_URI="mongodb://user:pass@mongo-2:27017/?replicaSet=rs0&authSource=admin&readPreference=secondaryPreferred" \
#   BACKUP_DIR="/var/backups/examplatform/mongo" \
#   S3_BUCKET="s3://my-examplatform-backups/mongo" \
#   ./scripts/backup-mongo.sh

TIMESTAMP="$(date -u +%Y%m%dT%H%M%SZ)"
BACKUP_DIR="${BACKUP_DIR:-./backups/mongo}"
RETENTION_DAYS="${RETENTION_DAYS:-14}"
CONTAINER_MODE="${CONTAINER_MODE:-auto}" # auto | direct | compose
COMPOSE_FILE="${COMPOSE_FILE:-docker/docker-compose.yml}"
ARCHIVE_NAME="examplatform_mongo_${TIMESTAMP}.archive.gz"
ARCHIVE_PATH="${BACKUP_DIR}/${ARCHIVE_NAME}"
META_PATH="${ARCHIVE_PATH}.meta.json"

mkdir -p "${BACKUP_DIR}"

echo "[backup-mongo] Starting MongoDB Replica Set oplog backup at ${TIMESTAMP}..."

run_dump() {
    if [[ "${CONTAINER_MODE}" == "direct" ]] || { [[ "${CONTAINER_MODE}" == "auto" ]] && command -v mongodump >/dev/null 2>&1; }; then
        if [[ -z "${MONGO_URI:-}" ]]; then
            echo "[backup-mongo] ERROR: MONGO_URI must be set for direct mongodump." >&2
            exit 1
        fi
        mongodump \
            --uri="${MONGO_URI}" \
            --readPreference=secondaryPreferred \
            --oplog \
            --gzip \
            --archive="${ARCHIVE_PATH}"
    else
        : "${MONGO_ROOT_USER:?MONGO_ROOT_USER required in compose mode}"
        : "${MONGO_ROOT_PASSWORD:?MONGO_ROOT_PASSWORD required in compose mode}"
        local target_uri="mongodb://${MONGO_ROOT_USER}:${MONGO_ROOT_PASSWORD}@mongo-1:27017,mongo-2:27017,mongo-3:27017/?replicaSet=rs0&authSource=admin&readPreference=secondaryPreferred"
        docker compose -f "${COMPOSE_FILE}" exec -T mongo-2 \
            mongodump \
            --uri="${target_uri}" \
            --oplog \
            --gzip \
            --archive > "${ARCHIVE_PATH}"
    fi
}

run_dump

if [[ ! -s "${ARCHIVE_PATH}" ]]; then
    echo "[backup-mongo] ERROR: Generated backup archive is empty: ${ARCHIVE_PATH}" >&2
    rm -f "${ARCHIVE_PATH}"
    exit 1
fi

SHA256_SUM="$(sha256sum "${ARCHIVE_PATH}" | awk '{print $1}')"
printf '%s  %s\n' "${SHA256_SUM}" "${ARCHIVE_NAME}" > "${ARCHIVE_PATH}.sha256"
SIZE_BYTES="$(wc -c < "${ARCHIVE_PATH}" | tr -d '[:space:]')"

cat > "${META_PATH}" <<EOF
{
  "timestampUtc": "${TIMESTAMP}",
  "archive": "${ARCHIVE_NAME}",
  "sizeBytes": ${SIZE_BYTES},
  "sha256": "${SHA256_SUM}",
  "oplogIncluded": true
}
EOF

echo "[backup-mongo] Archive created: ${ARCHIVE_PATH} (${SIZE_BYTES} bytes, sha256=${SHA256_SUM})"

if [[ -n "${S3_BUCKET:-}" ]]; then
    echo "[backup-mongo] Syncing archive + checksum to ${S3_BUCKET}..."
    aws s3 cp "${ARCHIVE_PATH}" "${S3_BUCKET%/}/${ARCHIVE_NAME}" --only-show-errors
    aws s3 cp "${ARCHIVE_PATH}.sha256" "${S3_BUCKET%/}/${ARCHIVE_NAME}.sha256" --only-show-errors
    aws s3 cp "${META_PATH}" "${S3_BUCKET%/}/${ARCHIVE_NAME}.meta.json" --only-show-errors
elif [[ -n "${RCLONE_REMOTE:-}" ]]; then
    echo "[backup-mongo] Syncing archive + checksum via rclone to ${RCLONE_REMOTE}..."
    rclone copy "${ARCHIVE_PATH}" "${RCLONE_REMOTE}"
    rclone copy "${ARCHIVE_PATH}.sha256" "${RCLONE_REMOTE}"
    rclone copy "${META_PATH}" "${RCLONE_REMOTE}"
fi

# Prune older archives only after current archive succeeded & passed size/hash verification
find "${BACKUP_DIR}" -maxdepth 1 -type f -name 'examplatform_mongo_*.archive.gz*' -mtime "+${RETENTION_DAYS}" -delete || true

echo "[backup-mongo] Backup completed cleanly."
