#!/bin/sh
set -eu

MONGO_USER="${MONGO_INITDB_ROOT_USERNAME}"
MONGO_PASS="${MONGO_INITDB_ROOT_PASSWORD}"
AUTH_URI="mongodb://${MONGO_USER}:${MONGO_PASS}@mongo-1:27017/admin"

echo "[mongo-rs-init] Waiting for mongo-1, mongo-2, mongo-3 to accept connections..."
for host in mongo-1 mongo-2 mongo-3; do
    i=0
    until mongosh "mongodb://${MONGO_USER}:${MONGO_PASS}@${host}:27017/admin" --quiet --eval "db.runCommand({ ping: 1 }).ok" 2>/dev/null | grep -q "1"; do
        i=$((i + 1))
        if [ "${i}" -ge 60 ]; then
            echo "[mongo-rs-init] Timed out waiting for ${host}" >&2
            exit 1
        fi
        sleep 2
    done
    echo "[mongo-rs-init] ${host} reachable."
done

IS_INITIATED=$(mongosh "${AUTH_URI}" --quiet --eval "try { rs.status().ok } catch (e) { 0 }" 2>/dev/null || echo "0")
if [ "${IS_INITIATED}" != "1" ]; then
    echo "[mongo-rs-init] Initiating 3-node Replica Set rs0..."
    mongosh "${AUTH_URI}" --quiet --eval '
      rs.initiate({
        _id: "rs0",
        members: [
          { _id: 0, host: "mongo-1:27017", priority: 2 },
          { _id: 1, host: "mongo-2:27017", priority: 1 },
          { _id: 2, host: "mongo-3:27017", priority: 1 }
        ]
      });
    '
else
    echo "[mongo-rs-init] Replica Set rs0 already initialized."
fi

echo "[mongo-rs-init] Waiting for writable PRIMARY..."
j=0
until mongosh "${AUTH_URI}" --quiet --eval "db.hello().isWritablePrimary" 2>/dev/null | grep -q "true"; do
    j=$((j + 1))
    if [ "${j}" -ge 60 ]; then
        echo "[mongo-rs-init] Timed out waiting for PRIMARY election." >&2
        exit 1
    fi
    sleep 2
done

echo "[mongo-rs-init] Replica Set rs0 is healthy with active PRIMARY."
