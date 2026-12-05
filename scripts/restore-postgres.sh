#!/usr/bin/env bash
set -euo pipefail

if [ "$#" -lt 1 ]; then
  echo "Usage: $0 <path-to-dump-file>" >&2
  exit 1
fi

DUMP_FILE="$1"
POSTGRES_DB="${POSTGRES_DB:-examplatform_sql}"
POSTGRES_USER="${POSTGRES_USER:-examplatform}"

if [ -f "${DUMP_FILE}.sha256" ]; then
  sha256sum -c "${DUMP_FILE}.sha256"
fi

echo "[restore-postgres] Restoring ${DUMP_FILE} into ${POSTGRES_DB}"
cat "${DUMP_FILE}" | docker compose -f "$(dirname "$0")/../docker/docker-compose.yml" exec -T postgres \
  pg_restore -U "${POSTGRES_USER}" -d "${POSTGRES_DB}" --clean --if-exists --no-owner --no-privileges
echo "[restore-postgres] Restore complete."
