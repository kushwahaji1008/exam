#!/bin/sh
set -eu

CERT_DIR="/etc/nginx/certs"
CERT_FILE="${CERT_DIR}/fullchain.pem"
KEY_FILE="${CERT_DIR}/privkey.pem"

mkdir -p "${CERT_DIR}"

if [ ! -f "${CERT_FILE}" ] || [ ! -f "${KEY_FILE}" ]; then
    echo "[nginx-cert-init] TLS certificates not found; generating self-signed development certificate..."
    apk add --no-cache openssl >/dev/null 2>&1 || true
    if command -v openssl >/dev/null 2>&1; then
        openssl req -x509 -nodes -newkey rsa:2048 -days 365 \
            -keyout "${KEY_FILE}" \
            -out "${CERT_FILE}" \
            -subj "/CN=localhost" \
            -addext "subjectAltName=DNS:localhost,DNS:nginx,IP:127.0.0.1" >/dev/null 2>&1
        chmod 600 "${KEY_FILE}"
        chmod 644 "${CERT_FILE}"
    else
        echo "[nginx-cert-init] WARNING: openssl unavailable; TLS server block requires external cert mount." >&2
    fi
fi
