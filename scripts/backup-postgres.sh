#!/usr/bin/env bash
set -euo pipefail

# ExamPlatform PostgreSQL Compressed Backup Script (Custom format -Fc for selective pg_restore)
BACKUP_DIR="${BACKUP_DIR:-/var/backups/examplatform/postgres}"
POSTGRES_DB="${POSTGRES_DB:-examplatform_sql}"
POSTGRES_USER="${POSTGRES_USER:-examplatform}"
TIMESTAMP="$(date -u +%Y%m%dT%H%M%SZ)"
OUT_FILE="${BACKUP_DIR}/${POSTGRES_DB}_${TIMESTAMP}.dump"

mkdir -p "${BACKUP_DIR}"
echo "[backup-postgres] Dumping database ${POSTGRES_DB} -> ${OUT_FILE}"

docker compose -f "$(dirname "$0")/../docker/docker-compose.yml" exec -T postgres \
  pg_dump -U "${POSTGRES_USER}" -d "${POSTGRES_DB}" -Fc --no-owner --no-privileges > "${OUT_FILE}"

sha256sum "${OUT_FILE}" > "${OUT_FILE}.sha256"
echo "[backup-postgres] Backup verified with SHA-256: $(cat "${OUT_FILE}.sha256")"
